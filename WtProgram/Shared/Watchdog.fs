namespace Bemo
open System
#if DEBUG
#nowarn "0044" // Obsolete thread suspension APIs are used only for freeze diagnostics.
#endif
open System.Windows.Forms
open System.Reflection
open Newtonsoft.Json.Linq
open System.Diagnostics
open System.IO
open System.Net
open System.Threading
open Microsoft.Win32

// Watchdog module to detect UI thread freeze and auto-restart
// Read-only hung-window evidence; only counts enter the watchdog log.
module HungProbe =
    type EnumProc = delegate of nativeint * nativeint -> bool
    [<System.Runtime.InteropServices.DllImport("user32.dll")>]
    extern bool EnumWindows(EnumProc cb, nativeint l)
    [<System.Runtime.InteropServices.DllImport("user32.dll")>]
    extern bool IsHungAppWindow(nativeint h)
    [<System.Runtime.InteropServices.DllImport("user32.dll")>]
    extern bool IsWindowVisible(nativeint h)
    [<System.Runtime.InteropServices.DllImport("user32.dll")>]
    extern uint32 GetWindowThreadProcessId(nativeint h, uint32& pid)
    [<System.Runtime.InteropServices.DllImport("kernel32.dll")>]
    extern uint32 GetCurrentThreadId()
    let snapshot () =
        let mutable foreign = 0
        use current = Process.GetCurrentProcess()
        let cb = EnumProc(fun h _ ->
            if IsWindowVisible h && IsHungAppWindow h then
                let mutable pid = 0u
                GetWindowThreadProcessId(h, &pid) |> ignore
                if pid <> 0u && pid <> uint32 current.Id then foreign <- foreign + 1
            true)
        let known = EnumWindows(cb, 0n)
        GC.KeepAlive cb
        known, foreign

module Watchdog =
    let mutable private watchdogThread: Thread option = None
    let mutable private stopRequested = false
    let mutable private uiThreadInvoker: Invoker option = None  // Store UI thread's invoker
    let mutable private uiNativeThreadId = 0u
    let mutable private pingPending = 0
#if DEBUG
    let mutable private uiThread: Thread option = None
    let mutable private switchesLogged = 0
    let mutable private lastTimer = 0L
    let mutable private lastIdle = 0L
    let mutable private heartbeatTimer: System.Windows.Forms.Timer option = None
#endif
    let private freezeTimeout = 10000  // 10 seconds timeout for freeze detection
#if DEBUG
    let private checkInterval = 1000   // Check every second, to catch short stalls too
#else
    let private checkInterval = 5000   // Check every 5 seconds
#endif
    let private requiredConsecutiveFailures = 1  // Classify after one timeout; only isolated stalls may restart.

    // Use AutoResetEvent for more reliable signaling
    let private pingResponse = new AutoResetEvent(false)
    let private postPing = new AutoResetEvent(false)

    // Routine diagnostics remain Debug-only; crash restart evidence also ships.
    let private logPath =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowTabs",
            "watchdog.log")

    let private logGate = obj()
    let private writeLog (message: string) =
        try
            lock logGate (fun () ->
                let dir = Path.GetDirectoryName(logPath)
                if not (Directory.Exists(dir)) then Directory.CreateDirectory(dir) |> ignore
                if File.Exists(logPath) && (FileInfo(logPath)).Length > 1_000_000L then
                    File.Copy(logPath, logPath + ".old", true)
                    File.Delete(logPath)
                File.AppendAllText(
                    logPath,
                    sprintf "%s [pid %d] %s%s"
                        (DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"))
                        (Process.GetCurrentProcess().Id)
                        message
                        Environment.NewLine))
        with _ -> ()

    let private log message =
#if DEBUG
        TraceWriter.write logGate message writeLog
#else
        ignore message
#endif

    // The replacement waits before creating any windows or acquiring the mutex.
    let awaitRestartParent (args: string[]) =
        match RestartRequest.parse args with
        | Some(parentId, started, _) ->
            let graceful = args.[0] = "--shutdown-restart"
            try
                use parent = Process.GetProcessById(parentId)
                try
                    if not parent.HasExited && RestartRequest.matches started (parent.StartTime.ToUniversalTime().Ticks) then
                        log (fun () -> "restart: waiting for previous process")
                        let waitMs = if graceful then 30000 else 5000
                        if not (parent.WaitForExit(waitMs)) then
                            log (fun () -> "restart: terminating previous process after bounded wait")
                            parent.Kill()
                        parent.WaitForExit()
                    log (fun () -> "restart: previous process exited or identity changed")
                with ex when parent.HasExited ->
                    log (fun () -> "restart: previous process exited during hand-over")
            with :? ArgumentException ->
                log (fun () -> "restart: previous process already exited")
            true
        | None -> false

    let respondToPing() =
        pingResponse.Set() |> ignore

    // Stopwatch timestamp until which the UI thread is known to be busy with
    // work it started itself. An unanswered ping before it is not a freeze.
    let mutable private busyUntil = 0L

    /// Call on the UI thread around long work it does on purpose (rebuilding
    /// the settings dialog after a language change). The limit keeps a real
    /// hang inside that work from hiding for ever.
    let expectBusy (maxMs: int) =
        Interlocked.Exchange(&busyUntil, Stopwatch.GetTimestamp() + int64 maxMs * Stopwatch.Frequency / 1000L) |> ignore
        { new IDisposable with
            // The ping posted during the work is answered only after this
            // returns, so keep a short grace instead of ending at once.
            member _.Dispose() =
                let grace = Stopwatch.GetTimestamp() + 3L * Stopwatch.Frequency
                Interlocked.Exchange(&busyUntil, min grace (Interlocked.Read(&busyUntil))) |> ignore }

    let private knownBusy () = Stopwatch.GetTimestamp() < Interlocked.Read(&busyUntil)

#if DEBUG
    // Do not suspend a thread again if an earlier stack walk is still pending.
    let private activeCaptures = System.Collections.Concurrent.ConcurrentDictionary<int, byte>()

    let private logAllStacks sample waitMilliseconds =
        let elapsed = Stopwatch.StartNew()
        let watchdogId = Thread.CurrentThread.ManagedThreadId
        // Enumeration, worker startup and logging also belong to the bounded
        // diagnostic worker, never to the watchdog's restart path.
        let capture = new Thread(ThreadStart(fun () ->
            try
                let workers =
                    InvokerThreads.snapshot()
                    |> Array.choose (fun (target, id, name) ->
                        if id = watchdogId then None
                        elif not (activeCaptures.TryAdd(id, 0uy)) then
                            log (fun () -> sprintf "All stacks sample %d: thread id=%d name=%s capture still pending" sample id name)
                            None
                        else
                            let worker = new Thread(ThreadStart(fun () ->
                                try
                                    try
                                        let mutable suspended = false
                                        let stack =
                                            try
                                                target.Suspend()
                                                suspended <- true
                                                new StackTrace(target, false)
                                            finally
                                                if suspended then target.Resume()
                                        // Resume before formatting or touching the log file.
                                        log (fun () ->
                                            sprintf "All stacks sample %d: thread id=%d name=%s%s%s"
                                                sample id (if isNull name then "<unnamed>" else name)
                                                Environment.NewLine (stack.ToString()))
                                    with ex ->
                                        log (fun () -> sprintf "All stacks sample %d: thread id=%d name=%s capture failed: %s" sample id name (ex.GetType().Name))
                                finally
                                    let mutable removed = 0uy
                                    activeCaptures.TryRemove(id, &removed) |> ignore))
                            worker.IsBackground <- true
                            worker.Name <- sprintf "WindowTabs Stack Capture %d" id
                            try
                                worker.Start()
                                Some worker
                            with ex ->
                                let mutable removed = 0uy
                                activeCaptures.TryRemove(id, &removed) |> ignore
                                log (fun () -> sprintf "All stacks sample %d: thread id=%d name=%s worker failed: %s" sample id name (ex.GetType().Name))
                                None)
                // Independent workers let other threads finish even when one
                // suspension or stack walk stalls inside the runtime.
                for worker in workers do worker.Join()
            with ex ->
                log (fun () -> sprintf "All stacks sample %d failed: %s" sample (ex.GetType().Name))))
        capture.IsBackground <- true
        capture.Name <- sprintf "WindowTabs All Stacks %d" sample
        capture.Start()
        capture.Join(max 0 (waitMilliseconds - int elapsed.ElapsedMilliseconds)) |> ignore

    let private logUiStack() =
        try
            match uiThread with
            | None -> log (fun () -> "UI stack unavailable - UI thread was not captured")
            | Some target ->
                // Suspension or stack walking can itself stall. Keep the watchdog
                // independent and cap the total diagnostic wait at five seconds.
                let capture = new Thread(ThreadStart(fun () ->
                    try
                        if activeCaptures.TryAdd(target.ManagedThreadId, 0uy) then
                            try
                                let mutable suspended = false
                                let stack =
                                    try
                                        target.Suspend()
                                        suspended <- true
                                        new StackTrace(target, false)
                                    finally
                                        if suspended then target.Resume()
                                // Format and write only after resuming the target.
                                log (fun () -> sprintf "UI managed stack:%s%s" Environment.NewLine (stack.ToString()))
                            finally
                                let mutable removed = 0uy
                                activeCaptures.TryRemove(target.ManagedThreadId, &removed) |> ignore
                    with ex ->
                        log (fun () -> sprintf "UI stack capture failed: %s" (ex.GetType().Name))))
                capture.IsBackground <- true
                capture.Name <- "WindowTabs Watchdog Stack Capture"
                capture.Start()
                if not (capture.Join(5000)) then
                    log (fun () -> "UI stack capture timed out after 5000 ms; continuing watchdog decision")
        with ex ->
            log (fun () -> sprintf "UI stack diagnostic failed: %s" (ex.GetType().Name))
#endif

    // Capture the marker before crash handling; ordinary restarts carry it forward.
    let private previousRestart =
        match RestartRequest.parse (Environment.GetCommandLineArgs() |> Array.skip 1) with
        | Some(_, _, marker) -> marker
        | None -> ""

    let shutdownRestartArguments pid started =
        RestartRequest.arguments "--shutdown-restart" pid started previousRestart
    let mutable private restartClaimed = 0

    let private trySaveAndRestart crashRestart =
        if InstallerShutdown.restartGate.IsStopped ||
           Interlocked.CompareExchange(&restartClaimed, 1, 0) <> 0 then () else
        // Written before anything else: the process is about to be replaced,
        // and a restart nobody can account for afterwards is worse than the
        // freeze it was meant to cure.
        if not crashRestart then
            log (fun () -> "FIRED - the UI thread stopped answering; saving the tab groups and restarting")
        try
            // Try to save tab groups before restart
            try
                log (fun () -> "restart: save requested (waiting up to 2000 ms)")
                let saved = RestartRequest.waitForSave 2000 (fun complete ->
                    match uiThreadInvoker with
                    | Some invoker ->
                        invoker.asyncInvoke(fun () ->
                            try
                                log (fun () -> "restart: save started on UI thread")
                                Services.program.saveTabGroupsBeforeExit()
                                log (fun () -> "restart: save completed")
                            with ex ->
                                log (fun () -> sprintf "restart: save failed: %s" (ex.GetType().Name))
                            complete())
                    | None -> ())
                if not saved then
                    log (fun () -> "restart: save did not complete within 2000 ms")
            with ex ->
                log (fun () -> sprintf "restart: save dispatch failed: %s" (ex.GetType().Name))

            InstallerShutdown.restartGate.RunUnlessStopped(fun () ->
                // Launch directly so hand-over depends on process exit, not a delay.
                let exePath = Assembly.GetExecutingAssembly().Location
                use current = Process.GetCurrentProcess()
                let startInfo = ProcessStartInfo(exePath)
                startInfo.UseShellExecute <- false
                startInfo.WorkingDirectory <- Path.GetDirectoryName(exePath)
                startInfo.Arguments <- RestartRequest.arguments "--watchdog-restart" current.Id (current.StartTime.ToUniversalTime().Ticks) (string DateTime.UtcNow.Ticks)
#if DEBUG
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_FREEZE_UI_AFTER_MS")
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_RESTART_EXIT_DELAY_MS")
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_SHUTDOWN_AFTER_MS")
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_SHUTDOWN_STALL_MS")
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_SETTINGS_PIN_BLOCK_MS")
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_FAKE_UPDATE_TAG")
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_FAKE_DOWNLOAD")
                startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_FAKE_WRITE_FAIL")
#endif
                use restartProcess = Process.Start(startInfo)
                if isNull restartProcess then failwith "Restart process was not created."
                if crashRestart then writeLog "restart: exception dialog Abort; replacement started"
                log (fun () -> sprintf "restart: replacement started (pid %d)" restartProcess.Id)
                ForceExitState.isForceExiting <- true
                log (fun () -> "restart: terminating current process")
#if DEBUG
                match Int32.TryParse(Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_RESTART_EXIT_DELAY_MS")) with
                | true, ms when ms > 0 ->
                    log (fun () -> sprintf "debug restart exit delay active: %d ms" ms)
                    Thread.Sleep(ms)
                | _ -> ()
#endif
                // A frozen owner cannot safely drain native callbacks. Terminate
                // without entering CLR shutdown with live unmanaged registrations.
                ShutdownTrace.beginShutdown()
                ShutdownTrace.write "watchdog forced process termination"
                current.Kill())
        with ex ->
            InstallerShutdown.restartGate.RunUnlessStopped(fun () ->
                log (fun () -> sprintf "restart: failed: %s; terminating current process" (ex.GetType().Name))
                ShutdownTrace.beginShutdown()
                ShutdownTrace.write "watchdog failure forced process termination"
                use current = Process.GetCurrentProcess()
                current.Kill())

    let restartAfterException occurredAt =
        if InstallerShutdown.restartGate.IsStopped ||
           not (RestartRequest.canRestartAfterCrash previousRestart occurredAt) then
            InstallerShutdown.restartGate.RequestStop()
            false
        else
            // Return to the message loop so the existing bounded save can run,
            // even when Abort was pressed on the main UI thread.
            let worker = Thread(ThreadStart(fun () ->
                try trySaveAndRestart true
                with _ -> ShutdownDeadline.kill "exception restart failed"
                if InstallerShutdown.restartGate.IsStopped then
                    ShutdownDeadline.kill "exception restart stopped"),
                IsBackground = true, Name = "Exception restart")
            worker.Start()
            true

    let initializeCrashRestart() =
        // Also capture it when watchdog monitoring is disabled or debugging.
        uiThreadInvoker <- Some(InvokerService.invoker)

    let private pingLoop () =
        while not stopRequested do
            postPing.WaitOne() |> ignore
            if not stopRequested then
                try
                    match uiThreadInvoker with
                    | Some invoker ->
                        let posted = Stopwatch.GetTimestamp()
                        invoker.asyncInvoke(fun () ->
                            Interlocked.Exchange(&pingPending, 0) |> ignore
                            respondToPing()
#if DEBUG
                            let answered = Stopwatch.GetTimestamp()
                            let ms = float (answered - posted) * 1000.0 / float Stopwatch.Frequency
                            if ms >= 100.0 then InputStallTrace.completed InputStallTrace.Kind.PingAck "ping" ms answered
#endif
                        )
                    | None -> Interlocked.Exchange(&pingPending, 0) |> ignore
                with _ -> Interlocked.Exchange(&pingPending, 0) |> ignore

    let private watchdogLoop() =
        // Wait before starting monitoring to allow app to initialize
        Thread.Sleep(10000)

        let mutable consecutiveFailures = 0
        let mutable deferredSince: int64 option = None
        let mutable lastDiagnostic = -60000L
        let clock = Stopwatch.StartNew()

        while not stopRequested do
            try
                let diagnosticDue = clock.ElapsedMilliseconds - lastDiagnostic >= 60000L
                // Only one outstanding post: a blocked PostMessage must not stop the watchdog.
                // Send ping to UI thread using the stored UI thread invoker
                if Interlocked.CompareExchange(&pingPending, 1, 0) = 0 then
                    postPing.Set() |> ignore

                // Wait for response with timeout
#if DEBUG
                // A stall shorter than the restart timeout is felt too: after
                // 1.5 s, log the stacks and any hung applications, then keep
                // waiting for the full timeout as before.
                let stallWatch = Stopwatch.StartNew()
                let quick = pingResponse.WaitOne(1500)
                let responded =
                    if quick then true else
                    if diagnosticDue && not (knownBusy ()) then
                        lastDiagnostic <- clock.ElapsedMilliseconds
                        Bemo.Win32.ShellCallTrace.Stall()
                        InputStallTrace.context InputStallTrace.Kind.Watchdog IntPtr.Zero (float stallWatch.ElapsedMilliseconds)
                        log (fun () -> Bemo.Win32.UiStallDiagnostics.PumpSnapshot(uiNativeThreadId))
                        let age stamp = (Stopwatch.GetTimestamp() - stamp) * 1000L / Stopwatch.Frequency
                        log (fun () -> sprintf "[PumpProbe] timer-age-ms=%d idle-age-ms=%d" (age (Interlocked.Read(&lastTimer))) (age (Interlocked.Read(&lastIdle))))
                        let known, foreign = HungProbe.snapshot ()
                        log (fun () -> sprintf "STALL: probe-known=%b foreign-hung=%d" known foreign)
                        Bemo.Win32.UiStallDiagnostics.Capture(uiNativeThreadId, Bemo.Win32.UiStallDiagnostics.LogLine(fun line -> log (fun () -> line)))
                        logUiStack()
                        logAllStacks 0 500
                    let late = pingResponse.WaitOne(max 0 (freezeTimeout - int stallWatch.ElapsedMilliseconds))
                    if late && diagnosticDue then log (fun () -> sprintf "STALL ended: UI thread answered after %d ms" stallWatch.ElapsedMilliseconds)
                    late
#else
                let responded = pingResponse.WaitOne(freezeTimeout)
#endif

                if responded || knownBusy () then
                    // Any UI response starts a fresh deferral budget. So does
                    // a period the UI thread announced with expectBusy.
                    consecutiveFailures <- 0
                    deferredSince <- None
                else
                    // Anchor the budget to the timeout, before diagnostic work.
                    let timedOutAt = clock.ElapsedMilliseconds
                    // UI thread did not respond
                    consecutiveFailures <- consecutiveFailures + 1
                    if diagnosticDue then
                        log (fun () -> sprintf "ping timed out after %d ms (%d of %d before a restart)"
                                            freezeTimeout consecutiveFailures requiredConsecutiveFailures)
#if DEBUG
                        log (fun () -> Bemo.Win32.UiStallDiagnostics.PumpSnapshot(uiNativeThreadId))
                        let age stamp = (Stopwatch.GetTimestamp() - stamp) * 1000L / Stopwatch.Frequency
                        log (fun () -> sprintf "[PumpProbe] timeout timer-age-ms=%d idle-age-ms=%d" (age (Interlocked.Read(&lastTimer))) (age (Interlocked.Read(&lastIdle))))
                        logUiStack()
                        // Two 500 ms capture allowances total at most one second.
                        // Reserve the final allowance inside the five-second window
                        // so the follow-up completes before restart, not next tick.
                        let diagnostics = Stopwatch.StartNew()
                        logAllStacks 1 500
                        let delay = max 0 (4500 - int diagnostics.ElapsedMilliseconds)
                        if delay > 0 then Thread.Sleep(delay)
                        logAllStacks 2 (max 0 (min 500 (5000 - int diagnostics.ElapsedMilliseconds)))
#endif
                    if consecutiveFailures >= requiredConsecutiveFailures && not stopRequested && not ForceExitState.isForceExiting then
                        let probeKnown, foreignHung = try HungProbe.snapshot () with _ -> false, 0
                        // Consume late responses even while deferring, so the next
                        // unanswered period cannot inherit an earlier wait budget.
                        if pingResponse.WaitOne(0) then
                            consecutiveFailures <- 0
                            deferredSince <- None
                        else
                            let elapsed = deferredSince |> Option.map (fun started -> clock.ElapsedMilliseconds - started) |> Option.defaultValue 0L
                            let decision = RestartRequest.restartDecision probeKnown (foreignHung > 0) elapsed
                            let defer = decision = "wait-desktop-hung"
                            if defer && deferredSince.IsNone then deferredSince <- Some timedOutAt
                            if diagnosticDue || not defer then
                                lastDiagnostic <- clock.ElapsedMilliseconds
                                log (fun () -> sprintf "restart-decision=%s probe-known=%b foreign-hung=%d deferred-ms=%d" decision probeKnown foreignHung elapsed)
                            if not defer then
                                // Preserve cancellation by an acknowledgement arriving during logging.
                                if pingResponse.WaitOne(0) then
                                    consecutiveFailures <- 0
                                    deferredSince <- None
                                else trySaveAndRestart false

                // Wait before next check
                Thread.Sleep(checkInterval)
            with _ ->
                Thread.Sleep(checkInterval)

    let start() =
#if DEBUG
        if Interlocked.Exchange(&switchesLogged, 1) = 0 then
            log (fun () ->
                sprintf "EXPERIMENT NO_CAPTION_QUERY=%d SYNC_FOLLOWERS=%d NO_MOUSE_HOOK=%d"
                    (if StallExperiment.noCaptionQuery then 1 else 0)
                    (if StallExperiment.syncFollowers then 1 else 0)
                    (if StallExperiment.noMouseHook then 1 else 0))
#endif
        // Don't start watchdog when debugger is attached (prevents false positives during debugging)
        if Debugger.IsAttached then
            log (fun () -> "not armed - a debugger is attached")
        elif watchdogThread.IsNone then
            // Capture UI thread's invoker (must be called from UI thread)
            uiThreadInvoker <- Some(InvokerService.invoker)
#if DEBUG
            Bemo.Win32.UiStallDiagnostics.InstallDisplayProbe(Bemo.Win32.UiStallDiagnostics.LogLine(fun line -> log (fun () -> line)))
            let beat = new System.Windows.Forms.Timer(Interval = 250)
            lastTimer <- Stopwatch.GetTimestamp()
            lastIdle <- lastTimer
            beat.Tick.Add(fun _ -> Interlocked.Exchange(&lastTimer, Stopwatch.GetTimestamp()) |> ignore)
            Application.Idle.Add(fun _ -> Interlocked.Exchange(&lastIdle, Stopwatch.GetTimestamp()) |> ignore)
            beat.Start()
            heartbeatTimer <- Some beat
            match Int32.TryParse(Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_FREEZE_UI_AFTER_MS")) with
            | true, ms when ms > 0 ->
                log (fun () -> sprintf "debug freeze hook active: after %d ms" ms)
                let freeze = new System.Windows.Forms.Timer(Interval = ms)
                freeze.Tick.Add(fun _ ->
                    freeze.Stop()
                    log (fun () -> "debug freeze hook: blocking UI thread")
                    Thread.Sleep(Timeout.Infinite))
                freeze.Start()
            | _ -> ()
            uiThread <- Some Thread.CurrentThread
#endif
            uiNativeThreadId <- HungProbe.GetCurrentThreadId()
            stopRequested <- false
            let poster = Thread(ThreadStart(pingLoop), IsBackground = true, Name = "WindowTabs watchdog ping")
            poster.Start()
            let thread = new Thread(ThreadStart(watchdogLoop))
            thread.IsBackground <- true
            thread.Name <- "WindowTabs Watchdog"
            thread.Start()
            watchdogThread <- Some(thread)
            log (fun () -> sprintf "armed - monitoring starts in 10 s, then a ping every %d ms with a %d ms timeout"
                                checkInterval freezeTimeout)

    let stop() =
        InstallerShutdown.restartGate.RequestStop()
        if watchdogThread.IsSome && not stopRequested then log (fun () -> "stopped")
        stopRequested <- true
        postPing.Set() |> ignore
        pingResponse.Set() |> ignore  // Unblock any waiting


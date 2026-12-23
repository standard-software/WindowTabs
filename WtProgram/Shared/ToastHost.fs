namespace Bemo

open System
open System.Drawing
open System.Threading
open System.Windows.Forms
open System.Runtime.InteropServices

module ToastHost =
    [<DllImport("user32.dll", SetLastError = true)>]
    extern bool private SystemParametersInfo(uint32 action, uint32 parameter, uint32& value, uint32 flags)

    let private notificationDuration() =
        try
            let mutable seconds = 0u
            let value = if SystemParametersInfo(0x2016u, 0u, &seconds, 0u) then Some seconds else None
            ToastLogic.durationMilliseconds value
        with _ -> 5000

    let private safely action = try action() with _ -> ()

    // Called only by the main UI immediately before releasing its switch session.
    // A null HWND filters the calling thread's queue, never another thread's windows.
    let discardSwitchInput() =
        let mutable message = Unchecked.defaultof<MSG>
        for first, last in [0x0200, 0x020E; 0x0100, 0x0109] do
            while WinUserApi.PeekMessage(&message, IntPtr.Zero, first, last, 1) do ()

    // All controls, timers and the stack belong exclusively to this STA.
    // Completion callbacks must post to the main UI, never invoke it synchronously.
    type private Host() =
        let ready = new ManualResetEventSlim(false)
        let sync = obj()
        let mutable dispatcher: Control = null
        let mutable stopped = false
        let mutable startupError: exn option = None
        let visible = ResizeArray<Guid * UpdateToastForm * Rectangle * float>()
        let pending = Collections.Generic.Queue<Guid * UpdateToastForm * Rectangle * float>()
        let completions = Collections.Generic.Dictionary<Guid, unit -> unit>()
        let timers = ResizeArray<System.Windows.Forms.Timer>()
        let complete id =
            match completions.TryGetValue id with
            | true, action ->
                completions.Remove id |> ignore
                safely action
            | _ -> ()
        let dispose (form: UpdateToastForm) =
            try safely (fun () -> form.Close())
            finally safely (fun () -> form.Dispose())
        let rearrange() =
            let groups = visible |> Seq.groupBy (fun (_, _, area, _) -> area) |> Seq.toArray
            for area, entries in groups do
                let entries = entries |> Seq.rev |> Seq.toArray
                let margin = entries |> Array.tryHead |> Option.map (fun (_, _, _, scale) -> int (16.0 * scale)) |> Option.defaultValue 16
                let positions = ToastLogic.stackPositions area.Bottom margin margin (entries |> Array.map (fun (_, form, _, _) -> form.Height) |> Array.toList)
                for (_, form, _, _), top in Seq.zip entries positions do form.MoveStack(top)
        let removeVisible id =
            visible |> Seq.tryFindIndex (fun (key, _, _, _) -> key = id) |> Option.iter visible.RemoveAt
        let mutable draining = false
        let rec drain() =
            if not draining then
                draining <- true
                try
                    let mutable space = true
                    while not stopped && space && pending.Count > 0 && visible.Count < 3 do
                        let id, form, area, scale = pending.Peek()
                        let used = visible |> Seq.filter (fun (_, _, a, _) -> a = area) |> Seq.sumBy (fun (_, f, _, s) -> f.Height + int (16.0 * s))
                        if visible.Count > 0 && used + form.Height + int (32.0 * scale) > area.Height then space <- false
                        else
                            pending.Dequeue() |> ignore
                            try
                                visible.Add(id, form, area, scale)
                                form.FormClosed.Add(fun _ ->
                                    removeVisible id
                                    complete id
                                    if not stopped then
                                        safely rearrange
                                        drain())
                                UpdateToast.show form area scale
                                rearrange()
                            with _ ->
                                removeVisible id
                                dispose form
                                complete id
                                safely rearrange
                finally draining <- false
        let cleanup() =
            for timer in timers.ToArray() do safely (fun () -> timer.Dispose())
            timers.Clear()
            let forms = Array.append (pending.ToArray()) (visible.ToArray())
            pending.Clear()
            visible.Clear()
            for id, form, _, _ in forms do
                dispose form
                complete id
            for id in completions.Keys |> Seq.toArray do complete id
        let thread = new Thread(ThreadStart(fun () ->
            try
                try
                    use control = new Control()
                    control.CreateControl()
                    control.Handle |> ignore
                    dispatcher <- control
                    ready.Set()
                    Application.Run()
                with ex -> startupError <- Some ex
            finally
                lock sync (fun () -> stopped <- true)
                ready.Set()
                cleanup()))
        do
            thread.IsBackground <- true
            thread.Name <- "Toast UI"
            thread.SetApartmentState(ApartmentState.STA)
            thread.Start()
            ready.Wait()
            startupError |> Option.iter raise
        member _.Post(action: unit -> unit) =
            lock sync (fun () ->
                if stopped then false
                else
                    try
                        dispatcher.BeginInvoke(MethodInvoker(fun () -> if not stopped then action())) |> ignore
                        true
                    with _ -> false)
        member _.Add(id, build, area, scale, onEnded) =
            completions.[id] <- onEnded
            let mutable created = None
            try
                let form = build()
                created <- Some form
                pending.Enqueue(id, form, area, scale)
                drain()
            with _ ->
                let keep = pending.ToArray() |> Array.filter (fun (key, _, _, _) -> key <> id)
                pending.Clear()
                for entry in keep do pending.Enqueue entry
                removeVisible id
                created |> Option.iter dispose
                complete id
                safely rearrange
                drain()
        member _.Find id = visible |> Seq.tryPick (fun (key, form, _, _) -> if key = id && not form.IsDismissing then Some form else None)
        member _.Rearrange() = rearrange()
        member _.Remove(id, preserveExit) =
            let keep = pending.ToArray() |> Array.filter (fun (key, form, _, _) ->
                if key = id then
                    dispose form
                    complete id
                    false
                else true)
            pending.Clear()
            for entry in keep do pending.Enqueue entry
            visible.ToArray() |> Array.iter (fun (key, form, _, _) ->
                if key = id && not (preserveExit && form.IsDismissing) then
                    (dispose form))
            drain()
        member _.Later milliseconds action =
            let timer = new System.Windows.Forms.Timer(Interval = max 1 milliseconds)
            timers.Add timer
            timer.Tick.Add(fun _ ->
                timer.Stop()
                timers.Remove timer |> ignore
                timer.Dispose()
                safely action)
            timer.Start()
        member _.Stop() =
            lock sync (fun () ->
                if not stopped then
                    stopped <- true
                    safely (fun () ->
                        dispatcher.BeginInvoke(MethodInvoker(fun () ->
                            try cleanup()
                            finally Application.ExitThread())) |> ignore))
            // Shutdown cannot wait indefinitely for a stalled worker.
            if Thread.CurrentThread.ManagedThreadId <> thread.ManagedThreadId then thread.Join(2000) |> ignore

    let private host = lazy (new Host())
    let post action = host.Value.Post action |> ignore
    let show id build area scale onEnded =
        try
            let worker = host.Value
            if worker.Post(fun () -> worker.Add(id, build, area, scale, onEnded)) then Some id else None
        with _ -> None
    let close id = if host.IsValueCreated then post (fun () -> host.Value.Remove(id, false))
    let dismiss id =
        if host.IsValueCreated then post (fun () ->
            match host.Value.Find id with
            | Some form -> form.Dismiss() |> ignore
            | None -> ())
    let shutdown() = if host.IsValueCreated then host.Value.Stop()

    let private status scale dark text =
        use icon = Services.openIcon("Bemo.ico")
        UpdateToast.buildStatus scale dark icon text (Localization.getString "CopyText") (Localization.getString "MoreOptions")

#if DEBUG
    let mutable private changeSequence = 0
#endif

    let private beginChangeWithText switching kind progress result =
        let clock = Diagnostics.Stopwatch.StartNew()
#if DEBUG
        let sequence = Interlocked.Increment(&changeSequence)
        let mutable progressShown = 0
        let mutable endLogged = 0
        let trace event = SettingsTrace.log (sprintf "switch id=%d kind=%s %s" sequence kind event)
        trace "start"
#endif
        let reportEnd success =
#if DEBUG
            if Interlocked.Exchange(&endLogged, 1) = 0 then
                trace (sprintf "end success=%b elapsedMs=%.1f progressShown=%b" success clock.Elapsed.TotalMilliseconds (Volatile.Read(&progressShown) <> 0))
#else
            ignore success
#endif
        let acquire() = if switching then DialogState.beginSwitch() else { new IDisposable with member _.Dispose() = () }
        let mutable session = acquire()
        if switching then safely (fun () -> SwitchCursor.refresh "begin")
        let release() =
          if switching then
            try discardSwitchInput()
            finally
                DialogState.recordSwitchInputCutoff Environment.TickCount
                try session.Dispose()
                finally safely (fun () -> SwitchCursor.refresh "end")
        let mutable finished = 0
        let mutable presentResult: (bool -> unit) = reportEnd
        try
            // Toast startup is optional; the switch gate remains active without it.
            let worker = host.Value
            let area = Screen.PrimaryScreen.WorkingArea
            let scale = Dpi.scaleForPoint(Pt(area.Left, area.Top))
            let dark = Services.settings.root.getBool("EnableDarkMode") |> Option.defaultValue false
            let progressText = progress()
            let id = Guid.NewGuid()
            let mutable phase = ToastLogic.Waiting
            let build text dark =
                let form = status scale dark text
                form.FormClosed.Add(fun _ -> phase <- fst (ToastLogic.transition phase ToastLogic.Close))
                form
            presentResult <- fun success ->
                let nextDark = try Services.settings.root.getBool("EnableDarkMode") |> Option.defaultValue dark with _ -> dark
                let text = try result success with _ -> if success then "The change is complete." else "The change could not be completed."
                let accepted = worker.Post(fun () ->
                    phase <- fst (ToastLogic.transition phase (ToastLogic.Finish success))
                    let expire (form: UpdateToastForm) =
                        if success then worker.Later (notificationDuration()) (fun () -> if not form.IsDisposed then form.Dismiss() |> ignore)
                    let addResult() =
                        worker.Add(Guid.NewGuid(), (fun () ->
                            let form = build text nextDark
                            form.Presented.Add(fun () -> expire form)
                            form), area, scale, ignore)
                    try
                        match worker.Find id with
                        | Some form ->
                            UpdateToast.updateStatus scale form text
                            form.SetTheme nextDark
                            worker.Rearrange()
                            expire form
                        | None ->
                            worker.Remove(id, true)
                            addResult()
                    with _ ->
                        safely (fun () -> worker.Remove(id, false))
                        addResult())
                if not accepted then reportEnd success
            let rec checkProgress() =
                if Volatile.Read(&finished) = 0 then
                    let next, effect = ToastLogic.transition phase (if switching then ToastLogic.Delay clock.Elapsed.TotalMilliseconds else ToastLogic.Start)
                    phase <- next
                    if effect = ToastLogic.ShowProgress then
#if DEBUG
                        trace (sprintf "progress-requested elapsedMs=%.1f" clock.Elapsed.TotalMilliseconds)
#endif
                        worker.Add(id, (fun () ->
                            let form = build progressText dark
#if DEBUG
                            form.Presented.Add(fun () ->
                                Interlocked.Exchange(&progressShown, 1) |> ignore
                                trace (sprintf "progress-presented elapsedMs=%.1f" clock.Elapsed.TotalMilliseconds))
#endif
                            form), area, scale, ignore)
                    elif phase = ToastLogic.Waiting then
                        worker.Later (ToastLogic.progressDelay clock.Elapsed.TotalMilliseconds) checkProgress
            if not (worker.Post(fun () -> if switching then worker.Later (ToastLogic.progressDelay clock.Elapsed.TotalMilliseconds) checkProgress else checkProgress())) then
#if DEBUG
                trace "progress-unavailable host-stopped"
#endif
                ()
        with _ ->
            // Initialization/posting failure releases the original session. Keep a
            // fresh gate for the actual setting change, even without a toast host.
            safely release
            session <- acquire()
            if switching then safely (fun () -> SwitchCursor.refresh "reacquire")
#if DEBUG
            trace "progress-unavailable initialization-failed"
#endif
        fun success ->
            if Interlocked.Exchange(&finished, 1) = 0 then
                clock.Stop()
                reportEnd success
                // Release observers must not prevent the completion notification.
                try safely release
                finally
                    try presentResult success
                    with _ -> reportEnd success

    let themeChangeText (getString: string -> string) fromDark toDark outcome =
        let modeName dark = getString (if dark then "DarkModeName" else "LightModeName")
        match outcome with
        | None -> String.Format(getString "ThemeChangeInProgressFormat", modeName fromDark, modeName toDark)
        | Some success ->
            String.Format(getString (if success then "ThemeChangeCompletedFormat" else "ThemeChangeFailedFormat"), modeName toDark)

    let beginChange fromDark toDark =
        // Keep the mode values fixed, but resolve translations when each text is used.
        beginChangeWithText true "theme" (fun () -> themeChangeText Localization.getString fromDark toDark None)
            (fun success -> themeChangeText Localization.getString fromDark toDark (Some success))

    let beginLanguageChange displayName =
        beginChangeWithText true "language" (fun () -> sprintf "Changing the language to %s..." displayName)
            (fun success -> if success then sprintf "Language has been changed to %s." displayName else "The language could not be changed.")

    let beginDownload tag =
        beginChangeWithText false "download"
            (fun () -> Localization.getString("UpdateDownloading") + "\n" + tag)
            (fun success -> Localization.getString(if success then "UpdateDownloadCompleted" else "UpdateDownloadFailed"))

    // Only the toast owner accesses this set; queued warnings count as active too.
    let private failures = Collections.Generic.HashSet<string>()
    let showFailure key =
        safely (fun () ->
            let worker = host.Value
            let area = Screen.PrimaryScreen.WorkingArea
            let scale = Dpi.scaleForPoint(Pt(area.Left, area.Top))
            let dark = Services.settings.root.getBool("EnableDarkMode") |> Option.defaultValue false
            let text = Localization.getString key
            worker.Post(fun () ->
                if failures.Add key then
                    worker.Add(Guid.NewGuid(), (fun () -> status scale dark text), area, scale,
                        (fun () -> failures.Remove key |> ignore))) |> ignore)

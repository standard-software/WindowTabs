namespace Bemo

open System

module VirtualDesktopTracePolicy =
    let switchWindow now until = now < until
    let writePeriodic changed active = changed || active
    let keepCloak grouped strip active = grouped || strip || active
    let rotate length = length > 20L * 1024L * 1024L

/// Debug-only trace of what each group sees of the virtual desktops. Rotated
/// at each start and written only while WindowTabs runs from a Debug build.
/// Readings are logged when they change; tagged hand-over steps also record
/// the ordering of input, shell notifications and strip presentation.
module VirtualDesktopTrace =
#if DEBUG
    let private path =
        IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowTabs", "vdesktop_trace.log")
    let mutable private started = false
    let private gate = obj()
    let private clock = Diagnostics.Stopwatch.StartNew()
    let mutable private activeUntil = 0L
    let mutable private suppressed = 0L
    let private rotate () =
        if IO.File.Exists(path) && IO.FileInfo(path).Length > 0L then
            let old = IO.Path.ChangeExtension(path, "old.log")
            if IO.File.Exists(old) then IO.File.Replace(path, old, null)
            else IO.File.Move(path, old)
        IO.File.WriteAllText(path, "")
    let private append line =
        IO.File.AppendAllText(path, line)
        if VirtualDesktopTracePolicy.rotate (IO.FileInfo(path).Length) then rotate ()
#endif
#if DEBUG
    let private writer = TraceWriter.Queued(fun line ->
        TraceWriter.write gate (fun () -> line) (fun line ->
            if not started then
                rotate ()
                started <- true
            let count = Threading.Interlocked.Exchange(&suppressed, 0L)
            if count > 0L then
                append (sprintf "%s [vd-idle-summary] suppressed=%d\r\n" (DateTime.Now.ToString("HH:mm:ss.fff")) count)
            append line))
    let log (f: unit -> string) =
        writer.Post(fun () ->
            let line = f()
            sprintf "%s %s\r\n" (DateTime.Now.ToString("HH:mm:ss.fff")) line)
#else
    let inline log (_f: unit -> string) = ()
#endif

    let noticeSwitch () =
#if DEBUG
        Threading.Interlocked.Exchange(&activeUntil, clock.ElapsedMilliseconds + 3000L) |> ignore
#else
        ()
#endif

    let inSwitchWindow () =
#if DEBUG
        VirtualDesktopTracePolicy.switchWindow clock.ElapsedMilliseconds (Threading.Interlocked.Read(&activeUntil))
#else
        false
#endif

    // Capture native state on the caller, before entering the shared queue.
#if DEBUG
    let handover (f: unit -> string) =
        log (fun () ->
            sprintf "[vd-handover tick=%d t%d] %s"
                Environment.TickCount Threading.Thread.CurrentThread.ManagedThreadId (f()))
#else
    let inline handover (_f: unit -> string) = ()
#endif

    // Idle periodic messages allocate no strings and only increment a counter.
    // The next actual file write drains it as a single summary under the writer lock.
#if DEBUG
    let periodic changed (f: unit -> string) =
#else
    let inline periodic changed (f: unit -> string) =
#endif
#if DEBUG
        if VirtualDesktopTracePolicy.writePeriodic changed (inSwitchWindow()) then handover f
        else Threading.Interlocked.Increment(&suppressed) |> ignore
#else
        ignore changed
        ignore f
#endif

/// A tab group is one window as far as the person using it is concerned, so it
/// belongs on one virtual desktop. Windows offers no way to keep it that way:
/// a tabbed window can be sent to another desktop from task view (dragged,
/// or "Move to" on its context menu), and nothing tells us it happened. So each group looks at where its
/// own windows are, once a second, and this module says what that picture
/// means.
///
/// Nothing here calls Windows. The caller reads the desktop ids and carries
/// out the answer, so the rule itself is arithmetic over made-up numbers and
/// can be run without opening a window (VirtualDesktopIntegrity.Tests.fsx).
module VirtualDesktopIntegrity =

    /// Whether a confirmed straddle is acted on, or only written to the trace.
    /// Turning it off leaves a build that watches and writes the trace
    /// without touching a group - which is how the reading itself was put on
    /// trial after it took a session apart once.
    let mutable actOnStraddle = true

    /// One window of a group, as the rule sees it. `desktop` is None when
    /// Windows would not say which desktop the window is on: GetWindowDesktopId
    /// answers TYPE_E_ELEMENTNOTFOUND for a window of another process often
    /// enough that it has to be an ordinary case rather than an error. A window
    /// we cannot read is never treated as having moved - that would take a
    /// group apart because an answer was missing for a second.
    type WindowDesktop =
        {
            hwnd: IntPtr
            desktop: Guid option
        }

    type Decision =
        /// Every window we can read is on one desktop, or too little is known
        /// to say otherwise.
        | Settled
        /// The group is spread over more than one desktop. `baseDesktop` is
        /// where the group is taken to be, and `strays` are the windows that
        /// are somewhere else.
        | Straddling of baseDesktop: Guid * strays: IntPtr list

    let private readable windows =
        windows |> List.choose (fun w -> w.desktop |> Option.map (fun d -> w.hwnd, d))

    /// What a group looked like a moment ago, so that the window which moved
    /// can be told from the windows which did not.
    let reading (windows: WindowDesktop list) = readable windows |> Map.ofList

    /// `before` is the previous reading, `active` the group's front window.
    ///
    /// The window that moved is the one that left. That sounds too obvious to
    /// write down, and it is the whole rule: the first version of this took the
    /// front window's desktop for the group's, and since sending a window to
    /// another desktop also brings it to the front, a group would decide that
    /// the one window which had stayed put was in the right place and the other
    /// fifteen had wandered off - and then detach them, one a second. So a
    /// window's desktop is compared with the desktop that window was on, not
    /// with whichever window happens to be in front.
    ///
    /// Only when there is nothing to compare against - the first reading after
    /// WindowTabs starts, where a restored group may already be spread out -
    /// does the picture alone have to answer. Then the desktop most of the
    /// group is on is taken to be the group's, and the front window breaks a
    /// tie.
    let decide (before: Map<IntPtr, Guid>) (active: IntPtr) (windows: WindowDesktop list) : Decision =
        let known = readable windows
        match known with
        | [] | [_] -> Settled
        | _ ->
            let desktops = known |> List.map snd |> List.distinct
            if desktops.Length <= 1 then Settled
            else
                let moved =
                    known |> List.filter (fun (hwnd, desktop) ->
                        match before.TryFind(hwnd) with
                        | Some(was) -> was <> desktop
                        | None -> false)
                let stayedDesktops =
                    known
                    |> List.filter (fun (hwnd, _) -> moved |> List.forall (fun (m, _) -> m <> hwnd))
                    |> List.map snd
                    |> List.distinct
                match moved, stayedDesktops with
                // Some windows moved and the rest are still together: the ones
                // that moved are the ones that left, wherever the front window
                // may be.
                | (_ :: _), [whereTheGroupIs] -> Straddling(whereTheGroupIs, moved |> List.map fst)
                | _ ->
                    let count desktop =
                        known |> List.filter (fun (_, other) -> other = desktop) |> List.length
                    let most = desktops |> List.map count |> List.max
                    let contenders = desktops |> List.filter (fun d -> count d = most)
                    let baseDesktop =
                        match contenders with
                        | [only] -> only
                        | _ ->
                            match known |> List.tryFind (fun (hwnd, _) -> hwnd = active) with
                            | Some(_, desktop) when List.contains desktop contenders -> desktop
                            | _ -> List.head contenders
                    let strays =
                        known
                        |> List.filter (fun (_, desktop) -> desktop <> baseDesktop)
                        |> List.map fst
                    Straddling(baseDesktop, strays)

    /// Whether a decision is worth acting on at all.
    ///
    /// Windows whose id changed since the last reading were moved while we were
    /// watching: there is no doubt about those, however many of them there are,
    /// and a whole group can be dragged to another desktop a window at a time.
    /// A group that merely looks spread out, with nothing to compare against,
    /// is another matter - if it says that most of itself has wandered off it
    /// has read something wrong, and nothing it says should take windows out.
    let plausible (before: Map<IntPtr, Guid>) (windows: WindowDesktop list) (decision: Decision) =
        match decision with
        | Settled -> false
        | Straddling(_, strays) ->
            let known = readable windows
            let movedSinceLastReading hwnd =
                match before.TryFind(hwnd), known |> List.tryFind (fun (h, _) -> h = hwnd) with
                | Some(was), Some(_, now) -> was <> now
                | _ -> false
            not strays.IsEmpty
            && (strays |> List.forall movedSinceLastReading
                || strays.Length * 2 <= known.Length)

    /// The same straddle, seen twice running. Switching desktops, or a window
    /// answering oddly for a moment while it is being cloaked, shows up on one
    /// tick and is gone on the next; a window that was really moved keeps
    /// answering the same way. Only a picture that survives a second is acted
    /// on.
    let confirmed (previous: Decision) (current: Decision) =
        match previous, current with
        | Straddling(before, strayedBefore), Straddling(now, strayedNow)
            when before = now && List.sort strayedBefore = List.sort strayedNow ->
            Some(now, strayedNow)
        | _ -> None

#if DEBUG
// Shared correlation only; native reads never activate or reposition a window.
module TabRevertTrace =
    // Set WINDOWTABS_DEBUG_TAB_ACTIVATION_TRACE before starting the Debug process.
    // Unset, empty, invalid, or 0: retry events and comparison summaries only.
    // 1: slim click diagnostics; 2: all original verbose diagnostics, including idle work.
    // The level is read once at startup; Release builds contain none of this module.
    let level =
        match Int32.TryParse(Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_TAB_ACTIVATION_TRACE")) with
        | true, value when value = 1 || value = 2 -> value
        | _ -> 0
    let initialize () =
        if level > 0 then
            VirtualDesktopTrace.handover (fun () -> sprintf "[tab-revert] level=%d" level)
    let private gate = obj()
    let private clock = Diagnostics.Stopwatch.StartNew()
    let mutable private serial = 0L
    let mutable private latest = (0L, (null: obj), IntPtr.Zero, IntPtr.Zero, -2001L)
    let private snapshot () = lock gate (fun () -> latest)
    let active () =
        if level <> 2 then false
        else
            let req, _, _, _, at = snapshot ()
            req <> 0L && clock.ElapsedMilliseconds - at < 2000L
    let private output req text =
        VirtualDesktopTrace.handover (fun () -> sprintf "[tab-revert] req=%d %s" req text)
    // The timer and the foreground hook share only this locked diagnostic state.
    // Membership is captured at the click; timer callbacks never read UI cells.
    let mutable private comparison: (obj * IntPtr * (IntPtr -> bool -> unit) * (unit -> unit)) option = None
    let observeComparison group hwnd =
        lock gate (fun () ->
            match comparison with
            | Some(owner, _, observe, _) when obj.ReferenceEquals(owner, group) -> observe hwnd false
            | _ -> ())
    let retryComparison group target =
        lock gate (fun () ->
            match comparison with
            | Some(owner, expected, observe, _) when obj.ReferenceEquals(owner, group) && expected = target ->
                observe (WinUserApi.GetForegroundWindow()) true
            | _ -> ())
    let createAttachStatus () = TabActivationComparison.AttachStatus(gate)
    let beginComparison group target previous members (attachStatus: TabActivationComparison.AttachStatus) userInitiated drag =
        lock gate (fun () ->
            comparison |> Option.iter (fun (_, _, _, finish) -> finish())
            comparison <- None
            if not userInitiated || drag then None
            else
                let methodNumber () = if attachStatus.Snapshot() = Some TabActivationComparison.Ok then Some 2 else None
                let req, _, _, _, started = latest
                let mutable result = TabActivationComparison.empty
                let mutable doneWriting = false
                let mutable timer: Threading.Timer = null
                let finish () =
                    if not doneWriting then
                        doneWriting <- true
                        if not (isNull timer) then timer.Dispose()
                        output req (sprintf "%s attach=%s" (TabActivationComparison.format (methodNumber()) result)
                            (TabActivationComparison.statusName (attachStatus.Snapshot())))
                let observe hwnd retry =
                    if not doneWriting then
                        let elapsed = clock.ElapsedMilliseconds - started
                        if elapsed <= 600L then
                            result <- TabActivationComparison.observe elapsed (hwnd = target)
                                (hwnd <> target && hwnd <> previous && List.contains hwnd members) result
                            if retry then result <- { result with retried = true }
                        if elapsed >= 600L then finish()
                let sample _ =
                    lock gate (fun () ->
                        observe (WinUserApi.GetForegroundWindow()) false
                        if not doneWriting then
                            let remaining = 600L - (clock.ElapsedMilliseconds - started)
                            timer.Change(int (max 1L (min 10L remaining)), Threading.Timeout.Infinite) |> ignore)
                comparison <- Some(group, target, observe, finish)
                timer <- new Threading.Timer(Threading.TimerCallback(sample), null, Threading.Timeout.Infinite, Threading.Timeout.Infinite)
                timer.Change(10, Threading.Timeout.Infinite) |> ignore
                methodNumber())
    let recordAlways phase (hwnd: IntPtr) detail =
        if level = 2 then
            try
                let req, _, _, _, at = snapshot ()
                let req = if clock.ElapsedMilliseconds - at < 2000L then req else 0L
                let fg = WinUserApi.GetForegroundWindow()
                let above = WinUserApi.GetWindow(hwnd, 3)
                output req (sprintf "%s target=%X fg=%X above=%X %s" phase (hwnd.ToInt64()) (fg.ToInt64()) (above.ToInt64()) (detail ()))
            with _ -> ()
    let record phase hwnd detail =
        if active () then recordAlways phase hwnd detail
    let recordGroup (group: obj) phase (hwnd: IntPtr) detail =
        if level = 2 && phase = "setZorder" then recordAlways phase hwnd detail
        elif level > 0 || phase = "retry-fire" || phase = "retry-result" then
            try
                let req, owner, _, _, at = snapshot ()
                if level = 0 || (req <> 0L && (level = 2 || obj.ReferenceEquals(owner, group)) && clock.ElapsedMilliseconds - at < 2000L) then
                    let fg = WinUserApi.GetForegroundWindow()
                    output req (sprintf "%s target=%X fg=%X %s" phase (hwnd.ToInt64()) (fg.ToInt64()) (detail ()))
            with _ -> ()
    let activation phase (hwnd: IntPtr) detail =
        if level > 0 then
            try
                let req, _, target, previous, at = snapshot ()
                if req <> 0L && (level = 2 || hwnd = target) && clock.ElapsedMilliseconds - at < 2000L then
                    let fg = WinUserApi.GetForegroundWindow()
                    // -1: previous is above target, 1: target is above previous, 0: unknown/equal.
                    let above a b =
                        let mutable cursor = b
                        let mutable found = false
                        let mutable remaining = 4096
                        while cursor <> IntPtr.Zero && not found && remaining > 0 do
                            cursor <- WinUserApi.GetWindow(cursor, 3)
                            found <- cursor <> IntPtr.Zero && cursor = a
                            remaining <- remaining - 1
                        found
                    let order = if hwnd = previous then 0 elif above hwnd previous then 1 elif above previous hwnd then -1 else 0
                    let sameThread = fg <> IntPtr.Zero && Win32Helper.GetWindowThreadId(hwnd) = Win32Helper.GetWindowThreadId(fg)
                    output req (sprintf "%s target=%X previous=%X fg=%X z=%d sameThread=%d %s"
                        phase (hwnd.ToInt64()) (previous.ToInt64()) (fg.ToInt64()) order (if sameThread then 1 else 0) (detail ()))
            with _ -> ()
    let beginClick (group: obj) (hwnd: IntPtr) (previous: IntPtr) force drag userInitiated =
        try
            let at = clock.ElapsedMilliseconds
            let req = lock gate (fun () ->
                serial <- serial + 1L
                latest <- (serial, group, hwnd, previous, at)
                serial)
            if level > 0 then
                let fg = WinUserApi.GetForegroundWindow()
                output req (sprintf "click target=%X previous=%X force=%d drag=%d userInitiated=%d fg=%X"
                    (hwnd.ToInt64()) (previous.ToInt64()) (if force then 1 else 0) (if drag then 1 else 0)
                    (if userInitiated then 1 else 0) (fg.ToInt64()))
                let sampleGate = obj()
                let mutable last = fg
                let mutable timer: Threading.Timer = null
                let sample _ =
                    lock sampleGate (fun () ->
                        try
                            let elapsed = clock.ElapsedMilliseconds - at
                            if elapsed < 400L then
                                let current = WinUserApi.GetForegroundWindow()
                                if current <> last then
                                    output req (sprintf "fg-change from=%X to=%X sinceClickMs=%d" (last.ToInt64()) (current.ToInt64()) elapsed)
                                    last <- current
                        with _ -> ()
                        // One-shot rearming avoids overlapping callbacks and ends at the deadline.
                        let remaining = 400L - (clock.ElapsedMilliseconds - at)
                        if remaining <= 0L then timer.Dispose()
                        else timer.Change(int (min 15L remaining), Threading.Timeout.Infinite) |> ignore)
                // Background sampling avoids UI message-pump stalls; no application state is written.
                timer <- new Threading.Timer(Threading.TimerCallback(sample), null, Threading.Timeout.Infinite, Threading.Timeout.Infinite)
                let remaining = 400L - (clock.ElapsedMilliseconds - at)
                if remaining <= 0L then timer.Dispose()
                else timer.Change(int (min 15L remaining), Threading.Timeout.Infinite) |> ignore
        with _ -> ()
#endif

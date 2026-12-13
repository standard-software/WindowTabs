namespace Bemo
open System
open System.Windows.Forms

// Debug-only trace of the tab drag pipeline (capture window, detection,
// enter/float, drop) to %APPDATA%\WindowTabs\drag_trace.log. Compiled out
// of Release builds.
module DragTrace =
#if DEBUG
    let private maxBytes = 2L * 1024L * 1024L
    let mutable private writes = 0
    let private gate = obj()
#endif

    // Takes a thunk, not a string. An argument is evaluated before the call,
    // so taking the message itself left every sprintf at every call site
    // running in release builds with only the file write compiled out.
#if DEBUG
    let log (f: unit -> string) =
#else
    let inline log (f: unit -> string) =
#endif
#if DEBUG
        try
            TraceWriter.write gate (fun () ->
                sprintf "%s [t%d] %s\r\n" (DateTime.Now.ToString("HH:mm:ss.fff")) Threading.Thread.CurrentThread.ManagedThreadId (f())) (fun line ->
                let dir = IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WindowTabs")
                let path = IO.Path.Combine(dir, "drag_trace.log")
                writes <- writes + 1
                if writes % 200 = 1 then
                    let info = IO.FileInfo(path)
                    if info.Exists && info.Length > maxBytes then
                        let previous = path + ".1"
                        try IO.File.Delete(previous) with _ -> ()
                        try IO.File.Move(path, previous) with _ -> ()
                IO.File.AppendAllText(path, line))
        with _ -> ()
#else
        ignore f
#endif

    // Snapshots cannot see every transient change or messages delivered to a
    // foreign process. Keep watching the original thread even if foreground
    // becomes NULL; record API failure separately from an inactive window.
#if DEBUG
    let activation (label: unit -> string) (watchedHwnd: IntPtr) =
#else
    let inline activation (label: unit -> string) (watchedHwnd: IntPtr) =
#endif
#if DEBUG
        log (fun () ->
            let gui tid =
                if tid = 0 then "unavailable" else
                let mutable info = GUITHREADINFO()
                info.cbSize <- Runtime.InteropServices.Marshal.SizeOf(info)
                let ok = WinUserApi.GetGUIThreadInfo(tid, &info)
                sprintf "ok=%b active=%X focus=%X capture=%X flags=%X" ok
                    (info.hwndActive.ToInt64()) (info.hwndFocus.ToInt64())
                    (info.hwndCapture.ToInt64()) info.flags
            let fg = WinUserApi.GetForegroundWindow()
            let fgThread = if fg = IntPtr.Zero then 0 else Win32Helper.GetWindowThreadId(fg)
            let watchedThread = if watchedHwnd = IntPtr.Zero then 0 else Win32Helper.GetWindowThreadId(watchedHwnd)
            let currentThread = WinBaseApi.GetCurrentThreadId()
            sprintf "activation: %s fgHwnd=%X fgThread=%d fg={%s} watchedHwnd=%X watchedThread=%d watched={%s} currentThread=%d current={%s}"
                (label()) (fg.ToInt64()) fgThread (gui fgThread)
                (watchedHwnd.ToInt64()) watchedThread (gui watchedThread) currentThread (gui currentThread))
#else
        ignore label
        ignore watchedHwnd
#endif

#if DEBUG
    let windowMessage (label: unit -> string) (msg: Win32Message) =
#else
    let inline windowMessage (label: unit -> string) (msg: Win32Message) =
#endif
#if DEBUG
        match msg.msg with
        | WindowMessages.WM_ACTIVATE
        | WindowMessages.WM_NCACTIVATE
        | WindowMessages.WM_ACTIVATEAPP
        | WindowMessages.WM_SETFOCUS
        | WindowMessages.WM_KILLFOCUS
        | WindowMessages.WM_MOUSEACTIVATE
        | WindowMessages.WM_SHOWWINDOW
        | WindowMessages.WM_CAPTURECHANGED ->
            activation (fun () ->
                sprintf "%s message hwnd=%X msg=%X wParam=%X lParam=%X"
                    (label()) (msg.hwnd.ToInt64()) msg.msg (msg.wParam.ToInt64()) (msg.lParam.ToInt64())) msg.hwnd
        | _ -> ()
#else
        ignore label
        ignore msg
#endif

    // Short caller list for pinpointing which of the many suspend/resume call
    // sites leaked a suspension. Debug builds only.
    let callers (depth: int) =
#if DEBUG
        try
            let frames = Diagnostics.StackTrace(2, false).GetFrames()
            if isNull frames then "" else
            frames
            |> Seq.truncate depth
            |> Seq.map (fun f ->
                let m = f.GetMethod()
                if isNull m then "?" else sprintf "    %s.%s" m.DeclaringType.Name m.Name)
            |> String.concat "\r\n"
        with _ -> ""
#else
        ignore depth
        ""
#endif

// Only windows explicitly parked by this drag are eligible for recovery.
// Targets run on different group threads; the action owns final recovery.
type DragWindowParking() =
    let gate = obj()
    let os = OS()
    let homes = Collections.Generic.Dictionary<IntPtr, int * int * Rect>()
    member this.park(hwnd) = lock gate <| fun () ->
        let window = os.windowFromHwnd(hwnd)
        if window.isWindow && not window.isMinimized then
            let bounds = window.bounds
            if not (homes.ContainsKey(hwnd)) && bounds.width > 0 && bounds.height > 0 && os.isOnScreen(bounds) then
                homes.[hwnd] <- (window.pid.pid, window.tid, bounds)
            window.hideOffScreen(None)
    member this.restore() = lock gate <| fun () ->
        for entry in homes do
            try
                let window = os.windowFromHwnd(entry.Key)
                let pid, tid, home = entry.Value
                if window.isWindow && window.pid.pid = pid && window.tid = tid &&
                   not window.isMinimized && not (os.isOnScreen(window.bounds)) then
                    window.move(home)
            with _ -> ()
        homes.Clear()

type IDragState =
    abstract member mouseMove : Pt -> unit
    abstract member dispose : unit -> unit

type DragDetectingStateInfo = {
    initialPt : Pt
    onBegin : unit -> unit
    }

type DragDetectingState(info:DragDetectingStateInfo) as this =
    // Screen distances are device pixels now that the process is DPI aware, so
    // the drag thresholds are scaled to keep the same physical feel: a fixed
    // 5 device px would fire after two thirds of the former mouse travel on a
    // 150% monitor, turning careful clicks into accidental drags.
    let dragStartDistance = 5.0 * Dpi.scaleForPoint info.initialPt
    interface IDragState with
        member this.mouseMove(ptScreen) =
            if ptScreen.distance(info.initialPt) > dragStartDistance then
                DragTrace.log (fun () -> sprintf "detect: threshold passed at %A" ptScreen)
                info.onBegin()
        member this.dispose() = ()

type DragCapturedStateInfo = {
    target : IDragDropTarget
    targetHwnd : IntPtr
    targetWindow : Window
    onDragOut : Pt -> unit
    }

type DragCapturedState(info:DragCapturedStateInfo) as this =
    // Device pixels for the strip's monitor (see DragDetectingState).
    let dragOutDistance = Dpi.px (Dpi.scaleForRect info.targetWindow.bounds) 20
    // A strip is left across its length: upwards or downwards for one that
    // runs left to right, sideways for one down a side of the window.
    let runsAcross =
        match info.target with
        | :? IGroupDragTarget as strip -> strip.runsAcross
        | _ -> true
    interface IDragState with
        member this.mouseMove(ptScreen) =
            let dragBounds =
                match info.target with
                | :? IReceiverDragTarget as receiver when receiver.isReceiver -> info.targetWindow.bounds
                | _ when runsAcross -> info.targetWindow.bounds.inflate(0, dragOutDistance)
                | _ -> info.targetWindow.bounds.inflate(dragOutDistance, 0)
            if dragBounds.containsPoint(ptScreen) then
                info.target.dragMove(info.targetWindow.ptToClient(ptScreen))
            else
                DragTrace.log (fun () -> sprintf "captured: out at %A, strip=%X bounds=%A" ptScreen (info.targetWindow.hwnd.ToInt64()) info.targetWindow.bounds)
                // Leaving the target (dragExit) is decided by onDragOut: going
                // on to another strip of the same group is not leaving it.
                info.onDragOut(ptScreen)
        member this.dispose() = ()

type DragFloatingStateInfo = {
    imageOffset : Pt
    targets: Map2<IntPtr, IDragDropTarget>
    animationWindow: AnimationWindow
    onDragIn: (IntPtr * Pt) -> unit
    }

type DragFloatingState(info:DragFloatingStateInfo) =
    let os = OS()
    let animationWindow = info.animationWindow
    interface IDragState with
        member this.mouseMove(ptScreen) =
            let targetHwnd = os.windowAtPt(ptScreen).hwnd
            if info.targets.tryFind(targetHwnd).IsSome then
                DragTrace.log (fun () -> sprintf "floating: in at %A, strip=%X bounds=%A" ptScreen (targetHwnd.ToInt64()) (os.windowFromHwnd(targetHwnd).bounds))
                animationWindow.setIsVisible(false)
                info.onDragIn(targetHwnd, ptScreen)
            else
                animationWindow.setLocation(ptScreen.sub(info.imageOffset))
                animationWindow.setIsVisible(true)
        member this.dispose() = animationWindow.setIsVisible(false)

type DragActionInfo = {
    targets : Map2<IntPtr, IDragDropTarget>
    notifications: Set2<IDragDropNotification>
    initialHwnd : IntPtr
    image : unit -> Img
    imageOffset : Pt
    initialPt : Pt
    data: obj
    onCancel : unit -> unit
    onBegin : unit -> unit
    onPreview : Pt option * IntPtr -> unit
    onDrop : Pt -> unit
    onEnd : unit -> unit
    }

type DragAction(info:DragActionInfo, dragId:int) as this =
    let os = OS()
    let dragScale = TabEdges.dragPreviewScale
    let Cell = CellScope(true, false)
    let ptScreenCell = Cell.create(info.initialPt)
    let dragStateCell = Cell.create(None:Option<IDragState>)
    let captureWindowCell = Cell.create(None:Option<IWindow>)
    let timer = new Timer()
    let invoker = InvokerService.invoker
    let animationWindowCell = Cell.create(None:Option<AnimationWindow>)

    // Check if left mouse button is physically pressed using GetAsyncKeyState
    let isLeftMouseButtonDown() =
        Win32Helper.IsKeyPressed(VirtualKeyCodes.VK_LBUTTON)
    let mutable moveCount = 0
    let mutable hasEnded = false
    let mutable previewFloating = false
#if DEBUG
    let mutable traceForeground = IntPtr.Zero
#endif

    let hasSideTargets =
        info.targets.values.any(fun target ->
            match target with
            | :? IGroupDragTarget as strip -> not strip.runsAcross
            | _ -> false)
    let mutable began = false
    let mutable ownSession : IOwnWindowDragSession option = None
    let mutable ownGroup : obj option = None
    let mutable activeTarget : IntPtr option = None

    let mutable hoverState : TabEdges.DragHoverState<IntPtr> option = None
    let mutable hoverEpoch = 0L
    let mutable hoverRestores : (unit -> unit) list = []
    let mutable stripHitCache : (IntPtr * IntPtr * bool * int64) option = None
    let hoverGroups =
        info.targets.values.list
        |> List.choose (fun target ->
            match target with
            | :? IGroupDragTarget as strip ->
                match strip.group with
                | :? IDragHoverGroup as hover -> Some(strip.group, hover)
                | _ -> None
            | _ -> None)
        |> List.distinctBy fst

    member private this.sameGroup(a, b) =
        match info.targets.tryFind a, info.targets.tryFind b with
        | Some(:? IGroupDragTarget as x), Some(:? IGroupDragTarget as y) -> obj.ReferenceEquals(x.group, y.group)
        | _ -> false

    member private this.exitTarget(hwnd) =
        if this.isOwnTarget hwnd then ownSession |> Option.iter (fun session -> session.leaving())
        info.targets.find(hwnd).dragExit()

    member private this.foreignTargetAt(pt: Pt, visible: IntPtr) =
        let visible = if TopEdgeGuardPlacement.isGuard visible then TopEdgeGuardPlacement.ownerOf visible else visible
        match info.targets.tryFind visible with
        | Some _ when not (this.isOwnTarget visible) -> Some visible
        | _ ->
            hoverGroups |> List.tryPick (fun (owner, hover) ->
                if ownGroup |> Option.exists (fun source -> obj.ReferenceEquals(source, owner)) then None
                elif hover.ownsHoverWindow visible then
                    hover.bodyDragTarget(pt, activeTarget) |> Option.filter (fun h -> info.targets.tryFind(h).IsSome)
                else None)

    member private this.hoverTick(pt: Pt) =
        if ownSession.IsSome && not hasEnded then
            let visible = this.visibleRoot(pt)
            let hoverWindow = if TopEdgeGuardPlacement.isGuard visible then TopEdgeGuardPlacement.ownerOf visible else visible
            let stripGroup =
                match info.targets.tryFind hoverWindow with
                | Some(:? IGroupDragTarget as strip) ->
                    match strip.group with
                    | :? IDragHoverGroup as hover -> Some(hover, Some info.data)
                    | _ -> None
                | _ -> None
            let candidate = stripGroup |> Option.orElseWith (fun () ->
                hoverGroups |> List.tryPick (fun (_, hover) ->
                    if hover.ownsHoverWindow hoverWindow then Some(hover, Some info.data) else None))
            // Foreign receivers now preview immediately on entry, including
            // their bodies. Retain the delayed hover only for the source.
            let candidate = candidate |> Option.filter (fun (hover, _) ->
                ownGroup |> Option.exists (fun owner -> obj.ReferenceEquals(owner, hover)) &&
                (activeTarget |> Option.exists this.isOwnTarget))
            let now = System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / System.Diagnostics.Stopwatch.Frequency
            let next, fire = TabEdges.dragHoverStep now (Dpi.px (Dpi.scaleForPoint pt) TabEdges.dragHoverSlop)
                                (candidate |> Option.map (fun _ -> visible)) (pt.x, pt.y) hoverState
            if next <> hoverState then hoverEpoch <- hoverEpoch + 1L
            hoverState <- next
            if fire then
                let epoch = hoverEpoch
                let captureHwnd, captureThread = this.captureWindow.hwnd, this.captureWindow.tid
                let captureHeld() =
                    let mutable gui = GUITHREADINFO()
                    gui.cbSize <- Runtime.InteropServices.Marshal.SizeOf(gui)
                    WinUserApi.GetGUIThreadInfo(captureThread, &gui) && gui.hwndCapture = captureHwnd
                ownSession |> Option.iter (fun session -> session.refreshHit())
                stripHitCache <- None
                candidate |> Option.iter (fun (hover, data) ->
                    hover.hoverFront(data, fun () ->
                        let mutable cursor = POINT()
                        if not (WinUserApi.GetCursorPos(&cursor)) then false
                        else
                            let current = cursor.ToPoint().Pt
                            TabEdges.dragHoverRequestValid hasEnded hoverEpoch epoch (captureHeld())
                                (isLeftMouseButtonDown()) (Win32Helper.IsKeyPressed(VirtualKeyCodes.VK_ESCAPE))
                                (Dpi.px (Dpi.scaleForPoint pt) TabEdges.dragHoverSlop)
                                (pt.x, pt.y) (current.x, current.y)
                                (this.visibleRoot(current) = visible && (activeTarget |> Option.exists this.isOwnTarget))))

    // Transparent pixels may hit a window BELOW the current strip. Cache only
    // the Z query, not membership or rectangles; release always refreshes it.
    member private this.stripKeeps(hwnd, visible, pt: Pt) =
        let stripWindow = os.windowFromHwnd(hwnd)
        let bounds = stripWindow.bounds
        let target = info.targets.find hwnd
        let horizontal = match target with :? IGroupDragTarget as s -> s.runsAcross | _ -> true
        let receiver = match target with :? IReceiverDragTarget as r -> r.isReceiver | _ -> false
        let inStrip = bounds.containsPoint pt
        let inMargin = TabEdges.ownWindowStripContains receiver horizontal (Dpi.px (Dpi.scaleForRect bounds) 20)
                            (bounds.x,bounds.y,bounds.width,bounds.height) (pt.x,pt.y)
        if not (inStrip || inMargin) then false
        else
            let foreign = info.targets.tryFind(visible).IsSome && not (this.sameGroup(hwnd,visible))
            let below =
                if not inStrip || foreign then false
                elif hwnd = visible then true
                else
                    let now = Diagnostics.Stopwatch.GetTimestamp()
                    match stripHitCache with
                    | Some(s,h,result,at) when s=hwnd && h=visible && now-at < Diagnostics.Stopwatch.Frequency/10L -> result
                    | _ ->
                        let result = TabEdges.ownWindowHomeUncovered TopEdgeGuardPlacement.above hwnd IntPtr.Zero visible
                        stripHitCache <- Some(hwnd,visible,result,now)
                        result
            let ownBody =
                match target with
                | :? IGroupDragTarget as s ->
                    match s.group with :? IDragHoverGroup as h -> h.ownsHoverWindow visible | _ -> false
                | _ -> false
            let desktop = visible = IntPtr.Zero || List.contains (os.windowFromHwnd(visible).className) ["Progman"; "WorkerW"]
            let outsideWork = Mon.fromPoint(pt) |> Option.exists (fun mon -> not (mon.workRect.containsPoint pt))
            TabEdges.dragStripKeeps inStrip inMargin foreign below ownBody desktop outsideWork

    member private this.isOwnTarget(hwnd) =
        match ownGroup, info.targets.tryFind hwnd with
        | Some owner, Some(:? IGroupDragTarget as target) -> obj.ReferenceEquals(owner, target.group)
        | _ -> false

    member private this.visibleRoot(pt) =
        let hwnd = os.windowAtPt(pt).hwnd
        let root = WinUserApi.GetAncestor(hwnd, GetAncestorConstants.GA_ROOT)
        let root = if root = IntPtr.Zero then hwnd else root
        // Some apps draw part of a member's frame as a separate owned
        // top-level window. Treat it as the member it belongs to.
        let owner = WinUserApi.GetAncestor(root, GetAncestorConstants.GA_ROOTOWNER)
        if owner <> IntPtr.Zero && owner <> root &&
           hoverGroups |> List.exists (fun (_, hover) -> hover.ownsHoverWindow owner) then owner
        else root

    member private this.traceActivation(phase) =
#if DEBUG
        DragTrace.activation (fun () -> sprintf "[d%d] %s" dragId phase) traceForeground
#else
        ignore phase
#endif

    member this.setNextState(newState:obj) =
        let newState = unbox<IDragState>(newState)
        dragStateCell.value.iter <| fun state -> state.dispose()
        dragStateCell.set(Some(newState))

    member this.captureWindow : Window = os.windowFromHwnd(captureWindowCell.value.Value.hwnd)

    // Ending a drag must be all-or-nothing in one direction only: whatever
    // fails while tearing down the capture window, the timer, the drag state
    // or the animation window, the terminal callback (onCancel / onEnd) still
    // has to run. It is what releases Desktop.isDragging and the controller's
    // single-drag slot; skipping it leaves the whole application in a state
    // where no further drag can start and updateAppWindows - hence all
    // auto-grouping - never runs again. Each step is therefore isolated, and
    // the whole thing runs at most once per drag.
    // Every way a drag can end funnels through here, so the terminal callback
    // - the one that releases Desktop.isDragging and the controller's
    // single-drag slot - is issued in exactly one place, exactly once.
    // dropAllowed is false when the drag is being abandoned rather than
    // completed: the teardown still runs, but no window is dropped.
    member this.captureEnded(ptScreen) =
        if not hasEnded && ownSession.IsSome then
            ownSession |> Option.iter (fun session -> session.refreshHit())
            stripHitCache <- None
            this.moveDrag(ptScreen)
        this.finish(ptScreen, true)

    // Abandon a drag that was left behind (see beginDrag). Releases the mouse
    // capture, the watchdog timer, the capture window and the animation window
    // before handing the slot back.
    member this.abort() = invoker.invoke <| fun () ->
        DragTrace.log (fun () -> sprintf "[d%d] abort: abandoning drag" dragId)
        this.finish(ptScreenCell.value, false)

    // A replacement drag must release its caller thread before rollback can
    // synchronously exit that caller's group. Resume there only after teardown.
    member this.requiresOwnRollback =
        not (List.isEmpty hoverRestores) ||
        (ownSession.IsSome && (activeTarget |> Option.exists (this.isOwnTarget >> not)))

    member this.abortThen(complete) =
        invoker.asyncInvoke <| fun () ->
            try this.finish(ptScreenCell.value, false)
            finally complete()

    member private this.finish(ptScreen, dropAllowed) =
        if hasEnded.not then
            hasEnded <- true
            hoverEpoch <- hoverEpoch + 1L
            DragTrace.log (fun () -> sprintf "[d%d] captureEnded: state=%s pt=%A drop=%b" dragId (match dragStateCell.value with Some s -> s.GetType().Name | None -> "none") ptScreen dropAllowed)
            let step name f =
                try f() with ex -> DragTrace.log (fun () -> sprintf "[d%d] captureEnded: %s FAILED %s" dragId name (ex.ToString()))
            step "hideSnapPreview" (fun () -> info.onPreview(None, IntPtr.Zero))
            let restoreParked() =
                match info.data with
                | :? TabDragInfo as data -> step "restoreParked" data.restoreParked
                | _ -> ()
            let state = dragStateCell.value
            if not dropAllowed then
                ownSession |> Option.iter (fun session ->
                    step "exitCancelledTarget" (fun () ->
                        activeTarget |> Option.iter (fun hwnd ->
                            if not (this.isOwnTarget hwnd) then this.exitTarget(hwnd)))
                    // Undo receiver visits before restoring the source. A revisit
                    // has its own snapshot, so repeated receivers unwind correctly.
                    for restore in hoverRestores do step "restoreReceiver" restore
                    hoverRestores <- []
                    step "restoreSource" session.cancel)
                restoreParked()
            // Non-source-owned drags can also have a receiver preview.
            if not dropAllowed then
                for restore in hoverRestores do step "restoreReceiver" restore
            hoverRestores <- []
            hoverGroups |> List.iter (fun (_, hover) -> step "endHover" (fun () -> hover.endHover(dropAllowed)))
            this.traceActivation("beforeReleaseCapture")
            step "releaseCapture" <| fun() -> this.captureWindow.releaseCapture()
            this.traceActivation("afterReleaseCapture")
            step "disposeCaptureWindow" <| fun() -> (captureWindowCell.value.Value :?> IDisposable).Dispose()
            this.traceActivation("afterDestroyCapture")
            step "disposeTimer" timer.Dispose
            step "disposeState" <| fun() -> state.iter(fun s -> s.dispose())
            step "disposeAnimation" <| fun() -> animationWindowCell.value.iter(fun window -> window.Dispose())
            let notifyTargets() =
                info.targets.values.iter <| fun target ->
                    step "target.dragEnd" <| fun() -> target.dragEnd()
            let notifyNotifications() =
                info.notifications.items.iter <| fun n ->
                    step "notification.dragEnd" <| fun() -> n.dragEnd()
            match state with
            | Some(:? DragDetectingState) ->
                // Call target.dragEnd on cancel too so the source decorator can
                // finalize state (e.g. reduce multi-select after a click that
                // never produced a drag past the 5px threshold). target.dragEnd
                // is idempotent — it just resets transient drag-state flags.
                // notifications.dragEnd is NOT called here because it pairs with
                // notifications.dragBegin (only emitted from dragDetect.onBegin).
                notifyTargets()
                if hasSideTargets && began then
                    notifyNotifications()
                    step "onEnd" info.onEnd
                else step "onCancel" info.onCancel
            | Some(:? DragCapturedState) ->
                notifyTargets()
                notifyNotifications()
                step "onEnd" info.onEnd
            | Some(:? DragFloatingState) ->
                notifyTargets()
                notifyNotifications()
                if dropAllowed then
                    try info.onDrop(ptScreen)
                    with _ -> restoreParked()
                step "onEnd" info.onEnd
            | _ ->
                // No state yet (the watchdog timer can tick before dragDetect
                // has set one): still hand the slot back.
                notifyTargets()
                if hasSideTargets && began then
                    notifyNotifications()
                    step "onEnd" info.onEnd
                else step "onCancel" info.onCancel
            ownSession |> Option.iter (fun session ->
                step "completeOwnSession" session.complete
                step "disposeOwnSession" session.Dispose)
            // Queue behind dragEnd (and source placement restoration), only at
            // the accepted destination. Neither cancellation nor floating drops
            // use this path; desktop drops retain their existing behavior.
            if dropAllowed && ownSession.IsSome then
                match state, activeTarget |> Option.bind info.targets.tryFind with
                | Some(:? DragCapturedState), Some(:? IGroupDragTarget as strip) ->
                    match strip.group with
                    | :? IDragHoverGroup as hover -> step "completeDrop" (fun () -> hover.completeDrop(info.data))
                    | _ -> ()
                | _ -> ()
            DragTrace.log (fun () -> sprintf "[d%d] captureEnded: done" dragId)

    // Shared by native mouse delivery and noninteractive lifecycle checks.
    member this.moveDrag(pt: Pt) =
        this.hoverTick(pt)
        let move() =
            match ownSession with
            | Some session ->
                let hit = this.visibleRoot(pt)
                let visible =
                    activeTarget |> Option.filter (fun hwnd ->
                        os.windowFromHwnd(hwnd).bounds.containsPoint pt && this.stripKeeps(hwnd, hit, pt))
                    |> Option.defaultValue hit
                let destination() = session.targetAt(pt, visible, activeTarget |> Option.filter this.isOwnTarget)
                let foreign = this.foreignTargetAt(pt, visible)
                let currentIsOwn = activeTarget |> Option.exists this.isOwnTarget
                match TabEdges.ownWindowPointerRoute activeTarget currentIsOwn foreign destination with
                | TabEdges.EnterForeign hwnd ->
                    activeTarget |> Option.iter (fun previous ->
                        if TabEdges.exitBeforeStripChange (fun a b -> this.sameGroup(a,b)) activeTarget hwnd then this.exitTarget(previous))
                    this.dragEnter(hwnd, pt, false)
                | TabEdges.MoveOwn hwnd ->
                    info.targets.find(hwnd).dragMove(os.windowFromHwnd(hwnd).ptToClient(pt))
                | TabEdges.EnterOwn hwnd ->
                    activeTarget |> Option.iter (fun previous ->
                        if not (this.isOwnTarget previous) then this.exitTarget(previous))
                    if not currentIsOwn then session.prepareReturn()
                    this.dragEnter(hwnd, pt, false)
                | TabEdges.LeaveOwn ->
                    // Body routing has exact bounds; strip exit hysteresis must
                    // not hold a source tab over another visible application.
                    activeTarget |> Option.iter this.exitTarget
                    let afterExit = this.visibleRoot(pt)
                    match this.foreignTargetAt(pt, afterExit) with
                    | Some target -> this.dragEnter(target, pt, false)
                    | None -> this.dragFloat()
                | TabEdges.ContinueDrag when foreign.IsSome && foreign = activeTarget ->
                    let hwnd = foreign.Value
                    info.targets.find(hwnd).dragMove(os.windowFromHwnd(hwnd).ptToClient(pt))
                | TabEdges.ContinueDrag ->
                    // A body's shared band decision is authoritative, including
                    // the reduced margin and protected center of small windows.
                    let rejectedBody =
                        activeTarget |> Option.bind info.targets.tryFind |> Option.exists (fun target ->
                            match target with
                            | :? IGroupDragTarget as strip ->
                                match strip.group with
                                | :? IDragHoverGroup as hover -> hover.ownsHoverWindow visible
                                | _ -> false
                            | _ -> false)
                    match activeTarget with
                    | Some hwnd when rejectedBody || (visible <> hwnd && not (this.stripKeeps(hwnd, visible, pt))) ->
                        this.exitTarget(hwnd)
                        this.dragFloat()
                    | _ -> dragStateCell.value.Value.mouseMove(pt)
            | None -> dragStateCell.value.Value.mouseMove(pt)
        if hasSideTargets || ownSession.IsSome then
            try move() with _ -> this.abort()
        else move()
        let floating = match dragStateCell.value with Some(:? DragFloatingState) -> true | _ -> false
        let show = floating && not hasEnded
        if show || previewFloating then
            previewFloating <- show
            try
                let image = animationWindowCell.value |> Option.map (fun window -> window.hwnd) |> Option.defaultValue IntPtr.Zero
                info.onPreview((if show then Some pt else None), image)
            with _ -> ()

    member this.wndProc (msg:Win32Message) =
        DragTrace.windowMessage (fun () -> sprintf "[d%d] capture" dragId) msg
        // The cursor itself, not the message's point: while a tab is dragged
        // over some windows, WM_MOUSEMOVE arrives now and then with an empty
        // lParam, and reading (0,0) from it dropped the tab out of the strip
        // and back in, over and over, with the mouse standing still.
        let ptScreen() =
            let mutable cursor = POINT()
            let ptScreen =
                if WinUserApi.GetCursorPos(&cursor) then cursor.ToPoint().Pt
                else this.captureWindow.ptToScreen(msg.lParam.location)
#if DEBUG
            let fromMsg = this.captureWindow.ptToScreen(msg.lParam.location)
            if fromMsg <> ptScreen then
                DragTrace.log (fun () -> sprintf "[d%d] wndProc: msg %d point %A, cursor %A" dragId msg.msg fromMsg ptScreen)
#endif
            ptScreenCell.set(ptScreen)
            ptScreen
        match msg.msg with
        | WindowMessages.WM_CAPTURECHANGED
        | WindowMessages.WM_CANCELMODE ->
            // ReleaseCapture during finish re-enters here; finish is idempotent.
            if not hasEnded then
                // A target can change capture during synchronous dragEnter.
                // Finish after that transition has returned to the owner loop.
                invoker.asyncInvoke <| fun () -> this.finish(ptScreenCell.value, false)
        | WindowMessages.WM_MOUSEMOVE when not hasEnded ->
            if moveCount < 3 then
                moveCount <- moveCount + 1
                DragTrace.log (fun () -> sprintf "[d%d] wndProc: WM_MOUSEMOVE #%d at %A" dragId moveCount (ptScreen()))
            // Also check physical mouse button state during mouse move
            // This catches the case where mouse was released but no up event was received
            if not (isLeftMouseButtonDown()) then
                DragTrace.log (fun () -> sprintf "[d%d] wndProc: button up during move" dragId)
                this.captureEnded(ptScreen())
            else
                this.moveDrag(ptScreen())
        | WindowMessages.WM_MOUSELEAVE
        | WindowMessages.WM_LBUTTONUP when not hasEnded ->
            DragTrace.log (fun () -> sprintf "[d%d] wndProc: msg %d" dragId msg.msg)
            this.captureEnded(ptScreen())
        | _ -> ()
        msg.def()

    member this.dragFloat() =
        activeTarget <- None
#if DEBUG
        DragTrace.log (fun () -> "[dockDrag] float")
#endif
        DragTrace.log (fun () -> sprintf "[d%d] dragFloat" dragId)
        this.setNextState <| DragFloatingState({
            targets = info.targets
            imageOffset = info.imageOffset.mulf(dragScale, dragScale)
            animationWindow = animationWindowCell.value.Value
            onDragIn = fun (targetHwnd, ptScreen) ->
                this.dragEnter(targetHwnd, ptScreen, false)
        })

    member this.dragEnter(targetHwnd, ptScreen, isInitial) =
        let target = info.targets.find(targetHwnd)
        let targetWindow = os.windowFromHwnd(targetHwnd)
        let ptTarget = targetWindow.ptToClient(ptScreen)
        let accepted = target.dragEnter info.data ptTarget
        match target with
        | :? IGroupDragTarget as strip ->
            match strip.group with
            | :? IDragHoverGroup as hover ->
                hover.takeHoverRestore() |> Option.iter (fun restore ->
                    hoverRestores <- TabEdges.dragRecordRestore restore hoverRestores)
            | _ -> ()
        | _ -> ()
        DragTrace.log (fun () -> sprintf "[d%d] dragEnter: target=%X initial=%b accepted=%b" dragId (targetHwnd.ToInt64()) isInitial accepted)
#if DEBUG
        DragTrace.log (fun () -> sprintf "[dockDrag] captured accepted=%b capture=%b" accepted this.captureWindow.hasCapture)
#endif
        if not hasEnded && accepted then
            // Enter can replace the receiver geometry with the actual strip.
            // Rebase against its final origin before the next mouse message.
            if ownSession.IsSome || hasSideTargets then
                target.dragMove(targetWindow.ptToClient(ptScreen))
            activeTarget <- Some targetHwnd
            this.setNextState <| DragCapturedState({
                target = target
                targetHwnd = targetHwnd
                targetWindow = targetWindow
                onDragOut = fun(ptScreen) ->
                    // Onto another strip of the same group: the dragged tab
                    // changes strip and stays in its group, so the strip it
                    // leaves is not told it has gone (that would take the
                    // window out of the group and put it back).
                    let nextHwnd = os.windowAtPt(ptScreen).hwnd
                    let sameGroup =
                        nextHwnd <> targetHwnd &&
                        match target, info.targets.tryFind(nextHwnd) with
                        | (:? IGroupDragTarget as here), Some(:? IGroupDragTarget as there) ->
                            obj.ReferenceEquals(here.group, there.group)
                        | _ -> false
                    if sameGroup then
                        DragTrace.log (fun () -> sprintf "[d%d] dragOut: to strip %X of the same group" dragId (nextHwnd.ToInt64()))
                        this.dragEnter(nextHwnd, ptScreen, false)
                    else
                        target.dragExit()
                        let targetHwnd = os.windowAtPt(ptScreen).hwnd
                        match info.targets.tryFind(targetHwnd) with
                        | Some(target) -> this.dragEnter(targetHwnd, ptScreen, false)
                        | None -> this.dragFloat()
            })
        elif not hasEnded then
            if isInitial then target.dragExit()
            this.dragFloat()

    member this.dragDetect() =
        this.setNextState <| DragDetectingState({
            initialPt = info.initialPt
            onBegin = fun() ->
                match info.targets.tryFind info.initialHwnd with
                | Some(:? IGroupDragTarget as strip) ->
                    match strip.group with
                    | :? IOwnWindowDragSource as source ->
                        ownSession <- source.beginOwnWindowDrag(info.data, fun h -> info.targets.tryFind(h).IsSome)
                        if ownSession.IsSome then ownGroup <- Some strip.group
                    | _ -> ()
                | _ -> ()
                let animationWindow = AnimationWindow(os)
                // Publish before preview generation: it can pump messages and
                // lose capture. finish must be able to dispose this window.
                animationWindowCell.set(Some animationWindow)
                animationWindow.setAlpha(byte(0xAA))
                let image = try Some(info.image().scale(dragScale)) with _ -> None
                if not hasEnded then
                    image |> Option.iter animationWindow.setImage
                    if hasSideTargets then began <- true
                    info.targets.values.iter <| fun target ->
                        if not hasEnded then target.dragBegin()
                    info.notifications.items.iter <| fun n ->
                        if not hasEnded then n.dragBegin()
                    if not hasEnded then info.onBegin()
                    if not hasEnded then this.dragEnter(info.initialHwnd, info.initialPt, true)
        })

    member this.start() =
        if captureWindowCell.value.IsSome then failwith "already started"
#if DEBUG
        traceForeground <- WinUserApi.GetForegroundWindow()
#endif
        this.traceActivation("beforeCreateCapture")
        captureWindowCell.set(Some(os.createWindow this.wndProc 0 0))
        this.traceActivation("afterCreateCapture")
        DragTrace.log (fun () ->
            sprintf "[d%d] captureWindow: hwnd=%X style=%X exStyle=%X visible=%b bounds=%A" dragId
                (this.captureWindow.hwnd.ToInt64()) this.captureWindow.style this.captureWindow.styleEx
                (WinUserApi.IsWindowVisible(this.captureWindow.hwnd)) this.captureWindow.bounds)
        this.traceActivation("beforeSetCapture")
        this.captureWindow.setCapture()
        this.traceActivation("afterSetCapture")
        DragTrace.log (fun () -> sprintf "[d%d] start: captureHwnd=%X hasCapture=%b lbuttonDown=%b fgHwnd=%X fgThread=%d myThread=%d" dragId
                                      (this.captureWindow.hwnd.ToInt64()) this.captureWindow.hasCapture (isLeftMouseButtonDown())
                                      (WinUserApi.GetForegroundWindow().ToInt64())
                                      (Win32Helper.GetWindowThreadId(WinUserApi.GetForegroundWindow()))
                                      (Win32Helper.GetWindowThreadId(this.captureWindow.hwnd)))
        // Use shorter interval (50ms) for more responsive mouse button state detection
        timer.Interval <- 50
        timer.Tick.Add <| fun _ ->
            if not hasEnded && Win32Helper.IsKeyPressed(VirtualKeyCodes.VK_ESCAPE) then
                this.finish(ptScreenCell.value, false)
            elif not hasEnded then
                let mutable cursor = POINT()
                // A failed cursor query (e.g. another input desktop) is not a drop.
                if WinUserApi.GetCursorPos(&cursor) then
                    let pt = cursor.ToPoint().Pt
                    let moved = pt <> ptScreenCell.value
                    ptScreenCell.set(pt)
                    if not (isLeftMouseButtonDown()) then
                        DragTrace.log (fun () -> sprintf "[d%d] timer: released at %A" dragId pt)
                        // Resolve the target at the current cursor, not the last
                        // mouse message; that message may never have arrived.
                        match dragStateCell.value with
                        | Some(:? DragDetectingState) -> ()
                        | Some state when ownSession.IsNone -> state.mouseMove(pt)
                        | _ -> ()
                        this.captureEnded(pt)
                    elif this.captureWindow.hasCapture.not then
                        this.finish(pt, false)
                    elif moved then
                        // A non-foreground capture window may receive no moves.
                        // Keep detection, preview and target tracking alive too.
                        this.moveDrag(pt)
                    if not hasEnded && isLeftMouseButtonDown() && this.captureWindow.hasCapture then this.hoverTick(pt)
        timer.Start()
        this.dragDetect()

type DragDropController(parent:IDragDropParent) =
    let lockObj = obj()
    let withLock = lock lockObj
    let Cell = CellScope(true, false)
    let targetsCell = Cell.create(Map2())
    let notificationsCell = Cell.create(Set2())
    let dragActionCell = Cell.create(None : DragAction option)
    let mutable nextDragId = 0
    interface IDragDrop with
        member x.registerNotification(notify) = withLock <| fun() ->
            notificationsCell.map(fun l -> l.add notify)
        member x.unregisterNotification(notify) = withLock <| fun() ->
            notificationsCell.map(fun l -> l.remove notify)
        member x.registerTarget((hwnd, target)) = withLock <| fun() ->
            targetsCell.map(fun targets -> targets.add hwnd target)
        member x.unregisterTarget(hwnd) = withLock <| fun() ->
            targetsCell.map(fun targets -> targets.remove hwnd)
        member x.beginDrag((initialHwnd, image, imageOffset, initialPt, data) as request) = withLock <| fun() ->
            nextDragId <- nextDragId + 1
            let dragId = nextDragId
            DragTrace.log (fun () -> sprintf "[d%d] beginDrag: strip=%X pt=%A busy=%b" dragId (initialHwnd.ToInt64()) initialPt dragActionCell.value.IsSome)
            // A new mouse-down on a tab means the previous drag is over,
            // whatever state its own teardown left behind. Abandon it properly
            // - mouse capture, watchdog timer, capture window and animation
            // window all have to go, and its terminal callback has to run -
            // rather than only dropping the reference, which would leave those
            // alive and a later tick of its timer free to disturb this drag.
            // Without this, one stuck slot silently swallowed every later drag
            // for the rest of the session.
            let mutable deferred = false
            match dragActionCell.value with
            | Some(stale) when stale.requiresOwnRollback ->
                deferred <- true
                let caller = InvokerService.invoker
                stale.abortThen(fun () -> caller.asyncInvoke(fun () -> withLock (fun () ->
                    // Superseded or released requests must not restart a drag.
                    if nextDragId = dragId && targetsCell.value.tryFind(initialHwnd).IsSome &&
                       Win32Helper.IsKeyPressed(VirtualKeyCodes.VK_LBUTTON) then
                        (x :> IDragDrop).beginDrag(request))))
            | Some(stale) ->
                (try stale.abort() with _ -> ())
                dragActionCell.set(None)
            | None -> ()
            if not deferred && dragActionCell.value.IsNone then
                let targets, notifications = targetsCell.value, notificationsCell.value
                let sourceLease =
                    match data with
                    | :? TabDragInfo as tabData -> Some(tabData.retainSource())
                    | _ -> None
                let releaseSource() = sourceLease |> Option.iter(fun lease -> lease.Dispose())
                let dragAction = DragAction({
                    targets = targets
                    notifications = notifications
                    initialHwnd = initialHwnd
                    image = image
                    imageOffset = imageOffset
                    initialPt = initialPt
                    data = data
                    onCancel = fun() -> 
                        dragActionCell.set(None)
                        releaseSource()
                    onBegin = fun() -> 
                        parent.dragBegin()
                    onPreview = fun (pt, image) -> parent.dragPreview(pt, data, image)
                    onDrop = fun pt ->
                        parent.dragDrop(pt, data)
                    onEnd = fun() ->    
                        try parent.dragEnd()
                        finally
                            dragActionCell.set(None)
                            releaseSource()
                }, dragId)
                dragActionCell.set(Some(dragAction))
                try dragAction.start()
                with _ ->
                    // Even a failed start must release the source-group lease.
                    dragAction.abort()
            ()


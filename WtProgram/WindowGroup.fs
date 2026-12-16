namespace Bemo
open System
open System.Collections.Generic
open System.Diagnostics
open System.Drawing
open System.Drawing.Imaging
open System.IO
open System.Reflection
open System.Threading
open System.Windows.Forms
open Bemo.Win32.Forms
open Newtonsoft.Json.Linq

// Invalidates pending retries across groups when a new interaction starts.
module private TabActivationRequests =
    let mutable private serial = 0L
    let current () = Interlocked.Read(&serial)
    let advance () = Interlocked.Increment(&serial) |> ignore

// Shared only by maintenance signature checks, never by placement decisions.
module private MaintenanceZorder =
    let private gate = obj()
    let private clock = Stopwatch.StartNew()
    let private lifetimeMs = 150L
    let mutable private cached : (int64 * IntPtr array) option = None
    let snapshot () =
        lock gate (fun () ->
            let now = clock.ElapsedMilliseconds
            match cached with
            | Some(takenAt, order) when now - takenAt < lifetimeMs -> order
            | _ ->
                let order = Win32Helper.GetWindowsInZOrder()
                // Age from before enumeration, so slow reads do not extend the TTL.
                cached <- Some(now, order)
                order)

/// Debug-only trace of window titles and tab texts: every name-change event a
/// group receives, every tab text it sets, and every tab whose text differs
/// from its window's title. Truncated at each start; Release builds drop it.
module TitleTrace =
#if DEBUG
    let private path =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "WindowTabs", "title_trace.log")
    let mutable private started = false
    let private gate = obj()
#endif
#if DEBUG
    let log (f: unit -> string) =
#else
    let inline log (f: unit -> string) =
#endif
#if DEBUG
        try
            TraceWriter.write gate (fun () ->
                sprintf "%s [t%d] %s\r\n" (DateTime.Now.ToString("HH:mm:ss.fff"))
                    Thread.CurrentThread.ManagedThreadId (f())) (fun line ->
                if not started then
                    started <- true
                    try File.WriteAllText(path, "") with _ -> ()
                File.AppendAllText(path, line))
        with _ -> ()
#else
        ignore f
#endif

#if DEBUG
module private MarginGeometryNative =
    [<System.Runtime.InteropServices.DllImport("user32.dll")>]
    extern nativeint GetThreadDpiAwarenessContext()
    [<System.Runtime.InteropServices.DllImport("user32.dll")>]
    extern bool IsWindowArranged(nativeint hwnd)
#endif

// A detached window may have no group while it is moved. Carry its immutable
// margin and intended base across that gap, without reading the old group's cells.
module FramePlacement =
    type MarginReader = int -> int * int * int * int
    [<NoEquality; NoComparison>]
    type Prepared = { margin: MarginReader; bounds: Rect; identity: int * int }
    let private pending = System.Collections.Concurrent.ConcurrentDictionary<IntPtr, Prepared>()
    let private identity hwnd = Win32Helper.GetWindowProcessId(hwnd), Win32Helper.GetWindowThreadId(hwnd)
    let private dpi (bounds: Rect) = max 96 (int (Math.Round(Dpi.scaleForRect bounds * 96.0)))
    let private convert f margin (bounds: Rect) =
        let input : WindowFrameMargin.Bounds = { x=bounds.x; y=bounds.y; width=bounds.width; height=bounds.height }
        let r : WindowFrameMargin.Bounds = f margin input
        Rect(Pt(r.x,r.y),Sz(r.width,r.height))
    let restoredBounds (window: Window) =
        if window.isMinimized || window.isMaximized then
            let normal = window.placement.rcNormalPosition
            if int(window.styleEx) &&& WindowsExtendedStyles.WS_EX_TOOLWINDOW <> 0 then normal
            else
                match Mon.fromHwnd(window.hwnd) with
                | Some mon -> normal.move(mon.workRect.x-mon.displayRect.x, mon.workRect.y-mon.displayRect.y)
                | None -> normal
        else window.bounds
    let read (hwnd: IntPtr) (margin: MarginReader) bounds =
        let amount = margin (dpi bounds)
        let result = convert WindowFrameMargin.outset amount bounds
        // An oversized interior setting must not create a negative snap size.
        let top, left, right, bottom = amount
        let result =
            if (top < 0 || left < 0 || right < 0 || bottom < 0) &&
               (result.width <= 0 || result.height <= 0) then bounds else result
#if DEBUG
        WindowFrameMargin.trace (sprintf "geometry-compensation name=snap-read-frame-margin hwnd=%X before=%A amountTLRB=%A base=%A"
                                    (int64 hwnd) bounds amount result)
#endif
        result
    let target (hwnd: IntPtr) (margin: MarginReader) bounds =
        let amount = margin (dpi bounds)
        let result = convert WindowFrameMargin.inset amount bounds
#if DEBUG
        WindowFrameMargin.trace (sprintf "geometry-compensation name=snap-write-frame-margin hwnd=%X base=%A amountTLRB=%A target=%A"
                                    (int64 hwnd) bounds amount result)
#endif
        result
    // Snap-only geometry: ordinary moves and size menus keep their old base.
    let snapInsets hwnd (margin: MarginReader) bounds =
        if margin (dpi bounds) <> (0,0,0,0) then (0,0,0,0)
        else
            try
                let window = OS().windowFromHwnd(hwnd)
                if window.isMinimized || window.isMaximized then (0,0,0,0)
                else
                    let outer = window.bounds
                    let mutable frame = RECT()
                    if DwmApi.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS,
                                                   &frame, 16) <> 0 then (0,0,0,0)
                    else
                        WindowFrameMargin.frameInsets
                            { x=outer.x; y=outer.y; width=outer.width; height=outer.height }
                            { x=frame.Left; y=frame.Top; width=frame.Right-frame.Left; height=frame.Bottom-frame.Top }
            with _ -> (0,0,0,0)
    let readSnap hwnd margin bounds =
        let visible = convert WindowFrameMargin.inset (snapInsets hwnd margin bounds) bounds
        read hwnd margin visible
    // Margin bases already represent the visible group. Ordinary zero-margin
    // moves still contain DWM borders; estimate those at the destination DPI.
    let previewVisible hwnd (margin: MarginReader) isSnap bounds =
        if isSnap || margin (dpi bounds) <> (0,0,0,0) then bounds
        else
            let window = OS().windowFromHwnd(hwnd)
            let sourceDpi = max 96 (int (WinUserApi.GetDpiForWindow(hwnd)))
            let scale value = int (Math.Round(float value * float (dpi bounds) / float sourceDpi))
            let top, left, right, bottom = snapInsets hwnd margin window.bounds
            convert WindowFrameMargin.inset (scale top, scale left, scale right, scale bottom) bounds

    let private snapBase hwnd margin bounds =
        let amount = snapInsets hwnd margin bounds
        convert WindowFrameMargin.outset amount bounds
    let moveSnap (window: Window) margin (bounds: Rect) =
        // Multi-tab detach also enters here without a position-first move.
        // Wait for its destination DPI before sampling the non-client frame.
        if Dpi.scaleForRect window.bounds <> Dpi.scaleForRect bounds then
            let initialDpi = WinUserApi.GetDpiForWindow(window.hwnd)
            window.setPositionOnly bounds.x bounds.y
            let mutable elapsed = 0
            while elapsed < 200 && WinUserApi.GetDpiForWindow(window.hwnd) = initialDpi do
                Thread.Sleep(10)
                elapsed <- elapsed + 10
            if WinUserApi.GetDpiForWindow(window.hwnd) <> initialDpi then Thread.Sleep(20)
        let beforeDpi = WinUserApi.GetDpiForWindow(window.hwnd)
        let wanted = target window.hwnd margin (snapBase window.hwnd margin bounds)
        window.move(wanted)
        // A cross-monitor move can change the non-client frame. Measure the
        // destination window, without assuming that insets scale linearly.
        if WinUserApi.GetDpiForWindow(window.hwnd) <> beforeDpi then Thread.Sleep(20)
        let settled = target window.hwnd margin (snapBase window.hwnd margin bounds)
        if settled <> wanted then window.move(settled)
#if DEBUG
        let amount = bounds.top-settled.top, bounds.left-settled.left,
                     settled.right-bounds.right, settled.bottom-bounds.bottom
        WindowFrameMargin.trace (sprintf "geometry-compensation name=snap-invisible-frame amountTLRB=%A corrected=%b"
                                    amount (settled <> wanted))
#endif
        settled
    let prepare hwnd margin bounds =
        // Drop abandoned placements whose native window identity has changed.
        for pair in pending.ToArray() do
            if identity pair.Key <> pair.Value.identity then
                (pending :> ICollection<KeyValuePair<IntPtr, Prepared>>).Remove(pair) |> ignore
        pending.[hwnd] <- { margin=margin; bounds=bounds; identity=identity hwnd }
    let take hwnd =
        match pending.TryRemove(hwnd) with
        | true, value when identity hwnd = value.identity -> Some value
        | _ -> None
    let moveDetached (window: Window) margin bounds =
        let wanted = target window.hwnd margin bounds
        prepare window.hwnd margin bounds
        try
            window.move(wanted)
#if DEBUG
            WindowFrameMargin.trace (sprintf "geometry-compensation name=snap-write-frame-margin-result hwnd=%X base=%A target=%A actual=%A"
                                        (int64 window.hwnd) bounds wanted window.bounds)
#endif
        with _ -> take window.hwnd |> ignore; reraise()

    let prepareSnap hwnd margin bounds =
        prepare hwnd margin (snapBase hwnd margin bounds)
    let moveDetachedSnap (window: Window) margin bounds =
        if margin (dpi bounds) <> (0,0,0,0) then moveDetached window margin bounds
        else
            try
                let wanted = moveSnap window margin bounds
                // Store the ordinary group base, so joining does not apply the
                // snap compensation again or seed it as an external frame margin.
                prepare window.hwnd margin (read window.hwnd margin wanted)
            with _ -> take window.hwnd |> ignore; reraise()

type WindowGroup(plugins:List2<IPlugin>) as this =
    let Cell = CellScope(true)
    let _bb = Blackboard()
    let invoker = InvokerService.invoker
    let _os = OS()
    let frameMargins = WindowFrameMargin.Cache()
    let configuredInsets = Dictionary<IntPtr, FramelessWindow.Insets>()
    let normalMoveInsets = Dictionary<IntPtr, int * WindowFrameMargin.Margin>()
    let mutable maximizedScreenMove = false
    let hasConfiguredInsets = FramelessWindowSettings.hasInsets()
    let mutable marginPollIndex = 0
    // Each group remembers what it applied even when another group sampled first.
    let appliedMargins = Dictionary<IntPtr, WindowFrameMargin.Sticky>()
    let mutable placementSource = IntPtr.Zero
    let joinClock = Stopwatch.StartNew()
    let joinPlacements = Dictionary<IntPtr, JoinSelfMove.State>()
#if DEBUG
    let mutable lastSnapGeometry : string option = None
#endif
    let addedEvent = Event<_>()
    let movedEvent = Event<IntPtr*int>()
    // Native front-member geometry signals, delivered on the group thread.
    let snapRoomBounds = System.Collections.Generic.Dictionary<IntPtr, Rect>()
    let snapRoomPendingWrites = System.Collections.Generic.HashSet<IntPtr>()
    let snapRoomEvent = Event<bool>()
    let snapRoomStateEvent = Event<unit>()
    let removedEvent = Event<_>()
    let exitedEvent = Event<_>()
    // Raised when this group's lock changes, from its own menu or from the
    // dialog: the top edge band follows it (see TabStripDecorator).
    let lockChangedEvent = Event<unit>()
    let flashEvent = Event<_>()
    let foregroundEvent = Event<_>()
#if DEBUG
    let mutable dockStackTrace : (IntPtr * (IntPtr * bool) list) option = None
#endif

    let isDestroyed = Cell.create(false)
    let retryGate = obj()
    let mutable tabActivationRetry : (IntPtr * IntPtr * int64 * int64 * bool * bool) option = None
    let mutable tabActivationRetryReady = false
    let mutable tabActivationRetryRunning = false
    let mutable tabActivationRetrySkippedSaveZorder = false
    let mutable tabDragOwners = 0
    let mutable destroyAfterTabDrag = false
    let zorderCell = Cell.create(List2<IntPtr>())
    // Set of inactive tabs that the user has "selected" via Shift/Ctrl click.
    // The active tab (zorder.head) is NEVER part of this set; treat it
    // implicitly as another action target alongside the selected ones. The
    // set is cleared by a plain left click on any tab and by adding/removing
    // windows from the group.
    let selectedTabsCell = Cell.create(Set2<IntPtr>())
    let mutable addTabRetentions : Map<Guid, int64 * AddTabButton.Retention<IntPtr>> = Map.empty
    let mutable addTabArrivals : Map<IntPtr, int64> = Map.empty
    let prevTop = Cell.create(None)
    let placement = Cell.create(None:Option<Rect * OSWindowPlacement>)
    // Actual outer bounds include the maximized frame; placement uses work-area bounds.
    let mutable maximizedFrameBounds : Rect option = None
    let mutable childPlacementPending = false
    let followerPlacements = FollowerPlacementQueue()
    let synchronousFollowers = System.Collections.Generic.HashSet<IntPtr>()
    let windowsCell = Cell.create(Set2())
    // Membership is immutable. Publish on the owner before Cell listeners run;
    // drag-thread hit tests must not enter this group's dependency stack.
    let zorderSnapshot = zorderCell.createSnapshot()
    let windowsSnapshot = windowsCell.createSnapshot()
    let _ts = ref None 
    let inMoveSize = Cell.create(false)
    // Thread-safe mirror of inMoveSize for cross-thread reads (the main
    // thread's untabbable-window scan must spare groups whose child windows
    // are parked off-screen during a move/size)
    [<VolatileField>]
    let mutable inMoveSizeSnapshot = false
    // While the group is minimizing/restoring, ignore HSHELL_FLASH:
    // background windows whose activation is denied during the state change
    // would otherwise flash their tab (group-thread only)
    let mutable suppressFlashUntil = DateTime.MinValue
    // Echoes of the group's own minimize/restore: every window changed
    // by group operations fires its own MINIMIZESTART/END, and one
    // arriving late — after a newer user operation — used to flip the whole
    // group back (the minimize<->restore oscillation). Events matching a
    // recorded expectation are consumed and ignored (group-thread only).
    let pendingMinMaxEchoes = Dictionary<IntPtr * WinEvent, DateTime>()
    // After a group restore, the siblings un-minimize asynchronously and each
    // surfaces over the window the user restored. These track that window and
    // a deadline so every sibling-surfacing event can push it back to the
    // front (a single delayed timer fired too late — the group thread was
    // busy processing the surfacing events). (group-thread only)
    let mutable restoreFrontHwnd = IntPtr.Zero
    let mutable restoreFrontUntil = DateTime.MinValue
    // Only members present when the hold starts are restoring siblings.
    let mutable restoreFrontMembers : Set<IntPtr> = Set.empty
    let foregroundCell = Cell.create(_os.foreground.hwnd)
    let prevForegroundCell = ref None
    let isMinimized hwnd = this.os.windowFromHwnd(hwnd).isMinimized
    let hookCleanup = Cell.create(Map2<IntPtr, IDisposable>())
    let captionDragOwner = obj()
    // Whether this group's windows are locked in place. The dialog's setting
    // is the value a new group starts from, and changing it there applies to
    // every group, exactly as the snap margin behaves; the tab menu then
    // overrides it for one group. While it is on, the group's windows are
    // registered in CaptionDragTargets, which is what puts the input hook up
    // (see CaptionDragPlugin) and what the hook filters presses by.
    //
    // It also arms the fallback for drags the hook could not stop (see
    // CaptionDragFallback); that session belongs to one window and to the
    // press (sequence number) that armed it. (group-thread only)
    let mutable captionDragEnabled = false
    let mutable fallbackSession : CaptionDragFallback.Session option = None
    let mutable fallbackHwnd = IntPtr.Zero
    let mutable fallbackPressSequence = 0L
    let mutable fallbackCorrections = 0
    // One queued correction at a time; it reads the latest rectangle anyway.
    let mutable fallbackCorrectionQueued = false
    let shellHookWindow = Cell.create(None)
    let winEventHandler = Cell.create(None)
    let isDraggingCell = Cell.create(false)
    let isDraggingExport = Cell.export <| fun() -> isDraggingCell.value
    let zorderExport = Cell.export <| fun() -> zorderCell.value
    let isVisibleCell = Cell.create(false)
    // Tab groups per virtual desktop (Shared/VirtualDesktopGroups.fs). A window
    // shown on all desktops is a member of one group per desktop; this is
    // whether this group is the one of the desktop being looked at, as the
    // main thread's pass last decided, and which desktop it belongs to. Both
    // are written from the main thread and read from this group's thread and
    // its decorator's.
    [<VolatileField>]
    let mutable desktopShown = true
    [<VolatileField>]
    let mutable desktopHomeValue : Guid option = None
    // Ownerless strips are explicitly hidden on desktops with no shown group.
    let desktopHiddenCell = Cell.create(false)
    let desktopChangedEvent = Event<unit>()
    let stripClock = Stopwatch.StartNew()
    // Owned exclusively by the group thread; checked only on removal/arrival.
    let mutable hiddenReplacement : HiddenReplacement.Pending<IntPtr> option = None
    let mutable stripPreview : VirtualDesktopGroups.StripPreview option = None
    let mutable stripClickedAt = DateTime.MinValue
#if DEBUG
    let mutable stripPassSkipped = 0
#endif
    let mutable appliedStripView : (bool * VirtualDesktopGroups.StripView) option = None
    let mutable shellStripHold = false
    let mutable shellStripHoldAttempted = false
    let mutable shellStripHoldUntil = 0L
    let mutable stripView : VirtualDesktopGroups.StripView =
        { current=None; presence=Map.empty; noticeTick=None }
    // A safety net only: reorder, foreground and placement events drive the
    // strip; the tick catches what none of them reports.
    let stripMaintenanceTimer = new System.Windows.Forms.Timer(Interval = 250)
    let mutable stripRepairing = false
    let mutable stripSwitchUntil = 0L
#if DEBUG
    let mutable stripSwitchTrace : obj = null
    let mutable stripSkipTrace : string option = None
#endif
    let stripSwapRetry = VirtualDesktopGroups.StripSwapRetry()
    let mutable stripSwapTarget : IntPtr option = None
    // What the last full refresh left behind (see stripStateSignature), and
    // when a reorder notification last started one.
    let mutable lastStripSignature : obj = null
    let mutable lastStripRefreshAt = 0L
    let mutable lastReorderRefresh = -1000L
    let mutable taskbarOrderMode = unbox<string>(Services.settings.getValue "taskbarOrderMode")
    let mutable taskbarOrderEnabled = taskbarOrderMode <> "none"
    let mutable taskbarPositionObserved : IntPtr list option = None
    let mutable taskbarPositionCompleted : IntPtr list option = None
    let mutable taskbarPositionRetries = 0
    let mutable taskbarPositionProgress = TaskbarAppId.PositionProgress()
    let mutable taskbarIdAppliedHook: IDisposable option = None
    let mutable taskbarOrderTimer : IDisposable option = None
    let mutable taskbarOrderWork : System.Threading.CancellationTokenSource option = None
    let mutable taskbarOrderChangedAt = 0L
    let mutable taskbarOrderSource = "initial"
    let mutable taskbarOrderSettleMs = 2000
    let mutable taskbarOrderObserved : (IntPtr * Set<IntPtr>) option = None
    let mutable taskbarOrderFront : IntPtr option = None
    let mutable taskbarOrderCompleted : (IntPtr * Set<IntPtr>) option = None
    let mutable stripGroupMinimized = false
    let mutable stripOrderHook : IDisposable option = None
    let mutable stripPredictionHook : IDisposable option = None
    let mutable lastPredictionId = 0L
#if DEBUG
    let mutable predictedContent : (int64 * int * IntPtr option * IntPtr list * IntPtr list) option = None
#else
    let mutable predictedContent : unit option = None
#endif
    let mutable predictingOtherGroup = false
    // Who each member was when it joined (VirtualDesktopGroups.Identity), so
    // that a handle Windows has given to another window since is not moved
    // along with a window shown on all desktops. This group's thread only.
    let memberIdentities = Dictionary<IntPtr, VirtualDesktopGroups.Identity option>()

    let isMaximizedExport = Cell.export <| fun() ->
        zorderCell.value.tryHead.exists(fun hwnd -> this.os.windowFromHwnd(hwnd).isMaximized)

    let isFullscreenExport = Cell.export <| fun() ->
        zorderCell.value.tryHead.exists(fun hwnd -> this.os.windowFromHwnd(hwnd).isFullscreen)

    let boundsExport = Cell.export <| fun() ->
        placement.value.bind <| fun(rect,placement) -> 
            if isVisibleCell.value then Some(rect) else None

    let isForegroundExport = Cell.export <| fun() ->
        zorderCell.value.any((=) foregroundCell.value)

    let shouldHideTabs () =
        // Read reactive state before settings. Even if a settings read fails,
        // Cell.listen must retain its fullscreen dependency.
        let isFullscreen = isFullscreenExport.value
        let isMoving = inMoveSizeSnapshot
        try
            TabBehaviorPolicy.hideTabs
                (Services.settings.getValue("hideTabsOnFullscreen") :?> bool)
                isFullscreen
                (Services.settings.getValue("hideTabsWhileMoving") :?> bool)
                isMoving
        with _ -> false

    let shouldShowTabStrip () =
        isVisibleCell.value && not (shouldHideTabs()) && not desktopHiddenCell.value

    let updateTabVisibility () =
        match !_ts with
        | Some(ts: TabStrip) -> ts.visible <- shouldShowTabStrip()
        | None -> ()

    // Per-group tab position: always has a concrete value (TopLeft/TopRight)
    let mutable perGroupTabPosition : string = "TopRight"
    // Per-group snap tab height margin: always has a concrete value
    let mutable perGroupSnapTabMarginMode = SnapTabMarginMode.none

    // Track the margin-shrunk size for each hwnd, so we know when to compensate on read
    // Key: hwnd, Value: (shrunkWidth, shrunkHeight) that was last applied
    let marginShrunkSizes = Cell.create(Map.empty<IntPtr, (int * int)>)
    // Where each window was before hideChildWindows parked it off screen.
    let mutable parkedBounds : Map<IntPtr, Rect> = Map.empty
    let pendingBackgroundMoves = System.Collections.Generic.Dictionary<IntPtr, int64>()
    let mutable backgroundMoveGeneration = 0L
    // Native rectangles written by this group's normal shared-member following.
    let sharedPlacementWrites = System.Collections.Generic.Dictionary<IntPtr, Rect * int>()

    member this.init(ts:TabStrip) =
        _ts := Some(ts)
        let stripHwnd = ts.hwnd
#if DEBUG
        Bemo.Win32.GroupCallTrace.Register(stripHwnd)
#endif
        taskbarIdAppliedHook <- Some(TaskbarAppId.groupIdApplied.Subscribe(fun group ->
            if group = stripHwnd then
                this.invokeAsync (fun () ->
                    if taskbarOrderMode = "position" && not isDestroyed.value then
                        taskbarOrderTimer |> Option.iter (fun timer -> timer.Dispose())
                        taskbarOrderTimer <- None
                        this.cancelTaskbarOrderWork()
                        taskbarOrderCompleted <- None
                        taskbarPositionCompleted <- None
                        // Replace the group proof without touching worker-owned state.
                        taskbarPositionProgress <-
                            TaskbarOrderPolicy.positionProgressAfterNotification "id-applied" taskbarPositionProgress
                            |> Option.defaultWith (fun () -> TaskbarAppId.PositionProgress())
                        this.taskbarTabOrder() |> List.tryHead |> Option.iter (fun front ->
                            this.requestTaskbarOrder(front, true, "id-applied")))))
        TopEdgeGuardPlacement.registerStripOwner stripHwnd
            VirtualDesktopGroups.stripOwnerRequest
#if DEBUG
            (fun reason previous requested owner actual ->
                VirtualDesktopTrace.handover (fun () ->
                    // Only immutable publications and native HWND state here,
                    // including when a wrong-thread request was rejected.
                    let state = VirtualDesktopGroups.Live.snapshot()
                    let strip = _os.windowFromHwnd(stripHwnd)
                    sprintf "owner strip=%X source=%s from=%X/%A requested=%X to=%X/%A actual=%X blocked=%b visible=%b cloak=%A"
                        (stripHwnd.ToInt64()) reason (previous.ToInt64())
                        (VirtualDesktopGroups.Live.read state previous).presence
                        (requested.ToInt64()) (owner.ToInt64()) (VirtualDesktopGroups.Live.read state owner).presence
                        (actual.ToInt64()) (requested <> owner) strip.isVisible strip.cloakedValue))
#endif
        this.setTsParent(IntPtr.Zero)
        stripPredictionHook <- Some(VirtualDesktopGroups.Live.predictions.Subscribe(fun request ->
            invoker.tryAsyncInvoke(fun () -> this.withUpdate(fun () -> this.applyStripPrediction(request))) |> ignore))
        stripMaintenanceTimer.Tick.Add(fun _ ->
#if DEBUG
            Bemo.Win32.GroupCallTrace.Beat()
#endif
            this.invokeAsync (fun () ->
                if desktopShown then
                    for hwnd in joinPlacements.Keys |> Seq.toArray do
                        this.observeJoinPosition(hwnd) |> ignore
                this.refreshStripState("maintenance")))
        stripMaintenanceTimer.Start()
        // Every window of every application raises this, child windows
        // included; only a top-level window can come between the strip and
        // its group. One refresh per 50 ms is enough: what is dropped here the
        // maintenance tick still sees.
        stripOrderHook <- Some(_os.setSingleWinEvent WinEvent.EVENT_OBJECT_REORDER (fun hwnd ->
            let now = stripClock.ElapsedMilliseconds
            let topLevel =
                try (int64 (WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE)) &&& 0x40000000L) = 0L
                with _ -> true
            if topLevel && (this.stripSwitchActive || now - lastReorderRefresh >= 50L) then
                lastReorderRefresh <- now
                this.invokeAsync (fun () -> this.refreshStripState("global-reorder"))
#if DEBUG
            elif topLevel then this.traceStripSkip("throttled")
#endif
            ))

        // Apply default setting for tab position
        let defaultPosition = Services.settings.getValue("tabPositionByDefault") :?> string
        perGroupTabPosition <- defaultPosition
        let alignment =
            match defaultPosition with
            | "TopLeft" -> TopLeft
            | _ -> TopRight
        ts.setAlignment(ts.direction, alignment)

        // Apply default setting for snap tab height margin
        let defaultSnapMargin =
            try Services.settings.getValue("snapTabMarginMode") :?> string |> SnapTabMarginMode.normalize
            with _ -> SnapTabMarginMode.none
        perGroupSnapTabMarginMode <- defaultSnapMargin

        captionDragEnabled <-
            try Services.settings.getValue("lockWindowPosition") :?> bool
            with _ -> false

        // Apply default setting for hiding tabs when inside
        let hideTabsMode = Services.settings.getValue("hideTabsWhenDownByDefault") :?> string
        match hideTabsMode with
        | "down" -> _bb.write("autoHide", true)
        | "doubleclick" -> _bb.write("autoHideDoubleClick", true)
        | "never" -> () // Do nothing
        | _ -> _bb.write("autoHideDoubleClick", true)  // Default to "doubleclick" for invalid/unknown values

        winEventHandler.set(Some(
            _os.setWinEventHook(WinEvent.EVENT_SYSTEM_FOREGROUND, WinEvent.EVENT_SYSTEM_FOREGROUND,
                (fun _ _ hwnd _ _ _ _ -> this.main(hwnd, WinEvent.EVENT_SYSTEM_FOREGROUND)), 0, 0,
                beforePost = (fun hwnd -> this.observeTabActivationForeground(hwnd); true))))
            
        shellHookWindow.set(Some(_os.registerShellHooks this.shellEvents))
        
            
        isMaximizedExport.init()
        isFullscreenExport.init()
        isDraggingExport.init()
        zorderExport.init()
        boundsExport.init()
        isForegroundExport.init()

        // Seed the strip so it has an appearance before its first placement.
        // Appearance and scale go in together (TabStrip.setTabAppearance).
        //
        // There is deliberately NO settings listener here: the decorator owns
        // that (TabStripDecorator.init, "tabAppearance" -> updateTsPlacement),
        // and it re-pushes the appearance AND the placement bounds from one
        // scale query. A second listener that pushed only the appearance would
        // leave the strip box sized for the old settings until the next bounds
        // event.
        let seedScale = this.dpiScale
        this.ts.setTabAppearance(this.tabAppearanceAt seedScale, seedScale)

        let refreshButtonModes () =
            this.ts.setButtonModes(
                unbox<string>(Services.settings.getValue "tabCloseButton"),
                unbox<string>(Services.settings.getValue "tabPinButton"))
        refreshButtonModes()
        for key in ["tabCloseButton"; "tabPinButton"] do
            Services.settings.notifyValue key (fun _ -> this.invokeAsync refreshButtonModes)

        Services.settings.notifyValue "taskbarOrderMode" <| fun value ->
            this.invokeAsync <| fun () ->
                this.cancelTaskbarOrder("mode-change")
                taskbarOrderMode <- unbox<string>(value)
                taskbarOrderEnabled <- taskbarOrderMode <> "none"
                if not taskbarOrderEnabled then this.cancelTaskbarOrder("disabled")
                elif not isDestroyed.value then
                    zorderCell.value.tryHead |> Option.iter (fun front -> this.requestTaskbarOrder(front, true, "mode"))

        // Apply the dialog's mode to every group, including menu overrides.
        Services.settings.notifyValue "snapTabMarginMode" <| fun value ->
            this.invokeAsync <| fun() -> this.snapTabMarginMode <- unbox<string>(value)

        // Turning "lock window position" off drops an armed fallback at once,
        // even in the middle of a drag.
        // Changing it in the dialog applies to all groups, as the snap margin
        // does, and overwrites whatever a group was set to from its own menu.
        Services.settings.notifyValue "lockWindowPosition" <| fun value ->
            this.invokeAsync <| fun() ->
                this.applyLockWindowPosition(unbox<bool>(value))
                lockChangedEvent.Trigger()

        // Listen for hideTabsWhenDownByDefault changes
        Services.settings.notifyValue "hideTabsWhenDownByDefault" <| fun value ->
            this.invokeAsync <| fun() ->
                let hideMode = unbox<string>(value)
                // Clear all hide settings first
                _bb.write("autoHide", false)
                _bb.write("autoHideMaximized", false)
                _bb.write("autoHideDoubleClick", false)
                // Set new mode
                match hideMode with
                | "down" -> _bb.write("autoHide", true)
                | "doubleclick" -> _bb.write("autoHideDoubleClick", true)
                | "never" -> () // Do nothing
                | _ -> _bb.write("autoHideDoubleClick", true)  // Default to "doubleclick" for invalid/unknown values

        Cell.listen <| fun() ->
            this.ts.zorder <- zorderCell.value.map(Tab)
            
        Cell.listen <| fun() ->
            this.ts.foreground <- this.foregroundTab
        
        Cell.listen <| fun() ->
            // Membership and ordering changes must keep the strip ownerless
            // and immediately above the group's actual front window.
            this.updateStripOwner()

        // TabStrip owns a separate CellScope. Subscribe to explicit changes and
        // read the settled order on this group's thread after the strip batch.
        this.ts.orderChanged.Add(fun source ->
            if taskbarOrderMode = "position" then
                this.invokeAsync (fun () ->
                    if taskbarOrderMode = "position" && not isDestroyed.value then
                        let order: IntPtr list = this.taskbarTabOrder()
#if DEBUG
                        TaskbarOrderTrace.write this.hwnd "order-notice" (sprintf "source=%s count=%d order=%s" source order.Length (TaskbarOrderTrace.handles order))
#endif
                        order |> List.tryHead |> Option.iter (fun front -> this.requestTaskbarOrder(front, false, source))))

        Cell.listen updateTabVisibility

        // Listen for hideTabsOnFullscreen setting changes
        Services.settings.notifyValue "hideTabsOnFullscreen" <| fun _ ->
            this.invokeAsync updateTabVisibility

        Services.settings.notifyValue "hideTabsWhileMoving" <| fun _ ->
            this.invokeAsync updateTabVisibility

        Services.registerLocal(this)

        plugins.iter <| fun p -> p.init()

    member this.foreground
        with get() = foregroundCell.value
        and set(value) =
            // Record the newcomer taking focus even if a sibling activates next.
            this.cancelRestoreFront(value, false) |> ignore
            let prev = foregroundCell.value
            if prev <> value then
                foregroundCell.set(value)
                foregroundEvent.Trigger()

#if DEBUG
    // Read cached desktop evidence only; unknown is distinct from away.
    member this.traceDockDrag(phase: string, edge: TabEdges.Edge, dragged: IntPtr) =
        DragTrace.log (fun () ->
            let handle = Option.map (fun (Tab h) -> h) >> Option.defaultValue IntPtr.Zero
            let selected = handle this.ts.zorder.tryHead
            let state = VirtualDesktopGroups.Live.snapshot()
            let known h = VirtualDesktopGroups.Live.isFresh state &&
                          (VirtualDesktopGroups.Live.read state h).presence <> VirtualDesktopGroups.Unsure
            let top = Win32Helper.GetWindowsInZOrder() |> Array.tryFind this.windows.contains |> Option.defaultValue IntPtr.Zero
            sprintf "[dockDrag] %s edge=%A group=%X drag=%X selected=%X highlight=%X groupTop=%X zTop=%X fg=%X dragKnown=%b dragHere=%b selectedKnown=%b selectedHere=%b"
                phase edge ((this.hwnd: IntPtr).ToInt64()) (dragged.ToInt64()) (selected.ToInt64())
                ((handle this.ts.foreground).ToInt64()) ((this.tryTopWindow |> Option.defaultValue IntPtr.Zero).ToInt64())
                (top.ToInt64()) (WinUserApi.GetForegroundWindow().ToInt64())
                (known dragged) (VirtualDesktopGroups.Live.isHere state dragged)
                (known selected) (VirtualDesktopGroups.Live.isHere state selected))
#endif

    member this.foregroundTab =
        match stripPreview with
        | Some p -> Some(Tab(p.target))
        | None when this.windows.contains(this.foreground) ->
            this.stripFrontDecision(zorderCell.value.list) |> fst |> Option.map Tab
        | None -> None

    member this.bb = _bb
    member this.ts : TabStrip = _ts.Value.Value
    
    member this.isPointInTs (pt:Pt) =
        let hwnd = Win32Helper.GetTopLevelWindowFromPoint(pt.Point)
        this.ts.ownsHwnd hwnd

    member this.isPointInGroup (pt:Pt) =
        let hwnd = Win32Helper.GetTopLevelWindowFromPoint(pt.Point)
        this.ts.ownsHwnd hwnd || this.windows.contains(hwnd)
    
    member this.topWindow = zorderCell.value.head
    member this.tryTopWindow = zorderCell.value.tryHead
    member this.tryTopWindowThreadSafe = zorderSnapshot.value.tryHead
   

    member this.windows : Set2<IntPtr> = windowsCell.value
    member this.windowsThreadSafe : Set2<IntPtr> = windowsSnapshot.value

    
    // Appearance exactly as the user configured it, in 96-dpi design units.
    // The settings UI reads this one (through Services.program.tabAppearanceInfo),
    // so a scaled value can never be written back to the settings file.
    member this.tabAppearanceRaw = Services.settings.getValue("tabAppearance").cast<TabAppearanceInfo>()

    // DPI scale of the monitor this group's tab strip is displayed on.
    //
    // The strip is anchored on the top edge of the tracked window, so the
    // monitor is chosen from that edge rather than from the whole window
    // rectangle (Dpi.scaleForStripAnchor explains why, and why the strip's own
    // height is deliberately not part of the query).
    //
    // This is a LIVE query, so it is read in exactly two places: once per
    // placement update (TabStripDecorator.placement, whose result is then
    // handed to everything downstream) and once when a group seeds its strip.
    // Anything that needs "the scale the strip is currently drawn at" must use
    // TabStrip.scale instead, or it can disagree with the strip for the frames
    // during which a window straddles a monitor boundary.
    member this.dpiScale =
        try
            match placement.value with
            | Some(rect, _) when rect.width > 0 && rect.height > 0 -> Dpi.scaleForStripAnchor(rect)
            | _ -> Dpi.scaleForHwnd(this.ts.hwnd)
        with _ -> 1.0

    // Appearance in device pixels for a given monitor scale. Everything that
    // lays out or positions the strip - decorator bounds, snap margin, sprite
    // metrics - goes through here, so one conversion covers them all and the
    // strip box can never end up scaled differently from its contents.
    member this.tabAppearanceAt(scale: float) = Dpi.scaleAppearance scale this.tabAppearanceRaw

    // (There is deliberately no `tabAppearance` shorthand for
    // `tabAppearanceAt this.dpiScale`. Such a property looks like a field but
    // issues a MonitorFromRect + GetDpiForMonitor pair on every read, and two
    // reads a few microseconds apart can straddle a boundary crossing and
    // return different scales. Callers name the scale they mean.)

    member private this.withUpdate<'a> (f: unit -> 'a) : 'a =
#if DEBUG
        use trace = Bemo.Win32.GroupCallTrace.Operation("group.update")
#endif
        let run () =
            Cell.beginUpdate()
            try f()
            finally Cell.endUpdate()
        // The strip keeps its own cell scope; hold its renders back as well,
        // so everything this update pushes into it is drawn once at the end.
        match !_ts with
        | Some(ts: TabStrip) -> ts.batch run
        | None -> run()

    member this.invokeSync f =
        invoker.invoke (fun() -> this.withUpdate f)

    member this.invokeAsync f =
        invoker.asyncInvoke <| fun() -> this.withUpdate f

    member private this.stripMembers : VirtualDesktopGroups.StripMember list =
        zorderCell.value.list |> List.map (fun hwnd ->
            let w = this.os.windowFromHwnd(hwnd)
            let presence = stripView.presence |> Map.tryFind hwnd |> Option.defaultWith (fun () ->
                VirtualDesktopGroups.stripPresence stripView.current false
                    (VirtualDesktopGroups.Live.read (VirtualDesktopGroups.Live.snapshot()) hwnd) w.cloakedValue)
            { hwnd=hwnd; exists=w.isWindow; visible=w.isVisible
              minimized=w.isMinimized; cloak=w.cloakedValue; presence=presence })

    member private this.updateIsVisible() =
        isVisibleCell.value <- VirtualDesktopGroups.stripVisible desktopShown stripGroupMinimized this.stripMembers

    // Let the event's group AND strip batches finish before touching followers.
    // Keep only one queued pass; no HWND, bounds or showCmd is captured here.
    member private this.queueChildPlacement() =
        if not maximizedScreenMove && not childPlacementPending then
            childPlacementPending <- true
            // Deliberately use the raw invoker: wrapping both phases in
            // this.invokeAsync would hold the strip batch across the slow work.
            invoker.asyncInvoke <| fun () ->
                childPlacementPending <- false
                if not maximizedScreenMove && isDestroyed.value.not && desktopShown && inMoveSize.value.not then
                    match zorderCell.value.tryHead with
                    | Some(hwnd) ->
                        let window = this.os.windowFromHwnd(hwnd)
                        let bounds = window.bounds
                        if window.isWindow && window.isMinimized.not && window.isInMoveSize.not &&
                           bounds.width > 0 && bounds.height > 0 then
                            // The native window may have changed again before its
                            // throttled event reaches us. Publish that latest state
                            // and flush the strip before applying it to followers.
                            this.withUpdate <| fun () ->
                                this.saveTopWindowPlacement()
                                isMaximizedExport.update()
                                isFullscreenExport.update()
                                updateTabVisibility()
                            this.withUpdate <| fun () ->
                                let isForeground = this.os.foreground.hwnd = hwnd
                                this.adjustChildWindows()
                                if isForeground then this.makeTopWindowForeground()
                                this.foreground <- this.os.foreground.hwnd
                                this.reassertRestoreFront()
                    | None -> ()

    member private this.adjustChildWindows = fun() -> PerfTrace.time "group.adjustChildren" <| fun () ->
        // Skip entirely while the top window cannot provide usable bounds:
        // - degenerate (0,0,0,0) bounds from a window being torn down under
        //   load (issue #13, closing LibreOffice), and
        // - a MINIMIZED top window, whose GetWindowRect is the tiny iconic
        //   rect (~160x30) — propagating either one shrinks every other
        //   window of the group to a minimal size.
        let topIsValid =
            match zorderCell.value.tryHead with
            | Some(topHwnd) ->
                let w = this.os.windowFromHwnd(topHwnd)
                let b = w.bounds
                w.isWindow && w.isMinimized.not && b.width > 0 && b.height > 0
            | None -> false
        if topIsValid && not maximizedScreenMove then
            this.refreshWindowMargin(zorderCell.value.head) |> ignore
            // This is the de-facto "restore follows the group" path: when the
            // user restores one window (e.g. from the taskbar), the siblings
            // are still minimized here and adjustWindowPlacement below
            // un-minimizes them via SetWindowPlacement. Remember that so the
            // restored window can be kept in front afterwards.
            let restoredHwnd = zorderCell.value.where(isMinimized >> not).tryHead
            let minimizedAtEntry = zorderCell.value.tail.where(isMinimized)
            let siblingsWereMinimized = minimizedAtEntry.isEmpty.not
            // Publish the restore-front target BEFORE un-minimizing the
            // siblings, so adjustWindowPlacement can insert each surfacing
            // sibling directly behind it (no flicker on top).
            if siblingsWereMinimized then
                restoredHwnd |> Option.iter this.armRestoreFront
            // Capture the final group rectangle BEFORE posting any moves.
            // The second pass must not keep a sibling's still-old position.
            let topWindow = this.os.windowFromHwnd(zorderCell.value.head)
            let liveBounds = topWindow.bounds
            let backgroundBounds =
                if topWindow.isMaximized || liveBounds.width <= 0 || liveBounds.height <= 0 then None
                elif this.hasWindowMargin(topWindow.hwnd) then Some(this.joinBaseBounds(topWindow.hwnd, this.removeWindowMarginForRead(topWindow.hwnd, liveBounds)))
                else Some(this.joinBaseBounds(topWindow.hwnd, liveBounds))
            let queuedAsync = System.Collections.Generic.HashSet<IntPtr>()
            zorderCell.value.tail.iter(fun hwnd ->
                if this.adjustWindowPlacementCore(hwnd, backgroundBounds) then queuedAsync.Add(hwnd) |> ignore)

            // After initial placement, adjust sizes again to ensure DPI is considered
            match zorderCell.value.tryHead with
            | Some(topHwnd) ->
                let topWindow = this.os.windowFromHwnd(topHwnd)
                let topBounds = topWindow.bounds
                // Use the same on-screen gate as saveTopWindowPlacement.
                let topOnScreen = this.os.isOnScreen(topBounds)
                // When the top window is maximized, its bounds already match the
                // monitor work rect — skip detected frame margin on both sides.
                let topMaximized = topWindow.isMaximized

                // If the top window has a margin, always expand to get group bounds
                let groupBounds =
                    if this.hasWindowMargin(topHwnd) && not topMaximized then
                        this.removeWindowMarginForRead(topHwnd, topBounds)
                    else topBounds
                let groupBounds = this.joinBaseBounds(topHwnd, groupBounds)

                // Move all background windows again with the correct size
                zorderCell.value.tail.iter(fun hwnd ->
                    let window = this.os.windowFromHwnd(hwnd)
                    // A sibling that was minimized when this pass began is
                    // being un-minimized and moved ASYNCHRONOUSLY by the first
                    // pass. Read now, it may already be un-minimized but still
                    // at the iconic position (-32000,-32000); keeping "its"
                    // position with the corrected size then pinned it there
                    // for good, and the periodic scan later threw it out of
                    // the group as being on no screen - a tab and its window
                    // gone together. Its move is already queued with the right
                    // size: leave it alone.
                    if this.allowJoinFollower(hwnd, groupBounds, topWindow.placement.showCmd) && BackgroundPlacementPolicy.needsSecondPass
                        (queuedAsync.Contains hwnd) (minimizedAtEntry.contains((=) hwnd)) window.isMinimized then
                        // Apply detected frame margin for this background window
                        let targetBounds =
                            if topMaximized then groupBounds
                            else this.applyWindowMarginForWrite(hwnd, groupBounds)
                        let currentBounds = window.bounds
                        // Use one top-window snapshot when its position is on screen.
                        // Otherwise retain the follower position, as before.
                        let current : WindowFrameMargin.Bounds =
                            { x=currentBounds.x; y=currentBounds.y; width=currentBounds.width; height=currentBounds.height }
                        let target : WindowFrameMargin.Bounds =
                            { x=targetBounds.x; y=targetBounds.y; width=targetBounds.width; height=targetBounds.height }
                        let corrected, shouldWrite = WindowFrameMargin.secondPass topOnScreen current target
                        let correctBounds = Rect(Pt(corrected.x, corrected.y), Sz(corrected.width, corrected.height))
                        // Skip the move if bounds already match - SetWindowPos is expensive and apps that
                        // fire EVENT_OBJECT_LOCATIONCHANGE without actually moving (e.g. LibreOffice) would
                        // otherwise trigger redundant work and follow-up events on every spurious change.
                        if shouldWrite then
#if DEBUG
                            WindowFrameMargin.trace (
                                sprintf "move reason=second-pass group=%X hwnd=%X source=%X target=%A"
                                    (int64 this.hwnd) (int64 hwnd) (int64 topHwnd) correctBounds)
#endif
                            // Async (SWP_ASYNCWINDOWPOS) so a busy just-restored
                            // app can't stall the strip thread here; z-order is
                            // untouched so this can't disturb the fronting done
                            // afterwards.
                            let targetScale = Dpi.scaleForRect(correctBounds)
                            let crossesDpi =
                                currentBounds.location <> correctBounds.location &&
                                WindowFrameMargin.secondPassUsesDpi current corrected (Dpi.scaleForHwnd(hwnd)) targetScale
                            this.writeSharedFollowerBounds(hwnd, correctBounds, fun () ->
                                if crossesDpi then
                                    this.applyWindowBoundsWithDpiHandling(hwnd, correctBounds,
                                        preserveSharedWrite=true, destinationDpi=uint32 (targetScale * Dpi.BaseDpi))
                                elif siblingsWereMinimized then
                                    snapRoomPendingWrites.Add(hwnd) |> ignore
                                    window.moveAsync(correctBounds)
                                else PerfTrace.time "group.follower.secondBounds" <| fun () -> window.move(correctBounds))
                        snapRoomBounds.[hwnd] <- if siblingsWereMinimized then correctBounds else window.bounds
                        // Track the margin-shrunk size for this window
                        if this.hasWindowMargin(hwnd) && not topMaximized then
                            marginShrunkSizes.set(marginShrunkSizes.value.Add(hwnd, (correctBounds.width, correctBounds.height)))
                )
            | None -> ()

            // If this pass just restored minimized siblings, keep the window
            // the user restored in front of them.
            if siblingsWereMinimized then
                restoredHwnd |> Option.iter this.bringRestoredToFront

    // All activation paths share the newcomer rule; only explicit tab choices
    // override a hold for a member that was already present when it started.
    member private this.cancelRestoreFront(hwnd, userInitiated) =
#if DEBUG
        if TabRevertTrace.level = 2 then TabRevertTrace.record "restore-hold-cancel-entry" hwnd (fun () -> sprintf "held=%X userInitiated=%d" (restoreFrontHwnd.ToInt64()) (if userInitiated then 1 else 0))
#endif
        let cancel = RestoreFrontPolicy.shouldCancel (restoreFrontHwnd <> IntPtr.Zero)
                         userInitiated (this.windows.contains(hwnd)) (restoreFrontMembers.Contains(hwnd)) (hwnd = restoreFrontHwnd)
        if cancel then
            restoreFrontHwnd <- IntPtr.Zero
#if DEBUG
        if TabRevertTrace.level = 2 then TabRevertTrace.record "restore-hold-cancel-result" hwnd (fun () -> sprintf "cancelled=%d" (if cancel then 1 else 0))
#endif
        cancel

#if DEBUG
    member this.cancelTabActivationRetry(reason: string) =
#else
    member this.cancelTabActivationRetry() =
#endif
        TabActivationRequests.advance()
#if DEBUG
        this.clearTabActivationRetry(reason)
#else
        this.clearTabActivationRetry()
#endif
        // Some callers only cancel; let the next normal refresh collect skipped work.
        if tabActivationRetrySkippedSaveZorder then lastStripSignature <- null

#if DEBUG
    member private this.clearTabActivationRetry(reason: string) =
#else
    member private this.clearTabActivationRetry() =
#endif
#if DEBUG
        if TabRevertTrace.level > 0 then
            let old = lock retryGate (fun () ->
                let old = tabActivationRetry
                tabActivationRetry <- None
                old)
            old |> Option.iter (fun (target, _, _, _, _, _) ->
                TabRevertTrace.recordGroup this "retry-cancel" target (fun () -> "reason=" + reason))
        else
            lock retryGate (fun () -> tabActivationRetry <- None)
#else
        lock retryGate (fun () -> tabActivationRetry <- None)
#endif

    // Called before asynchronous delivery, so a brief target activation is retained.
    member private this.observeTabActivationForeground(hwnd: IntPtr) =
#if DEBUG
        TabRevertTrace.observeComparison this hwnd
#endif
        lock retryGate (fun () ->
            match tabActivationRetry with
            | Some(target, previous, deadline, request, force, seen) when hwnd = target ->
                tabActivationRetry <- Some(target, previous, deadline, request, force, true)
            | _ -> ())

    member this.isTabResponsive(hwnd) =
        TabActivationComparison.isResponsive WinUserApi.IsHungAppWindow hwnd

    member this.allowResponsiveTabActivation(hwnd) =
        TabActivationComparison.allowResponsiveActivation WinUserApi.IsHungAppWindow (fun () ->
#if DEBUG
            this.cancelTabActivationRetry("hung")
            VirtualDesktopTrace.handover (fun () -> "[tab-revert] activation skipped=hung")
#else
            this.cancelTabActivationRetry()
#endif
        ) hwnd

    member private this.checkTabActivationRetry() =
        let pending = lock retryGate (fun () -> tabActivationRetry)
        match pending with
        | Some(target, previous, deadline, request, force, seen) ->
            let current = WinUserApi.GetForegroundWindow()
            let otherMember = current <> target && this.windows.contains(current)
            let reason =
                if seen || current = target then "target-foreground"
                elif request <> TabActivationRequests.current() then "new-request"
                elif stripClock.ElapsedMilliseconds >= deadline + (if otherMember then 600L else 0L) then "expired"
                elif not (this.isTabResponsive(target)) then "hung"
                elif isDestroyed.value || not desktopShown then "inactive"
                elif not (this.windows.contains(target) && this.windows.contains(previous)) then "membership"
                elif current <> IntPtr.Zero && not (this.windows.contains(current)) then "other-foreground"
                else ""
            if reason <> "" then
#if DEBUG
                this.clearTabActivationRetry(reason)
                if reason = "hung" then
                    VirtualDesktopTrace.handover (fun () -> "[tab-revert] retry skipped=hung")
#else
                this.clearTabActivationRetry()
#endif
                // A newer activation owns selection until its normal save completes.
                if reason <> "new-request" && not isDestroyed.value &&
                   not tabActivationRetryRunning && tabActivationRetrySkippedSaveZorder then
#if DEBUG
                    this.saveZorder("retry-cancel")
#else
                    this.saveZorder()
#endif
            elif tabActivationRetryReady && otherMember then
                // Consume before native calls, which can pump messages. No retry is queued.
                let foreground = WinUserApi.GetForegroundWindow()
                let fire = lock retryGate (fun () ->
                    match tabActivationRetry with
                    | Some(_, _, _, _, _, false) when request = TabActivationRequests.current() &&
                                                                      stripClock.ElapsedMilliseconds < deadline + 600L &&
                                                                      foreground <> target && this.windows.contains(foreground) ->
                        tabActivationRetry <- None
                        true
                    | _ -> false)
                if fire then
                    tabActivationRetryRunning <- true
                    try
#if DEBUG
                        TabRevertTrace.retryComparison this target
                        TabRevertTrace.recordGroup this "retry-fire" target (fun () -> sprintf "previous=%X" (previous.ToInt64()))
#endif
                        let window = this.os.windowFromHwnd(target)
                        window.setForegroundOrRestore(force)
                        if request = TabActivationRequests.current() then window.bringToTop()
#if DEBUG
                        TabRevertTrace.observeComparison this (WinUserApi.GetForegroundWindow())
                        TabRevertTrace.recordGroup this "retry-result" target (fun () -> "")
#endif
                    finally
                        tabActivationRetryRunning <- false
                        if not isDestroyed.value && tabActivationRetrySkippedSaveZorder then
#if DEBUG
                            this.saveZorder("retry-complete")
#else
                            this.saveZorder()
#endif
        | None -> ()

    // File drag-over uses the same decision before its native activation.
    member this.prepareUserTabActivation(hwnd) =
#if DEBUG
        this.cancelTabActivationRetry("user-activation")
#else
        this.cancelTabActivationRetry()
#endif
        this.cancelRestoreFront(hwnd, true) |> ignore

    member private this.armRestoreFront(hwnd) =
#if DEBUG
        if TabRevertTrace.level = 2 then TabRevertTrace.record "restore-hold-arm" hwnd (fun () -> "")
#endif
        let now = DateTime.Now
        // Repeated placement passes must not adopt newcomers into an active hold.
        if restoreFrontHwnd <> hwnd || now >= restoreFrontUntil then
            restoreFrontMembers <- Set.ofList zorderCell.value.list
        restoreFrontHwnd <- hwnd
        restoreFrontUntil <- now.AddMilliseconds(1500.0)

    // Put the user-restored window in front of the group and keep it there:
    // siblings restored in the background may raise or activate themselves a
    // moment later (Office, Visual Studio), so one settle pass re-fronts it
    // unless focus has already moved outside the group.
    member private this.bringRestoredToFront(hwnd) =
        let frontOrder = List2([hwnd]).appendList(zorderCell.value.where((<>) hwnd))
#if DEBUG
        this.setZorder(frontOrder, "restore-front")
#else
        this.setZorder(frontOrder)
#endif
        this.os.setZorder(frontOrder)
        // Arm the reassert window: siblings un-minimize asynchronously over
        // the next ~1s and each surfaces over this window. reassertRestoreFront
        // (called from the MINIMIZEEND cascade + a backstop timer) pushes it
        // back to the front each time until the deadline.
        this.armRestoreFront(hwnd)
        ThreadHelper.cancelablePostBack 900 (fun() -> this.invokeAsync this.reassertRestoreFront) |> ignore

    // Keep the user-restored window on top while its siblings are still
    // surfacing (see restoreFrontHwnd). Reorders z-order only; re-activates
    // only if a sibling stole activation (Office/VS self-activate). Does nothing
    // while focus is outside the group. Stops when a member that joined during
    // the hold takes the foreground, the user chooses a tab, or the deadline passes.
    member private this.reassertRestoreFront() =
#if DEBUG
        if TabRevertTrace.level = 2 then TabRevertTrace.record "restore-hold-reassert" restoreFrontHwnd (fun () -> "")
#endif
        let hwnd = restoreFrontHwnd
        if hwnd <> IntPtr.Zero && DateTime.Now < restoreFrontUntil then
            try
                let fg = this.os.foreground.hwnd
                // A window that joined during the hold (e.g. a document the app
                // just opened) is not a surfacing sibling: let it keep the front.
                let cancelled = this.cancelRestoreFront(fg, false)
                if not cancelled && this.windows.contains(fg) &&
                   this.windows.contains(hwnd) &&
                   this.os.windowFromHwnd(hwnd).isMinimized.not then
                    let z = this.os.windowZorders
                    let idxOf h = z.tryFind(h).def(Int32.MaxValue)
                    let coveredBySibling =
                        zorderCell.value.any(fun h -> h <> hwnd && idxOf h < idxOf hwnd)
                    if coveredBySibling then
                        this.os.setZorder(List2([hwnd]).appendList(zorderCell.value.where((<>) hwnd)))
                        if fg <> hwnd then
                            this.os.windowFromHwnd(hwnd).setForeground(false)
            with _ -> ()

    member private this.makeTopWindowForeground() =
        match zorderCell.value.where(isMinimized >> not).tryHead with
        | Some(top) -> 
#if DEBUG
            if TabRevertTrace.level = 2 then TabRevertTrace.record "makeTopWindowForeground" top (fun () -> "")
#endif
            let window = this.os.windowFromHwnd(top)
            window.setForeground(false)
        | None -> ()

    // While the top window is in a move/size loop the other windows of the
    // group are parked outside every monitor, and adjustChildWindows brings
    // them back with it. That path does nothing when the top window has no
    // usable rectangle just then (minimized, or being torn down), and windows
    // parked in that moment were left outside the desktop with no way back -
    // which is how a whole group of windows disappeared. Where each of them
    // came from is remembered here so they can be put back regardless.
    member private this.hideChildWindows() =
        zorderCell.value.tail.where(isMinimized >> not).iter(fun hwnd ->
            sharedPlacementWrites.Remove(hwnd) |> ignore
            followerPlacements.Synchronous(hwnd, ignore)
            let window = this.os.windowFromHwnd(hwnd)
            (try
                let bounds = window.bounds
                if bounds.width > 0 && bounds.height > 0 then
                    parkedBounds <- parkedBounds.Add(hwnd, bounds)
             with _ -> ())
            // Parking restores maximized followers before moving them away.
            this.withoutTransitions(hwnd, fun() ->
                // hideOffScreen uses SW_RESTORE for maximized windows, which
                // would activate a follower before it is parked.
                if window.isMaximized then
                    Win32Helper.RestoreWindowNoActivate(hwnd) |> ignore
                // If the style change is refused, retain the native restore/park path.
                window.hideOffScreen(None)))

    /// Puts back anything hideChildWindows parked that is still outside every
    /// monitor. Called after the move/size loop, whatever adjustChildWindows
    /// decided to do.
    member private this.restoreParkedWindows() =
        for hwnd in parkedBounds |> Map.toList |> List.map fst do
            this.restoreParkedWindow hwnd

    /// Puts one window back from where hideChildWindows parked it, if it is
    /// still outside every monitor, and forgets the park.
    member private this.restoreParkedWindow(hwnd: IntPtr) =
        match parkedBounds.TryFind hwnd with
        | None -> ()
        | Some(home) ->
            parkedBounds <- parkedBounds.Remove hwnd
            try
                let window = this.os.windowFromHwnd(hwnd)
                if window.isWindow && not window.isMinimized then
                    let bounds = window.bounds
                    let onScreen =
                        Mon.all.any(fun mon ->
                            let r = mon.displayRect
                            bounds.x < r.x + r.width && bounds.x + bounds.width > r.x &&
                            bounds.y < r.y + r.height && bounds.y + bounds.height > r.y)
                    if not onScreen then
                        sharedPlacementWrites.Remove(hwnd) |> ignore
                        window.move(home)
            with _ -> ()

    // The position of any window in the top-level order, from ONE enumeration.
    // Window.zorder enumerates every top-level window for each window asked.
    member private this.zorderIndex() : IntPtr -> int =
        let index = Collections.Generic.Dictionary<IntPtr, int>()
        Win32Helper.GetWindowsInZOrder() |> Array.iteri (fun i hwnd ->
            if not (index.ContainsKey hwnd) then index.[hwnd] <- i)
        fun hwnd ->
            match index.TryGetValue hwnd with
            | true, i -> i
            | _ -> 9999

    member private this.inZorder(windows:List2<IntPtr>) =
        let position = this.zorderIndex()
        let nativeOrder = windows.sortBy(position)
        let topmost = windows.list |> List.filter (fun h -> this.os.windowFromHwnd(h).isTopMost) |> Set.ofList
        // Preserve the legacy path and retry rules for ordinary groups.
        if Set.isEmpty topmost then nativeOrder
        else
            let order = MemberZorder.selection (fun h -> Set.contains h topmost) zorderCell.value.list
                            (Some(WinUserApi.GetForegroundWindow())) nativeOrder.list
            List2(order)

    // Everything a periodic refresh could act on: where the members and the
    // strip are in the top-level order and what sits directly above each of
    // them, each member's own state, and the desktop reading. While this is
    // unchanged a periodic refresh is skipped, except for the safety refresh
    // (VirtualDesktopGroups.stripSafetyRefreshMs).
    member private this.stripStateSignature(maintenance: bool) : obj =
        let order =
            (if maintenance then MaintenanceZorder.snapshot() else Win32Helper.GetWindowsInZOrder())
            |> TabGlassBackdrops.without
        let members = this.windows.items.list
        let strips = this.ts.hwnd :: this.ts.edgeHwnds
        let placed = VirtualDesktopGroups.stripOrderSignature strips members order
        let states = members |> List.map (fun hwnd ->
            let w = this.os.windowFromHwnd(hwnd)
            hwnd, w.isWindow, w.isVisible, w.isMinimized, w.cloakedValue, w.isTopMost)
        let live = VirtualDesktopGroups.Live.snapshot()
        let desktop = VirtualDesktopGroups.Live.stripContentSignature
                          (VirtualDesktopGroups.Live.isFresh live) members live
        let view = stripView.current, members |> List.map (fun h -> Map.tryFind h stripView.presence)
        box (placed, states, desktop, view, desktopShown, stripGroupMinimized, this.ts.visible)

    member private this.stripFrontDecision(order: IntPtr list) =
        // Other groups predict strip pixels only; their native front and
        // fullscreen/placement decisions continue to follow the current desktop.
        let preview = if predictingOtherGroup then None else stripPreview
        let state = VirtualDesktopGroups.Live.snapshot()
        let stable = VirtualDesktopGroups.Live.isFresh state && state.current = stripView.current
        let presence h =
            if state.stripShared.Contains h then VirtualDesktopGroups.Here
            elif stable then (VirtualDesktopGroups.Live.read state h).presence
            else stripView.presence |> Map.tryFind h |> Option.defaultValue (VirtualDesktopGroups.Live.read state h).presence
        let dimmed =
            match preview with
            | Some p -> p.dimmed |> VirtualDesktopGroups.excludeSharedDimmed state.stripShared
            | None -> VirtualDesktopGroups.dimmed state.stripShared desktopShown presence order
        let eligible = order |> List.filter (fun h ->
            match preview with
            | Some p when h = p.target -> this.os.windowFromHwnd(h).isWindow
            | _ ->
                let w = this.os.windowFromHwnd(h)
                VirtualDesktopGroups.stripMemberVisible {
                    hwnd=h; exists=w.isWindow; visible=w.isVisible; minimized=w.isMinimized
                    cloak=w.cloakedValue; presence=presence h }) |> Set.ofList
        VirtualDesktopGroups.stripFrontOrder eligible (Set.ofList dimmed)
            (preview |> Option.map (fun p -> p.target)) order

#if DEBUG
    member private this.setZorder(newZorder:List2<_>, reason: string) =
#else
    member private this.setZorder(newZorder:List2<_>) =
#endif
        let _, order = this.stripFrontDecision(newZorder.list)
        let newZorder = List2(order)
        if zorderCell.value.list <> newZorder.list then
#if DEBUG
            if zorderCell.value.tryHead <> newZorder.tryHead then
                if TabRevertTrace.level > 0 then
                    TabRevertTrace.recordGroup this "setZorder" (newZorder.tryHead |> Option.defaultValue IntPtr.Zero)
                        (fun () -> sprintf "reason=%s previous=%X" reason ((zorderCell.value.tryHead |> Option.defaultValue IntPtr.Zero).ToInt64()))
                DragTrace.log (fun () ->
                    sprintf "[dockDrag] selection reason=group-setZorder group=%X before=%X after=%X"
                        ((this.hwnd: IntPtr).ToInt64())
                        ((zorderCell.value.tryHead |> Option.defaultValue IntPtr.Zero).ToInt64())
                        ((newZorder.tryHead |> Option.defaultValue IntPtr.Zero).ToInt64()))
#endif
            prevTop.set(zorderCell.value.tryHead)
            let frontChanged = zorderCell.value.tryHead <> newZorder.tryHead
            zorderCell.set(newZorder)
            if not addTabRetentions.IsEmpty then this.advanceAddTabSelection()
            if taskbarOrderMode = "active" && frontChanged && not stripGroupMinimized then
                newZorder.tryHead |> Option.iter (fun front -> this.requestTaskbarOrder(front, false, "front"))

    member private this.cancelTaskbarOrderWork() =
        // The worker reads only IsCancellationRequested, never WaitHandle or registrations.
        // This group owns disposal; a captured token remains safe after disposal.
#if DEBUG
        if taskbarOrderWork.IsSome then TaskbarOrderTrace.write this.hwnd "cancel-work" (sprintf "mode=%s reason=invalidate" taskbarOrderMode)
#endif
        taskbarOrderWork |> Option.iter (fun work -> work.Cancel(); work.Dispose())
        taskbarOrderWork <- None

    member private this.cancelTaskbarOrder(reason: string) =
#if DEBUG
        TaskbarOrderTrace.write this.hwnd "cancel" (sprintf "mode=%s reason=%s timer=%b work=%b" taskbarOrderMode reason taskbarOrderTimer.IsSome taskbarOrderWork.IsSome)
#endif
        taskbarOrderTimer |> Option.iter (fun timer -> timer.Dispose())
        taskbarOrderTimer <- None
        this.cancelTaskbarOrderWork()
        taskbarOrderObserved <- None
        taskbarOrderCompleted <- None
        // Hiding or switching desktops cancels work, not the budget for this order.
        if reason <> "desktop-transition" && reason <> "desktop-hidden" then
            taskbarPositionObserved <- None
            taskbarPositionCompleted <- None
            taskbarPositionRetries <- 0
            taskbarPositionProgress <- TaskbarAppId.PositionProgress()

    member private this.taskbarTabOrder() =
        match !_ts with
        | None -> []
        | Some ts ->
            ts.visualOrder.list
            |> List.map (fun (Tab hwnd as tab) -> hwnd, TabEdges.rank (ts.edgeOf tab))
            |> TaskbarOrderPolicy.tabOrder

    member private this.requestTaskbarOrder(front, force, source: string) =
        if taskbarOrderEnabled && not isDestroyed.value then
            let ordered = if taskbarOrderMode = "position" then this.taskbarTabOrder() else []
            let front = if taskbarOrderMode = "position" then ordered |> List.tryHead |> Option.defaultValue front else front
            let members = Set.ofList this.windows.items.list
            // Preserve the pre-minimize selection even while another desktop is shown.
            if members.Contains front then taskbarOrderFront <- Some front
            if not desktopShown || members.Count < 2 || not (members.Contains front) then
                this.cancelTaskbarOrder(if not desktopShown then "desktop-hidden" elif members.Count < 2 then "too-few-members" else "front-missing")
            else
                let observed = Some(front, members)
                let changed =
                    if taskbarOrderMode = "position" then
                        let busy = taskbarOrderTimer.IsSome || taskbarOrderWork.IsSome
                        TaskbarOrderPolicy.positionRequest force ordered taskbarPositionObserved taskbarPositionCompleted busy taskbarPositionRetries ||
                        TaskbarOrderPolicy.positionNotificationRequest source ordered taskbarPositionObserved taskbarPositionCompleted busy taskbarPositionRetries
                    else force || taskbarOrderObserved <> observed
#if DEBUG
                TaskbarOrderTrace.write this.hwnd "request" (sprintf "mode=%s count=%d changed=%b force=%b decision=%s reason=%s completed=%b order=%s accepted=%b source=%s"
                    taskbarOrderMode members.Count (if taskbarOrderMode = "position" then taskbarPositionObserved <> Some ordered else taskbarOrderObserved <> observed) force (if changed then "Wait" else "Ignore")
                    (if changed then "changed-or-unfinished" else "pending-completed-or-exhausted") (taskbarPositionCompleted = Some ordered) (TaskbarOrderTrace.handles ordered) changed source)
#endif
                if changed then
                    taskbarOrderSource <- source
#if DEBUG
                    if taskbarOrderMode = "position" && source = "desktop" then
                        TaskbarOrderTrace.write this.hwnd "retry-desktop-return" (sprintf "attempts=%d single=%b reason=budget-preserved" taskbarPositionRetries (taskbarPositionRetries >= TaskbarOrderPolicy.positionRetryLimit))
#endif
                    if taskbarPositionObserved <> Some ordered then taskbarPositionProgress <- TaskbarAppId.PositionProgress()
                    taskbarPositionRetries <- TaskbarOrderPolicy.positionRetryCount ordered taskbarPositionObserved taskbarPositionRetries
                    taskbarPositionObserved <- Some ordered
                    this.cancelTaskbarOrderWork()
                    taskbarOrderObserved <- observed
                    taskbarOrderChangedAt <- stripClock.ElapsedMilliseconds
                    taskbarOrderSettleMs <- Services.settings.getValue "taskbarOrderDelayMilliseconds" |> unbox<int> |> max 100 |> min 10000
                    if taskbarOrderTimer.IsNone then this.scheduleTaskbarOrder(max 1 taskbarOrderSettleMs)

    member private this.retryTaskbarPosition() =
        if taskbarOrderMode = "position" && not isDestroyed.value && desktopShown then
            match TaskbarOrderPolicy.positionRetry false false taskbarPositionRetries with
            | Some delay ->
                taskbarPositionRetries <- taskbarPositionRetries + 1
#if DEBUG
                TaskbarOrderTrace.write this.hwnd "retry-scheduled" (sprintf "source=retry origin=%s attempt=%d delayMs=%d" taskbarOrderSource taskbarPositionRetries delay)
#endif
                this.scheduleTaskbarOrder(delay)
            | None ->
#if DEBUG
                TaskbarOrderTrace.write this.hwnd "retry-exhausted" (sprintf "attempts=%d reason=bounded-button-churn" taskbarPositionRetries)
#endif
                ()

    member private this.scheduleTaskbarOrder(delay) =
#if DEBUG
        TaskbarOrderTrace.write this.hwnd "schedule" (sprintf "mode=%s delayMs=%d" taskbarOrderMode delay)
#endif
        taskbarOrderTimer <- Some(ThreadHelper.cancelablePostBack delay (fun () ->
            this.withUpdate (fun () ->
                taskbarOrderTimer <- None
                if taskbarOrderEnabled && not isDestroyed.value && desktopShown then
                    match taskbarOrderObserved with
                    | Some(front, _) when taskbarOrderMode = "position" && taskbarPositionObserved <> Some(this.taskbarTabOrder()) ->
                        // A queued layout notification must still get its full settling time.
                        this.requestTaskbarOrder(front, false, "reorder")
                    | Some(front, members) when members = Set.ofList this.windows.items.list ->
                        let decision =
                            if taskbarOrderMode = "position" then
                                TaskbarOrderPolicy.decidePosition taskbarOrderSettleMs taskbarOrderChangedAt stripClock.ElapsedMilliseconds
                                    (this.taskbarTabOrder()) taskbarPositionCompleted
                            else TaskbarOrderPolicy.decide taskbarOrderSettleMs taskbarOrderChangedAt stripClock.ElapsedMilliseconds front members taskbarOrderCompleted
#if DEBUG
                        TaskbarOrderTrace.write this.hwnd "decision" (sprintf "mode=%s count=%d decision=%A reason=%s" taskbarOrderMode members.Count decision
                            (match decision with TaskbarOrderPolicy.Wait _ -> "settling" | TaskbarOrderPolicy.Ignore -> "too-few-or-completed" | TaskbarOrderPolicy.Execute -> "settled-uncompleted"))
#endif
                        match decision with
                        | TaskbarOrderPolicy.Wait remaining -> this.scheduleTaskbarOrder(remaining)
                        | TaskbarOrderPolicy.Ignore -> ()
                        | TaskbarOrderPolicy.Execute ->
#if DEBUG
                            if taskbarOrderMode = "position" && taskbarPositionRetries > 0 then
                                TaskbarOrderTrace.write this.hwnd "retry-execute" (sprintf "source=retry origin=%s attempt=%d" taskbarOrderSource taskbarPositionRetries)
#endif
                            if members |> Seq.forall this.isSameWindow then
                                let work = new System.Threading.CancellationTokenSource()
                                let token = work.Token
                                // A canceled partial rebuild must not reuse an older success.
                                taskbarOrderCompleted <- None
                                taskbarPositionCompleted <- None
                                taskbarOrderWork <- Some work
                                let ordered =
                                    if taskbarOrderMode = "position" then this.taskbarTabOrder()
                                    else front :: (zorderCell.value.list |> List.filter ((<>) front))
                                let submit = if taskbarOrderMode = "position" then TaskbarAppId.orderPosition taskbarPositionProgress else TaskbarAppId.orderActive
#if DEBUG
                                TaskbarOrderTrace.write this.hwnd "submit" (sprintf "mode=%s count=%d order=%s source=%s origin=%s" taskbarOrderMode ordered.Length (TaskbarOrderTrace.handles ordered) (if taskbarPositionRetries > 0 then "retry" else taskbarOrderSource) taskbarOrderSource)
#endif
                                submit this.hwnd token ordered (fun succeeded ->
                                    this.invokeAsync (fun () ->
                                        if not token.IsCancellationRequested && taskbarOrderEnabled && not isDestroyed.value then
                                            work.Dispose()
                                            taskbarOrderWork <- None
                                            if succeeded then
                                                taskbarOrderCompleted <- Some(front, members)
                                                taskbarPositionCompleted <- Some ordered
#if DEBUG
                                                TaskbarOrderTrace.write this.hwnd "completed" (sprintf "mode=%s reason=registration-success order=%s" taskbarOrderMode (TaskbarOrderTrace.handles ordered))
                                                if taskbarOrderMode = "position" then TaskbarOrderTrace.write this.hwnd "retry-stopped" "reason=success"
#endif
                                            else this.retryTaskbarPosition()))
                            else
#if DEBUG
                                TaskbarOrderTrace.write this.hwnd "skipped" "reason=window-identity decision=Ignore"
#endif
                                this.retryTaskbarPosition()
                    | _ -> this.cancelTaskbarOrder("observation-or-membership-invalid")
                else this.cancelTaskbarOrder(if taskbarOrderEnabled && not isDestroyed.value && not desktopShown then "desktop-hidden" else "disabled-destroyed-or-hidden"))))

#if DEBUG
    member private this.saveZorder(reason: string) =
#else
    member private this.saveZorder() =
#endif
        let pending = lock retryGate (fun () -> tabActivationRetry)
        let pendingOtherMember =
            match pending with
            | Some(target, previous, deadline, request, _, false)
                when request = TabActivationRequests.current() &&
                     stripClock.ElapsedMilliseconds < deadline + 600L &&
                     not isDestroyed.value && desktopShown ->
                let current = WinUserApi.GetForegroundWindow()
                current <> target && this.windows.contains(current) &&
                this.windows.contains(target) && this.windows.contains(previous)
            | _ -> false
        if tabActivationRetryRunning || pendingOtherMember then
            tabActivationRetrySkippedSaveZorder <- true
        else
#if DEBUG
            this.setZorder(this.inZorder(this.windows.items), reason)
#else
            this.setZorder(this.inZorder(this.windows.items))
#endif
            tabActivationRetrySkippedSaveZorder <- false

    member private this.setWindows(newWindows: Set2<IntPtr>) =
        if this.windows.items.list <> newWindows.items.list then
#if DEBUG
            this.clearTabActivationRetry("membership")
#else
            this.clearTabActivationRetry()
#endif
        if newWindows.items.any(fun h -> not (this.windows.contains h) && not (isMinimized h)) then
            stripGroupMinimized <- false
        // Publish membership without cross-thread service calls in the input
        // hook. A group that is not locked registers nothing: the hook is
        // installed only while some window is registered. Nor does a group of
        // another virtual desktop: a window shown on all desktops is in it as
        // well as in the group of the desktop being looked at, and only that
        // group's lock is the one the person can see.
        let register = captionDragEnabled && desktopShown
        this.windows.items.iter (fun hwnd ->
            if not (newWindows.contains hwnd) || not register then
                CaptionDragTargets.remove captionDragOwner hwnd)
        if register then newWindows.items.iter (CaptionDragTargets.add captionDragOwner)
        let membershipChanged = taskbarOrderEnabled && this.windows.items.list <> newWindows.items.list
        windowsCell.set(newWindows)
#if DEBUG
        this.saveZorder("setWindows")
#else
        this.saveZorder()
#endif
        if taskbarOrderEnabled && membershipChanged then
            taskbarOrderCompleted <- None
            let front =
                taskbarOrderObserved |> Option.map fst |> Option.filter newWindows.contains
                |> Option.orElse zorderCell.value.tryHead
            match front with
            | Some hwnd -> this.requestTaskbarOrder(hwnd, true, "membership")
            | None -> this.cancelTaskbarOrder("no-front")
        this.updateIsVisible()

    member private this.isEmpty : bool = this.windows.items.isEmpty

    member private this.bringToTop hwnd =
#if DEBUG
        this.setZorder(zorderCell.value.moveToEnd((=)hwnd), "bring-to-top")
#else
        this.setZorder(zorderCell.value.moveToEnd((=)hwnd))
#endif

    // All drag-owned Z-order changes include bands and bodies in one batch.
    // Native completion is synchronous, as in OS.setZorder; no async tail can
    // surface a body after its bands were positioned.
    member private this.applyDragStack(reason: string, bodies: IntPtr list, after: IntPtr) =
#if DEBUG
        if TabRevertTrace.level = 2 then TabRevertTrace.record "applyDragStack" (bodies |> List.tryHead |> Option.defaultValue IntPtr.Zero) (fun () -> sprintf "reason=%s" reason)
#endif
        let bodies = bodies |> List.distinct |> List.filter (fun h ->
            this.windows.contains h && this.os.windowFromHwnd(h).isWindow)
        if not (List.isEmpty bodies) then
            let strips = this.ts.hwnd :: this.ts.edgeHwnds
            let order = TabEdges.dragStackOrder after strips bodies
#if DEBUG
            let trace phase =
                DragTrace.log (fun () ->
                    let front = List.head bodies
                    sprintf "[dockDrag] batch phase=%s reason=%s group=%X front=%X after=%X aboveFront=%A"
                        phase reason ((this.hwnd: IntPtr).ToInt64()) (front.ToInt64()) (after.ToInt64())
                        (strips |> List.map (fun h -> h, TopEdgeGuardPlacement.isAbove h front)))
            trace "before"
#endif
            this.os.setZorder(List2(order))
#if DEBUG
            trace "after"
#endif

    // Raise content and its strips without changing keyboard focus or capture.
    member this.raiseDragWindow(hwnd, ?after: IntPtr, ?selected: IntPtr list, ?reason: string) =
        if this.windows.contains hwnd then
            let window = this.os.windowFromHwnd(hwnd)
            if window.isWindow && not window.isMinimized then
                // Hover does not rewrite logical selection. Only explicit
                // source remainder/cancel restoration changes its front.
                if reason.IsSome then this.bringToTop(hwnd)
#if DEBUG
                DragTrace.log (fun () ->
                    sprintf "[dockDrag] raise-request group=%X drag=%X after=%X async=false"
                        ((this.hwnd: IntPtr).ToInt64()) (hwnd.ToInt64())
                        ((defaultArg after WindowHandleTypes.HWND_TOP).ToInt64()))
#endif
                let bodies = TabEdges.dragHoverWindows hwnd (defaultArg selected []) this.windows.contains
                this.applyDragStack(defaultArg reason "drag-hover", bodies, defaultArg after WindowHandleTypes.HWND_TOP)

    member this.captureDragGroupFront(excluded: IntPtr list) =
        this.tryTopWindow |> Option.map (fun front ->
            let order = TabGlassBackdrops.without (Win32Helper.GetWindowsInZOrder()) |> Array.toList
            let predecessors =
                order |> List.takeWhile ((<>) front) |> List.rev
                |> List.filter (fun h ->
                    not (List.contains h excluded) && not (this.ts.ownsHwnd h) &&
                    not (TopEdgeGuardPlacement.isGuard h && TopEdgeGuardPlacement.ownerOf h = front))
            front, predecessors)

    member this.previewDragGroupFront(pivot: IntPtr, previous: IntPtr) =
        let order = TabEdges.dragGroupFrontOrder pivot previous
                    |> List.filter (fun h -> this.windows.contains h && this.os.windowFromHwnd(h).isWindow)
        if not (List.isEmpty order) then
            // A single ordered batch avoids the cross-thread completion race
            // of independent async raises. Do not activate or recapture input.
            this.applyDragStack("group-preview", order, WindowHandleTypes.HWND_TOP)
            this.bringToTop(pivot)
#if DEBUG
            DragTrace.log (fun () ->
                sprintf "[dockDrag] group-front group=%X drag=%X previous=%X"
                    ((this.hwnd: IntPtr).ToInt64()) (pivot.ToInt64()) (previous.ToInt64()))
#endif

    member this.keepDragGroupFront(front: IntPtr) =
        if this.windows.contains front && this.os.windowFromHwnd(front).isWindow then
            // Keep the body in its current raised slot; only repair its bands.
            this.bringToTop(front)
            this.repairStripZorder("group-keep")

    member this.restoreDragGroupFront(front: IntPtr, predecessors: IntPtr list) =
        if this.windows.contains front && this.os.windowFromHwnd(front).isWindow then
            let anchor = TabEdges.dragGroupRestoreAnchor
                            (fun h -> this.os.windowFromHwnd(h).isWindow && this.os.windowFromHwnd(h).isVisible)
                            predecessors WindowHandleTypes.HWND_TOP
            this.applyDragStack("group-preview-restore", [front], anchor)
            this.bringToTop(front)
#if DEBUG
            DragTrace.log (fun () ->
                sprintf "[dockDrag] group-restore group=%X front=%X after=%X"
                    ((this.hwnd: IntPtr).ToInt64()) (front.ToInt64()) (anchor.ToInt64()))
#endif

    member this.isRenamed hwnd = Services.program.getWindowNameOverride(hwnd).IsSome
    
    member private this.hwndText hwnd = 
        let window = this.os.windowFromHwnd(hwnd)
        let text = Services.program.getWindowNameOverride(hwnd).def(window.text)
        // DebugMode
        // if System.Diagnostics.Debugger.IsAttached then sprintf "%X - %s" hwnd text else text
        text

    member private this.getTabInfo(hwnd) =
        let window = this.os.windowFromHwnd(hwnd)
        {
            text = this.hwndText hwnd
            isRenamed = this.isRenamed hwnd
            iconSmall = window.iconSmall
            iconBig = window.iconBig
            previewSize = fun() ->
                let size = if window.isMinimized then this.placementBounds.size else window.bounds.size
                if size.isEmptyArea then Sz(1, 1) else size
            preview = fun() ->
                try
                    if window.isMinimized then
                        let size = this.placementBounds.size
                        let icon = window.iconBig
                        let iconSize = icon.Size.Sz
                        let img = Img(size)
                        let g = img.graphics
                        g.FillRectangle(SolidBrush(Color.LightGray), Rect(Pt(), size).Rectangle)
                        g.DrawIcon(icon, ((size.width - iconSize.width).float / 2.0).Int32, ((size.height - iconSize.height).float / 2.0).Int32)
                        img
                    else
                        DragTrace.activation (fun () -> "preview.beforePrintWindow") hwnd
                        try Img(Win32Helper.PrintWindow(hwnd))
                        finally DragTrace.activation (fun () -> "preview.afterPrintWindow") hwnd
                with ex -> Img(Sz(1, 1))
        }
    
    member private this.setTabInfo(hwnd) =
        let info = this.getTabInfo(hwnd)
        TitleTrace.log (fun () -> sprintf "setTabInfo hwnd=%X text=[%s]" (hwnd.ToInt64()) info.text)
        this.ts.setTabInfo(Tab(hwnd), info)

    // Once a second from the group's timer. A tab follows its window's title
    // on EVENT_OBJECT_NAMECHANGE, but not every application raises it:
    // PowerPoint renames its window on "Save As" without one, and the tab kept
    // the old file name. Reading a title is cheap - GetWindowText answers from
    // the cached text for another process's window, without asking it.
    member this.refreshTitles() =
        for hwnd in this.windows.items.list do
            let shown = try this.ts.tabInfo(Tab(hwnd)).text with _ -> null
            let actual = try this.hwndText hwnd with _ -> null
            if not (isNull shown) && not (isNull actual) && shown <> actual then
                TitleTrace.log (fun () ->
                    let window = this.os.windowFromHwnd(hwnd)
                    sprintf "MISSED hwnd=%X class=%s tab=[%s] window=[%s]"
                        (hwnd.ToInt64()) (try window.className with _ -> "?") shown actual)
                PerfTrace.count "title.missed"
                this.setTabInfo hwnd

    member private this.setTsParent(parentHwnd) =
        this.os.windowFromHwnd(this.ts.hwnd).setParent(this.os.windowFromHwnd(parentHwnd), reason="group")
        this.ts.setEdgeOwners(this.os.windowFromHwnd(parentHwnd))

    member private this.updateStripOwner() =
        this.setTsParent(IntPtr.Zero)
        this.repairStripZorder("group-order")

    member private this.stripSwitchActive =
        stripPreview.IsSome || stripClock.ElapsedMilliseconds < stripSwitchUntil

#if DEBUG
    member private this.traceStripSkip(reason: string) =
        if (!_ts).IsSome && stripSkipTrace <> Some reason then
            stripSkipTrace <- Some reason
            VirtualDesktopTrace.handover (fun () ->
                sprintf "switch-zorder-skip group=%X reason=%s" (this.ts.hwnd.ToInt64()) reason)
#endif

    member this.repairStripZorder(reason: string) =
#if DEBUG
        if TabRevertTrace.level = 2 then TabRevertTrace.recordAlways "repair-entry" (zorderCell.value.tryHead |> Option.defaultValue IntPtr.Zero) (fun () -> sprintf "reason=%s" reason)
#endif
        // Hidden or destroyed strips have no pending placement to repair.
        // Reentrant calls must not cancel the outer call's retry reservation.
        if not stripRepairing && ((!_ts).IsNone || isDestroyed.value || not this.ts.visible) then
            stripSwapRetry.Reset()
            stripSwapTarget <- None
        if (!_ts).IsSome && not stripRepairing && not isDestroyed.value && this.ts.visible then
            stripRepairing <- true
            try
                let strip = this.os.windowFromHwnd(this.ts.hwnd)
                if strip.parent.hwnd <> IntPtr.Zero then
                    VirtualDesktopTrace.handover (fun () ->
                        sprintf "strip-anomaly strip=%X owned=%X"
                            (strip.hwnd.ToInt64()) (strip.parent.hwnd.ToInt64()))
                    this.setTsParent(IntPtr.Zero)
                // Move strips only. A shell-cloaked destination still has a
                // native Z-order position; no member is activated or moved.
                let candidates =
                    this.stripMembers
                    |> List.map (fun w ->
                        // Uncloak can precede the coalesced desktop snapshot.
                        if this.stripSwitchActive && w.cloak = Some 0 then
                            { w with presence=VirtualDesktopGroups.Here }
                        else w)
                    |> List.sortBy (let position = this.zorderIndex() in fun w -> position w.hwnd)
                let preferred = stripPreview |> Option.map (fun p -> p.target)
                let front = VirtualDesktopGroups.stripRepairFront this.stripSwitchActive preferred candidates
#if DEBUG
                if TabRevertTrace.level = 2 then
                    TabRevertTrace.recordAlways "repair-candidate" (front |> Option.defaultValue IntPtr.Zero)
                        (fun () -> sprintf "reason=%s selected=%X" reason ((zorderCell.value.tryHead |> Option.defaultValue IntPtr.Zero).ToInt64()))
                let beforeStack = (this.ts.hwnd :: this.ts.edgeHwnds) |> List.map (fun h ->
                    h, front |> Option.exists (TopEdgeGuardPlacement.isAbove h)) |> Map.ofList
#endif
                match front with
                | None ->
                    stripSwapRetry.Reset()
                    stripSwapTarget <- None
#if DEBUG
                    this.traceStripSkip("no-candidate")
#else
                    ()
#endif
                | Some front ->
                    if stripSwapTarget <> Some front then stripSwapRetry.Reset()
                    stripSwapTarget <- Some front
                    let frame = this.os.windowFromHwnd(front)
                    let edges = this.ts.edgeHwnds
                    let rec preceding hwnd depth =
                        let p = this.os.windowFromHwnd(hwnd).prevZorder.hwnd
                        if depth > 0 &&
                           (List.contains p edges ||
                            (TopEdgeGuardPlacement.isGuard p && TopEdgeGuardPlacement.ownerOf p = front)) then
                            preceding p (depth - 1)
                        else p
                    // A layer change needs its own native call. Repair the
                    // exact position immediately afterwards, before yielding.
                    for _ in 1 .. 2 do
                        // Retain the guard budget and allow every additional strip.
                        let before = preceding front (16 + edges.Length)
                        let adjacent = before = strip.hwnd
                        let previous = if adjacent then strip.prevZorder.hwnd else before
                        let frontTopmost = frame.isTopMost
                        let plan = VirtualDesktopGroups.stripStacking adjacent (strip.isTopMost = frontTopmost)
                                       frontTopmost previous (previous <> IntPtr.Zero && this.os.windowFromHwnd(previous).isTopMost)
                        let after =
                            match plan with
                            | VirtualDesktopGroups.KeepStacking -> None
                            | VirtualDesktopGroups.AboveWindow h -> Some h
                            | VirtualDesktopGroups.TopmostLayer -> Some WindowHandleTypes.HWND_TOPMOST
                            | VirtualDesktopGroups.NormalLayer -> Some WindowHandleTypes.HWND_NOTOPMOST
                            | VirtualDesktopGroups.SwapWithFront -> None
#if DEBUG
                        if not adjacent then
                            let w h = this.os.windowFromHwnd(h)
                            VirtualDesktopTrace.handover (fun () ->
                                sprintf "excel-repair strip=%X front=%X plan=%A before=%X beforeClass=%s beforeTopmost=%b beforeOwner=%X stripAbove=%X stripTopmost=%b"
                                    (strip.hwnd.ToInt64()) (front.ToInt64()) plan (before.ToInt64())
                                    (if before = IntPtr.Zero then "-" else (w before).className) (before <> IntPtr.Zero && (w before).isTopMost)
                                    (if before = IntPtr.Zero then 0L else WinUserApi.GetWindow(before, 4).ToInt64())
                                    (strip.prevZorder.hwnd.ToInt64()) strip.isTopMost)
#endif
                        if plan <> VirtualDesktopGroups.SwapWithFront then stripSwapRetry.Reset()
                        if plan = VirtualDesktopGroups.SwapWithFront && stripSwapRetry.TryBegin stripClock.ElapsedMilliseconds then
                            // Preserve our guards as a block between the strip and frame.
                            // Other owned windows are barriers, not windows we may reorder.
                            let rec guardsAbove hwnd remaining guards =
                                let p = this.os.windowFromHwnd(hwnd).prevZorder.hwnd
                                if remaining > 0 && TopEdgeGuardPlacement.isGuard p && TopEdgeGuardPlacement.ownerOf p = front then
                                    guardsAbove p (remaining - 1) (p :: guards)
                                else p, guards
                            let boundary, guards = guardsAbove front 16 []
                            let normal h =
                                let w = this.os.windowFromHwnd(h)
                                w.isWindow && not w.isTopMost
                            let boundarySafe h = h = IntPtr.Zero || this.os.windowFromHwnd(h).isTopMost
                            let ordered() =
                                (strip.hwnd :: guards @ [front]) |> List.pairwise
                                |> List.forall (fun (a, b) -> normal a && normal b && this.os.windowFromHwnd(b).prevZorder.hwnd = a)
#if DEBUG
                            let traceSwap phase action =
                                if TabRevertTrace.level <> 2 then action
                                else fun () ->
                                    TabRevertTrace.record (phase + "-before") front (fun () -> "")
                                    let result = action ()
                                    TabRevertTrace.record (phase + "-after") front (fun () -> sprintf "result=%d" (if result then 1 else 0))
                                    result
                            let result = VirtualDesktopGroups.swapStripFront
                                             (traceSwap "swap-stage" (fun () ->
                                                 normal strip.hwnd && normal front && List.forall normal guards &&
                                                 boundarySafe boundary && strip.tryInsertAfter(front)))
                                             (traceSwap "swap-verify" (fun () ->
                                                 let currentBoundary, currentGuards = guardsAbove front 16 []
                                                 strip.prevZorder.hwnd = front && normal strip.hwnd && normal front &&
                                                 currentBoundary = boundary && currentGuards = guards &&
                                                 boundarySafe currentBoundary && List.forall normal guards))
                                             (traceSwap "swap-lower" (fun () ->
                                                 // Only proceed after observing the strip immediately below the frame.
                                                 VirtualDesktopGroups.lowerStripFront strip.hwnd front guards
                                                     (fun h anchor ->
                                                         let w = this.os.windowFromHwnd(h)
                                                         if this.windows.contains(h) then w.tryInsertAfterPreservingLayer(anchor)
                                                         else w.tryInsertAfter(anchor))))
                                             (traceSwap "swap-ordered" ordered)
#else
                            let result = VirtualDesktopGroups.swapStripFront
                                             (fun () ->
                                                 normal strip.hwnd && normal front && List.forall normal guards &&
                                                 boundarySafe boundary && strip.tryInsertAfter(front))
                                             (fun () ->
                                                 let currentBoundary, currentGuards = guardsAbove front 16 []
                                                 strip.prevZorder.hwnd = front && normal strip.hwnd && normal front &&
                                                 currentBoundary = boundary && currentGuards = guards &&
                                                 boundarySafe currentBoundary && List.forall normal guards)
                                             (fun () ->
                                                 // Only proceed after observing the strip immediately below the frame.
                                                 VirtualDesktopGroups.lowerStripFront strip.hwnd front guards
                                                     (fun h anchor ->
                                                         let w = this.os.windowFromHwnd(h)
                                                         if this.windows.contains(h) then w.tryInsertAfterPreservingLayer(anchor)
                                                         else w.tryInsertAfter(anchor)))
                                             ordered
#endif
                            if result.staged && result.stageVerified && result.lowered = Some true && result.ordered then
                                stripSwapRetry.Succeeded()
#if DEBUG
                            VirtualDesktopTrace.handover (fun () ->
                                sprintf "strip-swap strip=%X front=%X staged=%b stageVerified=%b lowered=%A ordered=%b stripAbove=%X frontAbove=%X retryDelayed=%b"
                                    (strip.hwnd.ToInt64()) (front.ToInt64()) result.staged result.stageVerified result.lowered result.ordered
                                    (strip.prevZorder.hwnd.ToInt64()) (frame.prevZorder.hwnd.ToInt64())
                                    (not (result.staged && result.stageVerified && result.lowered = Some true && result.ordered)))
#endif
                        after |> Option.iter (fun anchor ->
#if DEBUG
                            let previousPosition = strip.prevZorder.hwnd, strip.isTopMost
#endif
                            strip.insertAfter(anchor)
#if DEBUG
                            if previousPosition <> (strip.prevZorder.hwnd, strip.isTopMost) then
                                VirtualDesktopTrace.handover (fun () ->
                                    sprintf "zorder-repair strip=%X reason=%s front=%X wasAbove=%X insertAfter=%X actualAbove=%X topmost=%b"
                                        (strip.hwnd.ToInt64()) reason (front.ToInt64()) (before.ToInt64())
                                        (anchor.ToInt64()) (strip.prevZorder.hwnd.ToInt64()) strip.isTopMost)
#endif
                            )
                // Other edges follow the repaired layer and the same visible front.
                if not (List.isEmpty this.ts.edgeHwnds) then
                    let front = front |> Option.defaultValue IntPtr.Zero
                    try this.ts.followTopStrip(front) with _ -> ()
#if DEBUG
                    let stack = (this.ts.hwnd :: this.ts.edgeHwnds) |> List.map (fun h -> h, TopEdgeGuardPlacement.isAbove h front)
                    if TabRevertTrace.active () || dockStackTrace <> Some(front, stack) then
                        dockStackTrace <- Some(front, stack)
                        if TabRevertTrace.level = 2 then
                            for stripHwnd, above in stack do
                                TabRevertTrace.record "repair-stack" front
                                    (fun () -> sprintf "reason=%s strip=%X stripAboveTarget=%d" reason (stripHwnd.ToInt64()) (if above then 1 else 0))
                        DragTrace.log (fun () ->
                            sprintf "[dockDrag] stack reason=%s group=%X front=%X aboveFront=%A"
                                reason ((this.hwnd: IntPtr).ToInt64()) (front.ToInt64()) stack)
#endif
#if DEBUG
                front |> Option.iter (fun target ->
                    stripSkipTrace <- None
                    let stack = (this.ts.hwnd :: this.ts.edgeHwnds) |> List.map (fun h ->
                        h, this.ts.edgeOfHwnd h, TopEdgeGuardPlacement.isAbove h target)
                    let state = box (target, beforeStack, stack)
                    if TabRevertTrace.active () || not (state.Equals(stripSwitchTrace)) then
                        stripSwitchTrace <- state
                        for h, edge, above in stack do
                            VirtualDesktopTrace.handover (fun () ->
                                sprintf "switch-zorder group=%X strip=%X target=%X edge=%A aboveBefore=%b above=%b reason=%s"
                                    (this.ts.hwnd.ToInt64()) (h.ToInt64()) (target.ToInt64()) edge beforeStack.[h] above reason))
#endif
            finally stripRepairing <- false
#if DEBUG
        else
            this.traceStripSkip(if stripRepairing then "repairing" elif isDestroyed.value then "destroyed" else "not-visible")
#endif

    member private this.syncShellContentHold() =
        if stripPreview.IsNone then
            let state = VirtualDesktopGroups.Live.snapshot()
            let stable = VirtualDesktopGroups.Live.isFresh state && state.current = stripView.current
            if stable then shellStripHoldAttempted <- false
            if not stable && not shellStripHoldAttempted then
                this.ts.holdDesktopContent()
                shellStripHold <- true
                shellStripHoldAttempted <- true
                shellStripHoldUntil <- stripClock.ElapsedMilliseconds + 5000L
            elif shellStripHold && (stable || stripClock.ElapsedMilliseconds >= shellStripHoldUntil) then
                this.ts.releaseDesktopSwitch()
                shellStripHold <- false
                this.ts.batch (fun () ->
                    this.ts.zorder <- zorderCell.value.map(Tab)
                    this.ts.foreground <- this.foregroundTab)

    member private this.updateDimmedTabs(shown: bool) =
        this.syncShellContentHold()
        let state = VirtualDesktopGroups.Live.snapshot()
        let stable = VirtualDesktopGroups.Live.isFresh state && state.current = stripView.current
        let presence h =
            if stable then (VirtualDesktopGroups.Live.read state h).presence
            else stripView.presence |> Map.tryFind h |> Option.defaultValue VirtualDesktopGroups.Unsure
        let away =
            match stripPreview with
            | Some p -> p.dimmed |> List.filter this.windows.contains
            | None -> VirtualDesktopGroups.dimmed state.stripShared shown presence zorderCell.value.list
#if DEBUG
        this.setZorder(zorderCell.value, "refresh-strip-state")
#else
        this.setZorder(zorderCell.value)
#endif
        this.ts.setDimmedTabs(away |> List.map Tab)

    member private this.applyStripPrediction(request: VirtualDesktopGroups.Live.PredictionRequest) =
        if request.id > lastPredictionId && not isDestroyed.value then
            lastPredictionId <- request.id
            let age = VirtualDesktopGroups.Live.predictionAge request
            let latest = VirtualDesktopGroups.Live.snapshot()
            let alreadyConfirmed = VirtualDesktopGroups.Live.isFresh latest &&
                                   latest.readAt >= request.requestedAt && latest.current = Some request.destination
            if request.origin <> this.ts.hwnd && age < 5000L && not alreadyConfirmed then
                let members = this.stripMembers
                let available =
                    members |> List.filter (fun w ->
                        VirtualDesktopGroups.stripMemberVisible {w with presence=VirtualDesktopGroups.Here})
                    |> List.map (fun w -> w.hwnd) |> Set.ofList
                let previous = zorderCell.value.list |> List.map (fun h ->
                    h, (stripView.presence.TryFind h |> Option.defaultValue (VirtualDesktopGroups.Live.read request.state h).presence)) |> Map.ofList
                let plan = VirtualDesktopGroups.predictStrip request.destination request.state.reads request.state.stripShared
                               previous available this.ts.visible (zorderCell.value.list |> List.sortBy (this.zorderIndex()))
                // Only strips visible on both desktops predict their content.
                // Native visibility remains under the ordinary desktop pass.
                match plan.front with
                | Some front when VirtualDesktopGroups.predictStripContent this.ts.visible plan ->
                    stripClickedAt <- request.requestedAt
                    shellStripHold <- false
                    stripPreview <- Some { target=front; destination=request.destination
                                           expires=stripClock.ElapsedMilliseconds + 5000L - age; dimmed=plan.dimmed }
                    predictingOtherGroup <- true
                    stripSwitchUntil <- stripClock.ElapsedMilliseconds + 1500L
                    this.repairStripZorder("prediction")
#if DEBUG
                    predictedContent <- Some(request.id, request.tick, plan.front, List.sort plan.dimmed, plan.order)
#else
                    predictedContent <- Some()
#endif
                    this.ts.withContentSource("prediction", fun () ->
                        this.ts.prepareDesktopSwitch(Tab front, List2(plan.order |> List.map Tab), plan.dimmed |> List.map Tab, source="prediction"))
                    VirtualDesktopTrace.handover (fun () ->
                        sprintf "prediction-apply strip=%X id=%d knownTick=%d ageMs=%d" (this.ts.hwnd.ToInt64()) request.id request.tick age)
                | _ ->
                    if predictedContent.IsSome then
                        stripPreview <- None
                        predictedContent <- None
                        predictingOtherGroup <- false
                        this.ts.releaseDesktopSwitch()
                        this.refreshStripState("prediction-cancel")
                    VirtualDesktopTrace.handover (fun () ->
                        sprintf "prediction-deferred strip=%X id=%d currentVisible=%b predictedVisible=%b knownTick=%d"
                            (this.ts.hwnd.ToInt64()) request.id this.ts.visible plan.shown request.tick)

    member private this.finishStripPreview() =
        match stripPreview with
        | None -> false
        | Some p ->
            let state = VirtualDesktopGroups.Live.snapshot()
            let confirmed =
                VirtualDesktopGroups.stripPreviewConfirmed stripClickedAt state.readAt
                    (VirtualDesktopGroups.Live.isFresh state) state.current
                    ((VirtualDesktopGroups.Live.read state p.target).presence = VirtualDesktopGroups.Here)
                    (this.os.windowFromHwnd(p.target).cloakedValue = Some 0) p
            if VirtualDesktopGroups.keepStripPreview stripClock.ElapsedMilliseconds
                   (this.windows.contains(p.target)) confirmed p then false else
            stripPreview <- None
            this.ts.releaseDesktopSwitch()
            shellStripHoldAttempted <- true
            if confirmed then
                stripView <- { stripView with current=state.current; presence=state.reads |> Map.map (fun _ r -> r.presence) }
#if DEBUG
            predictedContent |> Option.iter (fun (id, tick, front, dimmed, order) ->
                let presence h = (VirtualDesktopGroups.Live.read state h).presence
                let actualDimmed = VirtualDesktopGroups.dimmed state.stripShared desktopShown presence zorderCell.value.list |> List.sort
                let actualFront, actualOrder = this.stripFrontDecision(zorderCell.value.list)
                VirtualDesktopTrace.handover (fun () ->
                    sprintf "prediction-confirm strip=%X id=%d knownTick=%d confirmed=%b equal=%b"
                        (this.ts.hwnd.ToInt64()) id tick confirmed (front=actualFront && dimmed=actualDimmed && order=actualOrder)))
#endif
            predictedContent <- None
            predictingOtherGroup <- false
            VirtualDesktopTrace.handover (fun () ->
                sprintf "strip-preview-end strip=%X confirmed=%b" (this.ts.hwnd.ToInt64()) confirmed)
            true

    member this.applyStripDesktop(shown: bool, view: VirtualDesktopGroups.StripView) = this.ts.withContentSource("desktop-pass", fun () -> this.withUpdate <| fun () ->
        let view = { view with presence=view.presence |> Map.filter (fun h _ -> this.windows.contains h) }
        let unchanged = appliedStripView |> Option.exists (fun (oldShown, oldView) -> VirtualDesktopGroups.sameStripView shown oldShown view oldView)
        appliedStripView <- Some(shown, view)
        let orderDesktopChanged = stripView.current <> view.current
        let orderBecameShown = shown && not desktopShown
        if orderDesktopChanged then
            stripSwitchUntil <- stripClock.ElapsedMilliseconds + 1500L
        stripView <- view
        if taskbarOrderEnabled && (orderDesktopChanged || not shown) then
            // A desktop switch drops what is waiting, but an order that was
            // completed stays valid: do not rebuild every group on each switch.
            let completed = taskbarOrderCompleted
            let positionCompleted = taskbarPositionCompleted
            this.cancelTaskbarOrder("desktop-transition")
            taskbarOrderCompleted <- completed
            taskbarPositionCompleted <- positionCompleted
        desktopShown <- shown
        if taskbarOrderEnabled && shown && (orderDesktopChanged || orderBecameShown) then
            let front =
                if stripGroupMinimized then
                    taskbarOrderFront |> Option.filter this.windows.contains |> Option.orElse zorderCell.value.tryHead
                else zorderCell.value.tryHead
            front |> Option.iter (fun hwnd -> this.requestTaskbarOrder(hwnd, true, "desktop"))
        this.ts.desktopNoticeTick <- view.noticeTick
        let ended = this.finishStripPreview()
        if unchanged && not ended && not this.stripSwitchActive then
#if DEBUG
            this.traceStripSkip("desktop-view")
            stripPassSkipped <- stripPassSkipped + 1
            VirtualDesktopTrace.periodic false (fun () ->
                sprintf "desktop-strip-skip strip=%X count=%d noticeTick=%A" (this.ts.hwnd.ToInt64()) stripPassSkipped view.noticeTick)
#else
            ()
#endif
        else
            // Compute the final content and visibility in one strip batch. A group
            // present on both desktops never takes an intermediate hidden state.
            this.updateDimmedTabs(shown)
            desktopHiddenCell.set(not shown)
            this.updateIsVisible()
            this.foreground <- this.os.foreground.hwnd
            this.ts.foreground <- this.foregroundTab
            updateTabVisibility()
            this.syncCaptionDragTargets()
            VirtualDesktopTrace.periodic (not unchanged || ended) (fun () ->
                sprintf "desktop-strip strip=%X noticeTick=%A decision=%b visible=%b dimmed=%d"
                    (this.ts.hwnd.ToInt64()) view.noticeTick shown (shouldShowTabStrip())
                    (VirtualDesktopGroups.dimmed (VirtualDesktopGroups.Live.snapshot()).stripShared shown (fun h -> view.presence |> Map.tryFind h |> Option.defaultValue VirtualDesktopGroups.Unsure) zorderCell.value.list).Length)
            desktopChangedEvent.Trigger()
            this.repairStripZorder("desktop-pass"))

    member this.applyDesktopState(shown: bool, state: VirtualDesktopGroups.Live.Snapshot) =
        let view : VirtualDesktopGroups.StripView = {
            current=state.current; noticeTick=None
            presence=state.reads |> Map.map (fun _ r -> r.presence) }
        this.applyStripDesktop(shown, view)

    member private this.refreshStripState(reason: string) =
        this.checkTabActivationRetry()
        // The tick and the system-wide reorder notification come all the time;
        // nearly always nothing that concerns this group has changed.
        let periodic = (reason = "maintenance" || reason = "global-reorder")
        let transient = this.stripSwitchActive || shellStripHold
        let unchanged =
            periodic && not transient && not (stripSwapRetry.IsDue stripClock.ElapsedMilliseconds) &&
            not (VirtualDesktopGroups.stripSafetyRefreshDue lastStripRefreshAt stripClock.ElapsedMilliseconds) &&
            (!_ts).IsSome &&
            not isDestroyed.value && not (isNull lastStripSignature) &&
            (try lastStripSignature.Equals(this.stripStateSignature((reason = "maintenance"))) with _ -> false)
        if unchanged then
            PerfTrace.count "strip.refresh.skipped"
#if DEBUG
            this.traceStripSkip("signature")
#endif
        else
            PerfTrace.count "strip.refresh.run"
            lastStripRefreshAt <- stripClock.ElapsedMilliseconds
            // If the refresh throws, the old signature must not make the next tick skip.
            lastStripSignature <- null
            this.refreshStripStateNow(reason)
            lastStripSignature <-
                // A transient refresh cannot stand in for the first ordinary pass.
                if not transient && not this.stripSwitchActive && not shellStripHold &&
                   not tabActivationRetrySkippedSaveZorder && (!_ts).IsSome && not isDestroyed.value then
                    (try this.stripStateSignature(false) with _ -> null)
                else null

    member private this.refreshStripStateNow(reason: string) = this.ts.withContentSource(reason, fun () ->
#if DEBUG
        use trace = Bemo.Win32.GroupCallTrace.Operation("group.refreshStrip")
#endif
        let ended = this.finishStripPreview()
#if DEBUG
        this.saveZorder(if TabRevertTrace.level > 0 then "refreshStripStateNow:" + reason else "")
#else
        this.saveZorder()
#endif
        this.updateDimmedTabs(desktopShown)
        this.updateIsVisible()
        if ended then this.ts.foreground <- this.foregroundTab
        updateTabVisibility()
        this.repairStripZorder(reason)
#if DEBUG
        let strip = this.os.windowFromHwnd(this.ts.hwnd)
        if strip.parent.hwnd <> IntPtr.Zero || strip.isCloaked then
            VirtualDesktopTrace.handover (fun () ->
                sprintf "strip-anomaly strip=%X owner=%X cloak=%A visible=%b noticeTick=%A"
                    (strip.hwnd.ToInt64()) (strip.parent.hwnd.ToInt64()) strip.cloakedValue strip.isVisible stripView.noticeTick)
#endif
        )

    member this.isDesktopShownThreadSafe = desktopShown
    // Set at once from the main thread, ahead of applyDesktopState, so that
    // nothing asking in between is told the old answer.
    member this.markDesktopShown(shown: bool) = desktopShown <- shown
    member this.desktopHome
        with get() = desktopHomeValue
        and set(value: Guid option) = desktopHomeValue <- value
    member this.desktopChanged = desktopChangedEvent.Publish

    member this.isPinned(hwnd) = this.ts.isPinned(Tab(hwnd))
    // Thread-safe version for cross-thread reads (e.g., save from main thread)
    member this.isPinnedThreadSafe(hwnd) = this.ts.isPinnedThreadSafe(Tab(hwnd))
    // Real on-screen tab order for cross-thread reads (thread-safe snapshot)
    member this.visualOrderHwndsThreadSafe = this.ts.visualOrderThreadSafe.map(fun (Tab h) -> h)
    member this.pinTab(hwnd) =
        this.ts.pinTab(Tab(hwnd))
        Services.program.setWindowPinned(hwnd, true)
    member this.unpinTab(hwnd) =
        this.ts.unpinTab(Tab(hwnd))
        Services.program.setWindowPinned(hwnd, false)
    member this.pinAll(?edge: TabEdges.Edge) =
        this.ts.pinAll(?edge=edge)
        let targets = edge |> Option.map this.ts.bandOf |> Option.defaultValue this.ts.visualOrder
        targets.iter(fun (Tab h) -> Services.program.setWindowPinned(h, true))
    member this.unpinAll(?edge: TabEdges.Edge) =
        this.ts.unpinAll(?edge=edge)
        let targets = edge |> Option.map this.ts.bandOf |> Option.defaultValue this.ts.visualOrder
        targets.iter(fun (Tab h) -> Services.program.setWindowPinned(h, false))
    member this.pinnedCount = this.ts.pinnedTabs.count
    member this.allPinned = this.ts.pinnedTabs.count = this.ts.tabs.count
    member this.nonePinned = this.ts.pinnedTabs.count = 0

    // ----- Multi-tab selection -----
    // The active tab is treated as an implicit action target alongside the
    // selected ones. Pending add-button transfers live outside that set.
    // WindowGroup is the source of truth (in
    // IntPtr form); it mirrors changes into the underlying TabStrip (in Tab
    // form) so the sprite layer can read them per-frame without translation.
    member private this.activeHwnd = zorderCell.value.tryHead
    member private this.pushSelectedToTabStrip(next: Set2<IntPtr>) =
        let asTabs = next.items.map(Tab) |> Set2
        this.ts.setSelectedTabs(asTabs)
    member private this.applySelected(next: Set2<IntPtr>) =
        let cur = selectedTabsCell.value
        if next <> cur then
            selectedTabsCell.set(next)
            this.pushSelectedToTabStrip(next)
    member this.selectedTabs = selectedTabsCell.value
    member this.isSelected(hwnd: IntPtr) = selectedTabsCell.value.contains(hwnd)
    member this.clearSelected() =
        addTabRetentions <- Map.empty
        this.applySelected(Set2<IntPtr>())
    // Set or clear the selected flag for a single tab. Setting it on the
    // active tab is a no-op (active is always the implicit target).
    member this.setSelected(hwnd: IntPtr, isSel: bool) =
        addTabRetentions <- Map.empty
        let isActive = this.activeHwnd.exists((=) hwnd)
        if isActive then ()
        else
            let cur = selectedTabsCell.value
            let next =
                if isSel then cur.add(hwnd)
                else cur.remove(hwnd)
            this.applySelected(next)
    member this.prepareAddTabSelection(batch, originals: IntPtr list) =
        match this.activeHwnd with
        | Some active when originals.Length > 1 ->
            let retention: AddTabButton.Retention<IntPtr> = {
                originalActive = active
                selected = selectedTabsCell.value.items.list |> Set.ofList |> Set.remove active
                arrival = None
            }
            addTabRetentions <- addTabRetentions |> Map.filter (fun _ (expires, _) -> stripClock.ElapsedMilliseconds < expires)
                                |> Map.add batch (stripClock.ElapsedMilliseconds + 30000L, retention)
        | _ -> ()

    member private this.advanceAddTabSelection() =
        addTabArrivals <- addTabArrivals |> Map.filter (fun _ expires -> stripClock.ElapsedMilliseconds < expires)
        let batchForeground = this.activeHwnd |> Option.exists (fun hwnd -> Map.containsKey hwnd addTabArrivals)
        let members = Set.ofList this.windows.items.list
        let mutable selected = selectedTabsCell.value.items.list |> Set.ofList
        addTabRetentions <- addTabRetentions |> Map.toList |> List.choose (fun (batch, (expires, retention)) ->
            if stripClock.ElapsedMilliseconds >= expires then None
            else
                let next, pending = AddTabButton.advanceRetention members this.activeHwnd batchForeground selected retention
                selected <- next
                pending |> Option.map (fun value -> batch, (expires, value))) |> Map.ofList
        this.applySelected(Set2(List2(Set.toList selected)))

    member this.retainAddTabSelection(batch, arrival) =
        addTabArrivals <- addTabArrivals |> Map.filter (fun _ expires -> stripClock.ElapsedMilliseconds < expires)
                         |> Map.add arrival (stripClock.ElapsedMilliseconds + 30000L)
        match Map.tryFind batch addTabRetentions with
        | Some(expires, retention) ->
            addTabRetentions <- Map.add batch (expires, AddTabButton.observeArrival arrival retention) addTabRetentions
            this.advanceAddTabSelection()
        | None -> ()
    member this.toggleSelected(hwnd: IntPtr) =
        this.setSelected(hwnd, this.isSelected(hwnd).not)
    // Select the inclusive range of tabs from the currently active tab to
    // `targetHwnd` in visualOrder. The active tab itself is NOT placed into
    // the selected set (it is the implicit target). Called by Shift+click.
    member this.selectRange(targetHwnd: IntPtr) =
        addTabRetentions <- Map.empty
        match this.activeHwnd with
        | None ->
            this.applySelected(Set2(List2([targetHwnd])))
        | Some active when active = targetHwnd ->
            this.clearSelected()
        // A range is taken inside one edge only (3-3): a Shift+click on a tab
        // of another edge leaves the selection as it is (TabEdges.selectRange).
        | Some active when this.ts.edgeOf(Tab(active)) <> this.ts.edgeOf(Tab(targetHwnd)) ->
            ()
        | Some active ->
            let order = this.ts.visualOrder.list |> List.map (fun (Tab h) -> h)
            let idxActive = order |> List.tryFindIndex ((=) active)
            let idxTarget = order |> List.tryFindIndex ((=) targetHwnd)
            match idxActive, idxTarget with
            | Some a, Some t ->
                let lo = min a t
                let hi = max a t
                let inRange = order |> List.mapi (fun i h -> i, h) |> List.filter (fun (i, _) -> i >= lo && i <= hi) |> List.map snd
                let filtered = inRange |> List.filter (fun h -> h <> active)
                let next = Set2(List2(filtered))
                this.applySelected(next)
            | _ ->
                ()
    // Action targets for commands such as close / color / detach: the active
    // tab first (so commands that need a "primary" still get one), then the
    // selected tabs in visualOrder. Excludes the active tab from the
    // selected portion to avoid duplicates.
    member this.actionTargetTabs() =
        let selected = selectedTabsCell.value
        match this.activeHwnd with
        | None -> selected.items.list
        | Some active ->
            let order = this.ts.visualOrder.list |> List.map (fun (Tab h) -> h)
            let othersInOrder = order |> List.filter (fun h -> h <> active && selected.contains(h))
            active :: othersInOrder
    member this.countToLeft(hwnd) = this.ts.countToLeft(Tab(hwnd))
    member this.countToRight(hwnd) = this.ts.countToRight(Tab(hwnd))
    member this.pinLeftTabs(hwnd) =
        this.ts.pinLeftTabs(Tab(hwnd))
        this.ts.visualOrder.iter(fun (Tab h) -> Services.program.setWindowPinned(h, this.ts.isPinned(Tab(h))))
    member this.pinRightTabs(hwnd) =
        this.ts.pinRightTabs(Tab(hwnd))
        this.ts.visualOrder.iter(fun (Tab h) -> Services.program.setWindowPinned(h, this.ts.isPinned(Tab(h))))
    member this.unpinLeftTabs(hwnd) =
        this.ts.unpinLeftTabs(Tab(hwnd))
        this.ts.visualOrder.iter(fun (Tab h) -> Services.program.setWindowPinned(h, this.ts.isPinned(Tab(h))))
    member this.unpinRightTabs(hwnd) =
        this.ts.unpinRightTabs(Tab(hwnd))
        this.ts.visualOrder.iter(fun (Tab h) -> Services.program.setWindowPinned(h, this.ts.isPinned(Tab(h))))

    member this.setTabFillColor(hwnd, color : Color option) =
        this.ts.setTabFillColor(Tab(hwnd), color)
        Services.program.setWindowFillColor(hwnd, color)
    member this.getTabFillColor(hwnd) = this.ts.getTabFillColor(Tab(hwnd))
    // Thread-safe versions for cross-thread reads
    member this.getTabFillColorThreadSafe(hwnd) = this.ts.getTabFillColorThreadSafe(Tab(hwnd))

    member this.setTabUnderlineColor(hwnd, color : Color option) =
        this.ts.setTabUnderlineColor(Tab(hwnd), color)
        Services.program.setWindowUnderlineColor(hwnd, color)
    member this.getTabUnderlineColor(hwnd) = this.ts.getTabUnderlineColor(Tab(hwnd))
    member this.getTabUnderlineColorThreadSafe(hwnd) = this.ts.getTabUnderlineColorThreadSafe(Tab(hwnd))

    member this.setTabBorderColor(hwnd, color : Color option) =
        this.ts.setTabBorderColor(Tab(hwnd), color)
        Services.program.setWindowBorderColor(hwnd, color)
    member this.getTabBorderColor(hwnd) = this.ts.getTabBorderColor(Tab(hwnd))
    member this.getTabBorderColorThreadSafe(hwnd) = this.ts.getTabBorderColorThreadSafe(Tab(hwnd))

    member this.setTabAlign(hwnd, alignment : TabAlign) =
        if not (this.ts.isEdgeCentered (this.ts.edgeOf (Tab hwnd))) then
            this.ts.setTabAlign(Tab(hwnd), alignment)
            Services.program.setWindowAlignment(hwnd, Some(alignment))
    // Bulk variant: keeps the tabs' relative order (see TabStrip.setTabsAlign)
    member this.setTabsAlign(hwnds: IntPtr list, alignment : TabAlign) =
        if hwnds |> List.forall (fun h -> not (this.ts.isEdgeCentered (this.ts.edgeOf (Tab h)))) then
            this.ts.setTabsAlign(hwnds |> List.map Tab, alignment)
            hwnds |> List.iter (fun h -> Services.program.setWindowAlignment(h, Some(alignment)))
    member this.centeredTabEdges
        with get() = this.ts.centeredTabEdges
        and set(value) = this.ts.centeredTabEdges <- value
    member this.setEdgeAlign(edge, alignment) =
        this.ts.setEdgeAlign(edge, alignment)
        this.ts.visualOrder.iter(fun (Tab h as t) ->
            if this.ts.edgeOf t = edge then Services.program.setWindowAlignment(h, Some alignment))
    member this.getTabAlign(hwnd) = this.ts.getTabAlign(Tab(hwnd))
    // The edge of a tab of this group. Kept by the group and nowhere else: a
    // window shown on all desktops can be on the left in one desktop's group
    // and on the top in another's.
    member this.setTabEdge(hwnd, edge: TabEdges.Edge) = this.ts.setTabEdge(Tab(hwnd), edge)
    // A saved edge put back by the restore (1-4-1): an edge no longer allowed
    // gives way to the first allowed one (1-5).
    member this.restoreTabEdge(hwnd, edge: TabEdges.Edge) =
        if this.windows.contains(hwnd) then
            let restored = TabEdges.fallback this.ts.allowedEdges edge
            if restored <> this.ts.edgeOf(Tab(hwnd)) then this.ts.setTabEdge(Tab(hwnd), restored)
    member this.tabEdge(hwnd) = this.ts.edgeOf(Tab(hwnd))
    member this.tabEdgeThreadSafe(hwnd) = this.ts.edgeOfThreadSafe(Tab(hwnd))
    member this.alignCountToLeft(hwnd) = this.ts.alignCountToLeft(Tab(hwnd))
    member this.alignCountToRight(hwnd) = this.ts.alignCountToRight(Tab(hwnd))
    member this.alignLeftTabs(hwnd, newAlignment) =
        this.ts.alignLeftTabs(Tab(hwnd), newAlignment)
        this.ts.visualOrder.iter(fun (Tab h) -> Services.program.setWindowAlignment(h, Some(this.ts.getTabAlign(Tab(h)))))
    member this.alignRightTabs(hwnd, newAlignment) =
        this.ts.alignRightTabs(Tab(hwnd), newAlignment)
        this.ts.visualOrder.iter(fun (Tab h) -> Services.program.setWindowAlignment(h, Some(this.ts.getTabAlign(Tab(h)))))

    member this.tabPosition
        with get() = perGroupTabPosition
        and set(value) =
            perGroupTabPosition <- value
            let alignment =
                match value with
                | "TopLeft" -> TopLeft
                | _ -> TopRight
            this.ts.setAlignment(this.ts.direction, alignment)

    member this.perGroupTabPositionValue
        with get() = perGroupTabPosition
        and set(value) =
            perGroupTabPosition <- value
            let alignment =
                match value with
                | "TopLeft" -> TopLeft
                | _ -> TopRight
            this.ts.setAlignment(this.ts.direction, alignment)

    member this.snapTabMarginMode
        with get() = perGroupSnapTabMarginMode
        and set(value) =
            let mode = SnapTabMarginMode.normalize value
            if mode <> perGroupSnapTabMarginMode then
                perGroupSnapTabMarginMode <- mode
                // Cancel pending work and forget the previous mode's placement.
                this.resetExternalSnapGeometry(true)
                snapRoomEvent.Trigger(true)

    // Existing geometry keeps its boolean contract for both enabled modes.
    member this.snapTabHeightMargin
        with get() = SnapTabMarginMode.enabled perGroupSnapTabMarginMode

    member this.lockWindowPosition
        with get() = captionDragEnabled
        and set(value) =
            this.applyLockWindowPosition(value)
            lockChangedEvent.Trigger()

    // Registering the windows is what turns the hook on for them, so the
    // registration has to follow the setting both ways. An armed fallback is
    // dropped at once when the lock goes off, even in the middle of a drag.
    member private this.applyLockWindowPosition(value: bool) =
        captionDragEnabled <- value
        this.syncCaptionDragTargets()
        if not value then this.endCaptionDragFallback "lock turned off"

    member private this.syncCaptionDragTargets() =
        if captionDragEnabled && desktopShown then this.windows.items.iter (CaptionDragTargets.add captionDragOwner)
        else this.windows.items.iter (CaptionDragTargets.remove captionDragOwner)

    member this.hwnd = this.ts.hwnd

    member private this.os : OS = _os
       
    member private this.windowCount = this.windows.count

    member this.placementBounds : Rect = placement.value.map(fst).def(Rect())

    member private this.isTop(hwnd) = zorderCell.value.where(isMinimized >> not).tryHead = Some(hwnd)

    member private this.joinBounds(bounds: Rect) : JoinSelfMove.Bounds =
        { x = bounds.x; y = bounds.y; width = bounds.width; height = bounds.height }

    // Protect only base adoption. Never swallow a location event or a group move.
    member private this.observeJoinPosition(hwnd: IntPtr) =
        match joinPlacements.TryGetValue hwnd with
        | false, _ -> false
        | true, state ->
            let window = this.os.windowFromHwnd(hwnd)
            let normal = not window.isMinimized && not window.isMaximized
            let next, action =
                JoinSelfMove.observe joinClock.ElapsedMilliseconds window.isInMoveSize normal
                    window.placement.showCmd (Win32Helper.WindowArrangedState(hwnd))
                    (followerPlacements.HasPending(hwnd) || pendingBackgroundMoves.ContainsKey(hwnd))
                    (this.os.isOnScreen(Rect(Pt(state.target.x, state.target.y), Sz(state.target.width, state.target.height))))
                    (this.joinBounds(window.bounds)) state
            if not window.isWindow || action = JoinSelfMove.Release then
                joinPlacements.Remove(hwnd) |> ignore
                false
            else
                joinPlacements.[hwnd] <- next
#if DEBUG
                let trace reason =
                    WindowFrameMargin.trace (sprintf "%s hwnd=%X bounds=%A target=%A ms=%d"
                        reason (int64 hwnd) window.bounds state.target (joinClock.ElapsedMilliseconds - state.started))
                match action with
                | JoinSelfMove.Reapply n ->
                    if state.retries = 0 then trace "self-move"
                    trace (sprintf "reapply %d" n)
                | JoinSelfMove.GiveUp -> trace "give-up"
                | _ -> ()
#endif
                match action with
                | JoinSelfMove.Reapply _ when not window.isMinimized && not window.isMaximized ->
                    pendingBackgroundMoves.Remove(hwnd) |> ignore
                    // Preserve accepted size, including minimum-size and grid constraints.
                    sharedPlacementWrites.Remove(hwnd) |> ignore
                    followerPlacements.Synchronous(hwnd, fun () -> window.setPositionOnly state.target.x state.target.y)
                    this.recordJoinArrangement(hwnd)
                    this.recordInternalSnapGeometry(hwnd)
                | _ -> ()
                action <> JoinSelfMove.Accept

    member private this.joinBaseBounds(hwnd, bounds: Rect) =
        let blocked = this.observeJoinPosition(hwnd)
        match placement.value with
        | Some(approved, _) when blocked ->
            let result = JoinSelfMove.baseBounds true (this.joinBounds approved) (this.joinBounds bounds)
            Rect(Pt(result.x, result.y), Sz(result.width, result.height))
        | _ -> bounds

    member private this.allowJoinFollower(hwnd, bounds: Rect, showCmd: int) =
        match joinPlacements.TryGetValue hwnd with
        | false, _ -> true
        | true, state ->
            let target =
                if showCmd = ShowWindowCommands.SW_SHOWMAXIMIZED then bounds
                else this.applyWindowMarginForWrite(hwnd, bounds)
            // Both follower passes share the approved group key, even when the
            // maximized native frame differs from its work-area rectangle.
            let groupBounds, groupShow =
                match placement.value with
                | Some(approved, wp) -> approved, wp.showCmd
                | None -> bounds, showCmd
            let groupKey = this.joinBounds groupBounds, int groupShow
            // Observe a rejected unchanged target before ordinary follower code
            // can turn a notification into an uncounted placement attempt.
            let blocked = state.group = groupKey && this.observeJoinPosition(hwnd)
            let apply =
                match joinPlacements.TryGetValue hwnd with
                | false, _ -> true
                | true, current ->
                    let next, apply = JoinSelfMove.follow (this.joinBounds target) groupKey current
                    if not blocked then joinPlacements.[hwnd] <- next
                    not blocked && apply
            // A current async lane gets its existing one-shot synchronous fallback.
            apply || synchronousFollowers.Contains(hwnd)

    member private this.recordJoinArrangement(hwnd) =
        match joinPlacements.TryGetValue hwnd with
        | true, state ->
            joinPlacements.[hwnd] <- JoinSelfMove.placed (Win32Helper.WindowArrangedState(hwnd)) state
        | _ -> ()

    member private this.recordJoinTarget(hwnd, bounds: Rect) =
        match joinPlacements.TryGetValue hwnd with
        | true, state -> joinPlacements.[hwnd] <- JoinSelfMove.marginTarget (this.joinBounds bounds) state
        | _ -> ()

    member private this.saveTopWindowPlacement() = PerfTrace.time "group.saveTopPlacement" <| fun () ->
        let window = this.os.windowFromHwnd(zorderCell.value.head)
        sharedPlacementWrites.Remove(window.hwnd) |> ignore
        this.refreshWindowMargin(window.hwnd) |> ignore
        // A dying window (e.g. LibreOffice tearing down under load) reports
        // degenerate bounds: GetWindowRect fails and yields (0,0,0,0). Never
        // save such a placement — it would later be applied to every other
        // window in the group.
        let liveBounds = window.bounds
        if  not maximizedScreenMove && window.isWindow &&
            window.isMinimized.not &&
            liveBounds.width > 0 && liveBounds.height > 0 &&
            this.os.isOnScreen(liveBounds)
            then
            let bounds =
                if window.isMaximized then
                    //windows are placed slightly off screen when maximized, get the bounds of the monitor instead
                    match Mon.fromHwnd(window.hwnd) with
                    | Some(mon) -> mon.workRect.move(-1,-1)
                    | None -> window.bounds
                else window.bounds
            // If the foreground window has a margin, always compensate to get the real group bounds.
            // Owned resize frames lie outside the native rectangle.
            // Skip when maximized: bounds already match the work rect.
            let adjustedBounds =
                if this.hasWindowMargin(window.hwnd) && not window.isMaximized then
                    this.removeWindowMarginForRead(window.hwnd, bounds)
                else bounds
            let observedBounds = adjustedBounds
            let adjustedBounds = this.joinBaseBounds(window.hwnd, observedBounds)
            let wp = window.placement
            let wp =
                match placement.value with
                | Some(_, previous) when adjustedBounds.location <> observedBounds.location ->
                    { wp with rcNormalPosition = Rect(previous.rcNormalPosition.location, wp.rcNormalPosition.size) }
                | _ -> wp
            maximizedFrameBounds <- if window.isMaximized then Some liveBounds else None
            placementSource <- window.hwnd
#if DEBUG
            WindowFrameMargin.trace (
                sprintf "base reason=top group=%X source=%X bounds=%A margin=%A"
                    (int64 this.hwnd) (int64 placementSource) adjustedBounds (frameMargins.Get(window.hwnd, 96)))
#endif
            placement.set(Some(adjustedBounds, wp))
            this.publishMarginBase()
           
    member private this.waitForDpiChange(hwnd: IntPtr, initialDpi: uint32, maxWaitMs: int) = PerfTrace.time "group.follower.waitDpi" <| fun () ->
        let mutable currentDpi = initialDpi
        let mutable elapsed = 0
        let checkInterval = 10 // Check every 10ms
        
        while elapsed < maxWaitMs && currentDpi = initialDpi do
            System.Threading.Thread.Sleep(checkInterval)
            elapsed <- elapsed + checkInterval
            currentDpi <- WinUserApi.GetDpiForWindow(hwnd)
            
        currentDpi <> initialDpi // Return true if DPI changed

    // Keep the target across queued LOCATIONCHANGEs, including repeated echoes.
    // A different observed rectangle or show state invalidates it on adoption.
    member private this.writeSharedFollowerBounds(hwnd: IntPtr, bounds: Rect, write: unit -> unit) =
        this.recordJoinTarget(hwnd, bounds)
        let window = this.os.windowFromHwnd(hwnd)
        // Non-shared callers also pass here, even when no native write is needed.
        let shared = (VirtualDesktopGroups.Live.shared()).Contains hwnd
        if VirtualDesktopGroups.placementWrite shared false false = VirtualDesktopGroups.ForgetWrite then
            sharedPlacementWrites.Remove(hwnd) |> ignore
        if window.bounds <> bounds then
            let showCmd = window.placement.showCmd
            match VirtualDesktopGroups.placementWrite shared true (showCmd = ShowWindowCommands.SW_SHOWNORMAL) with
            | VirtualDesktopGroups.RememberWrite -> sharedPlacementWrites.[hwnd] <- (bounds, showCmd)
            | VirtualDesktopGroups.ForgetWrite -> sharedPlacementWrites.Remove(hwnd) |> ignore
            | VirtualDesktopGroups.KeepWrite -> ()
            try
                write()
                this.recordJoinArrangement(hwnd)
            with _ ->
                sharedPlacementWrites.Remove(hwnd) |> ignore
                reraise()

    // Common method to apply window bounds with DPI-aware logic
    member private this.applyWindowBoundsWithDpiHandling(hwnd:IntPtr, bounds:Rect,
            ?preserveSharedWrite: bool, ?destinationDpi: uint32) = PerfTrace.time "group.follower.dpiBounds" <| fun () ->
        this.recordJoinTarget(hwnd, bounds)
        snapRoomPendingWrites.Remove(hwnd) |> ignore
        if not (defaultArg preserveSharedWrite false) then sharedPlacementWrites.Remove(hwnd) |> ignore
        let window = this.os.windowFromHwnd(hwnd)

        // Skip the move if bounds already match - SetWindowPos is expensive and apps that
        // fire EVENT_OBJECT_LOCATIONCHANGE without actually moving (e.g. LibreOffice) would
        // otherwise trigger redundant work and cascading follow-up events.
        snapRoomBounds.[hwnd] <- bounds
        if window.bounds = bounds then () else

#if DEBUG
        WindowFrameMargin.trace (
            sprintf "move reason=dpi-placement group=%X hwnd=%X source=%X target=%A"
                (int64 this.hwnd) (int64 hwnd) (int64 placementSource) bounds)
#endif
        // Get current DPI (before move) and target DPI (after move)
        let currentDpi = WinUserApi.GetDpiForWindow(hwnd)
        let targetDpi = defaultArg destinationDpi (
            // Find other windows in the group (excluding current hwnd)
            let otherWindows = zorderCell.value.where(fun h -> h <> hwnd)
            match otherWindows.tryHead with
            | Some(otherHwnd) ->
                // Use DPI of another window in the group
                WinUserApi.GetDpiForWindow(otherHwnd)
            | None ->
                // No other windows, use current DPI
                currentDpi)

        // Use different approach based on DPI change
        if currentDpi <> targetDpi then
            // Different DPI: use position-first approach to handle DPI scaling
            PerfTrace.time "group.follower.position" <| fun () -> window.setPositionOnly bounds.x bounds.y

            // Wait for DPI change (max 200ms)
            if this.waitForDpiChange(hwnd, currentDpi, 200) then
                // DPI changed, wait a bit more for stabilization
                System.Threading.Thread.Sleep(20)

            // Apply final position with size
            PerfTrace.time "group.follower.move" <| fun () -> window.move(bounds)
        else
            // Same DPI: move with position and size at once for better performance
            PerfTrace.time "group.follower.move" <| fun () -> window.move(bounds)

        snapRoomBounds.[hwnd] <- window.bounds
        this.recordJoinArrangement(hwnd)

    // The position-first DPI protocol is retained, but its wait is a timer,
    // not a sleep on the group thread. Tickets prevent an old correction from
    // moving a detached member or overwriting a newer placement.
    member private this.applyBackgroundWindowBounds(hwnd: IntPtr, bounds: Rect) =
        snapRoomPendingWrites.Add(hwnd) |> ignore
        snapRoomBounds.[hwnd] <- bounds
        sharedPlacementWrites.Remove(hwnd) |> ignore
        let window = this.os.windowFromHwnd(hwnd)
#if DEBUG
        WindowFrameMargin.trace (
            sprintf "move reason=background-async group=%X hwnd=%X source=%X target=%A"
                (int64 this.hwnd) (int64 hwnd) (int64 placementSource) bounds)
#endif
        backgroundMoveGeneration <- backgroundMoveGeneration + 1L
        let ticket = backgroundMoveGeneration
        pendingBackgroundMoves.[hwnd] <- ticket
        // restoreParkedWindows runs immediately after this pass. The queued
        // target replaces the parked location; do not restore the old home.
        parkedBounds <- parkedBounds.Remove hwnd
        let isCurrent() =
            match pendingBackgroundMoves.TryGetValue hwnd with
            | true, current when current = ticket -> true
            | _ -> false
        let valid() =
            isCurrent() && this.windows.contains(hwnd) && this.isSameWindow(hwnd) &&
            desktopShown && not inMoveSize.value && not window.isMinimized && not window.isMaximized && not window.isInMoveSize &&
            not ((VirtualDesktopGroups.Live.shared()).Contains hwnd)
        let completed() =
            if isCurrent() then pendingBackgroundMoves.Remove(hwnd) |> ignore
#if DEBUG
        let mutable counted = false
        let count() =
            if not counted then
                counted <- true
                PerfTrace.count "group.adjustAsync"
#else
        let count() = ()
#endif
        let targetDpi = WinUserApi.GetDpiForWindow(zorderCell.value.head)
        let watch = System.Diagnostics.Stopwatch.StartNew()
        let later delay f =
            ThreadHelper.cancelablePostBack delay (fun () -> this.invokeAsync f) |> ignore
        BackgroundPlacementPolicy.move
            (fun () -> WinUserApi.GetDpiForWindow(hwnd)) targetDpi
            (fun () -> watch.ElapsedMilliseconds) later valid
            (fun () -> sharedPlacementWrites.Remove(hwnd) |> ignore; count(); window.setPositionOnlyAsync bounds.x bounds.y)
            (fun () -> sharedPlacementWrites.Remove(hwnd) |> ignore; count(); window.moveAsync(bounds)) completed

    // Preview reads may resolve a cache miss, but never publish it.
    member private this.snapshotConfiguredInsets(hwnd: IntPtr) =
        if not hasConfiguredInsets then FramelessWindow.zeroInsets
        else
            match configuredInsets.TryGetValue hwnd with
            | true, value -> value
            | _ ->
                try FramelessWindowSettings.insetsForName (this.os.windowFromHwnd(hwnd).pid.exeName)
                with _ -> FramelessWindow.zeroInsets

    // Resolve an executable only once per member, not on every placement.
    member private this.configuredInsets(hwnd: IntPtr) =
        let value = this.snapshotConfiguredInsets(hwnd)
        if hasConfiguredInsets && not (configuredInsets.ContainsKey hwnd) then
            configuredInsets.[hwnd] <- value
        value

    member private this.windowMarginWithInsets(hwnd: IntPtr, bounds: Rect, normalTarget: bool, insets: FramelessWindow.Insets) =
        let dpi = try int (Math.Round(Dpi.scaleForRect bounds * 96.0)) with _ -> 96
        let external = frameMargins.Get(hwnd, dpi)
        if insets = FramelessWindow.zeroInsets then external
        else
            let window = this.os.windowFromHwnd(hwnd)
            // Reads use the window's DPI; writes describe the destination
            // monitor, including a restore while the window is still maximized.
            let windowDpi = int (WinUserApi.GetDpiForWindow(hwnd))
            let insetDpi =
                if normalTarget then
                    let currentMonitorDpi = int (Math.Round(Dpi.scaleForRect window.bounds * 96.0))
                    FramelessWindow.placementDpi windowDpi currentMonitorDpi dpi
                else windowDpi
            let hidden = FramelessWindow.scaledInsets insetDpi (not normalTarget && window.isMaximized) insets
            let hidden = if normalTarget then hidden else FramelessWindow.usableInsets bounds.width bounds.height hidden
            FramelessWindow.combineMargins external hidden

    member private this.windowMargin(hwnd: IntPtr, bounds: Rect, normalTarget: bool) =
        this.windowMarginWithInsets(hwnd, bounds, normalTarget, this.configuredInsets(hwnd))

    member this.snapshotWindowMargin(hwnd: IntPtr, bounds: Rect) =
        this.windowMarginWithInsets(hwnd, bounds, false, this.snapshotConfiguredInsets(hwnd))

    member this.hasWindowMarginSnapshot(hwnd: IntPtr) =
        frameMargins.Get(hwnd, 96) <> (0,0,0,0) ||
        this.snapshotConfiguredInsets(hwnd) <> FramelessWindow.zeroInsets

    member this.getWindowMargin(hwnd: IntPtr, bounds: Rect) =
        this.windowMargin(hwnd, bounds, false)

    // The guard probes and clips at the visible body, not the transparent edge.
    // None preserves the existing native geometry for all zero-margin apps.
    member this.visibleBodyBounds(hwnd: IntPtr) =
        let insets = this.configuredInsets(hwnd)
        if insets = FramelessWindow.zeroInsets then None
        else
            let window = this.os.windowFromHwnd(hwnd)
            let bounds = window.bounds
            let hidden = FramelessWindow.scaledInsets (int (WinUserApi.GetDpiForWindow(hwnd))) window.isMaximized insets
                         |> FramelessWindow.usableInsets bounds.width bounds.height
            let result = WindowFrameMargin.inset hidden
                             { x=bounds.x; y=bounds.y; width=bounds.width; height=bounds.height }
            Some(Rect(Pt(result.x, result.y), Sz(result.width, result.height)))

    // Read the cached margin without refreshing or repositioning members.
    member this.snapshotPlacementMargin(hwnd: IntPtr) : FramePlacement.MarginReader =
        let sample = if this.hasWindowMarginSnapshot(hwnd) then frameMargins.Measurement(hwnd) else WindowFrameMargin.emptySticky
        let insets = this.snapshotConfiguredInsets(hwnd)
        if insets = FramelessWindow.zeroInsets then fun dpi -> WindowFrameMargin.readSticky dpi sample
        else
            let window = this.os.windowFromHwnd(hwnd)
            let windowDpi = int (WinUserApi.GetDpiForWindow(hwnd))
            let monitorDpi = int (Math.Round(Dpi.scaleForRect window.bounds * 96.0))
            // Detached placement works with restored rectangles, even if captured
            // before restoring. Carry an immutable combined reader across groups.
            fun dpi -> FramelessWindow.combineMargins (WindowFrameMargin.readSticky dpi sample)
                           (FramelessWindow.scaledInsets (FramelessWindow.placementDpi windowDpi monitorDpi dpi) false insets)

    member this.capturePlacementMargin(hwnd: IntPtr) : FramePlacement.MarginReader =
        this.refreshWindowMargin(hwnd) |> ignore
        this.configuredInsets(hwnd) |> ignore
        this.snapshotPlacementMargin(hwnd)

    // Normal-frame metrics are sampled before maximization; maximized DWM
    // borders are not a valid measurement of a future restored frame.
    member this.normalMoveMargin(hwnd: IntPtr) =
        let configured = this.snapshotPlacementMargin(hwnd)
        let cached =
            match normalMoveInsets.TryGetValue(hwnd) with
            | true, value -> Some value
            | _ -> None
        let read dpi =
            let margin = configured dpi
            if margin <> (0,0,0,0) then margin
            else
                match cached with
                | Some(sampleDpi, insets) ->
                    let top, left, right, bottom = WindowFrameMargin.scale sampleDpi dpi insets
                    -top, -left, -right, -bottom
                | None -> margin
        read, cached.IsSome

    member this.moveMaximizedToScreen(sourceArea: Rect, targetArea: Rect, targetDisplay: Rect) = this.invokeSync <| fun () ->
        this.beginUserPlacement()
        let front = this.topWindow
        let window = this.os.windowFromHwnd(front)
        if window.isMaximized && not window.isMinimized then
            let members = this.windows.items.list
            // Drain older native writes before moving the source. Pending worker
            // callbacks carry invalidated revisions and cannot publish old bounds.
            followerPlacements.CancelAll()
            pendingBackgroundMoves.Clear()
            sharedPlacementWrites.Clear()
            for hwnd in members do followerPlacements.Synchronous(hwnd, fun () -> ())
            this.capturePlacementMargin(front) |> ignore
            let sourceMargin, sourceMeasured = this.normalMoveMargin(front)
            let original = FramePlacement.restoredBounds window
            let sourceMaximized = window.bounds
            let sourceDpi = max 96 (int (Math.Round(Dpi.scaleForRect sourceArea * 96.0)))
            let targetDpi = max 96 (int (Math.Round(Dpi.scaleForRect targetArea * 96.0)))
            // A window that is already maximized is not re-maximized by
            // SetWindowPlacement, so its bounds after the move still carry the
            // source display's size. Derive the destination maximized rectangle
            // from the target work area and the source overhang instead.
            let finalMaximized =
                let scale v = int (Math.Round(float (max 0 v) * float targetDpi / float sourceDpi))
                let left = scale (sourceArea.x - sourceMaximized.x)
                let top = scale (sourceArea.y - sourceMaximized.y)
                let right = scale ((sourceMaximized.x + sourceMaximized.width) - (sourceArea.x + sourceArea.width))
                let bottom = scale ((sourceMaximized.y + sourceMaximized.height) - (sourceArea.y + sourceArea.height))
                Rect(Pt(targetArea.x - left, targetArea.y - top),
                     Sz(targetArea.width + left + right, targetArea.height + top + bottom))
            let area (r: Rect) = r.x, r.y, r.width, r.height
            let sourceVisible, targetVisible, _ =
                WindowFrameMargin.mapNormalPlacement
                    (area sourceArea) (area targetArea) (sourceMargin sourceDpi) (0,0,0,0)
                    { x=original.x; y=original.y; width=original.width; height=original.height }
            let visible = Rect(Pt(targetVisible.x, targetVisible.y), Sz(targetVisible.width, targetVisible.height))
            let normalFor hwnd =
                let margin, measured = this.normalMoveMargin(hwnd)
                FramePlacement.target hwnd margin visible, measured
            let waitForMoveDpi hwnd initialDpi =
                let perMonitorAware =
                    try
                        WinUserApi.GetAwarenessFromDpiAwarenessContext(WinUserApi.GetWindowDpiAwarenessContext(hwnd)) = 2
                    with _ -> false
                if perMonitorAware && int initialDpi <> targetDpi && this.waitForDpiChange(hwnd, initialDpi, 200) then
                    Thread.Sleep(20)
            maximizedScreenMove <- true
            try
                this.withoutTransitions(front, fun () ->
                    let initialDpi = WinUserApi.GetDpiForWindow(front)
                    window.setPositionOnly targetArea.x targetArea.y
                    waitForMoveDpi front initialDpi
                    // Windows keeps the restore rectangle in its own placement
                    // record; a style-toggled SetWindowPos does not update it,
                    // and every member follows the front window's restore.
                    let normal, _ = normalFor front
                    let placementNormal =
                        if int(window.styleEx) &&& WindowsExtendedStyles.WS_EX_TOOLWINDOW <> 0 then normal
                        else normal.move(targetDisplay.x-targetArea.x, targetDisplay.y-targetArea.y)
                    let targetPlacement =
                        { window.placement with
                            rcNormalPosition=placementNormal
                            ptMaxPosition=Pt(-1,-1)
                            showCmd=ShowWindowCommands.SW_SHOWMAXIMIZED }
                    window.setPlacement targetPlacement |> ignore)
                // Give the computed destination maximization to every member,
                // never the position-only staging rectangle.
#if DEBUG
                WindowFrameMargin.trace (sprintf "maximized-screen-map sourceNormalVisible=%A targetNormalVisible=%A targetWork=%A finalMaximized=%A sourceInsetsMeasured=%b"
                    sourceVisible targetVisible targetArea finalMaximized sourceMeasured)
#endif
                // Chain each member behind the last successful peer in its layer,
                // so an intervening member of the other layer cannot reverse it.
                let ordered =
                    let zorder = zorderCell.value.list |> List.filter (fun hwnd -> List.contains hwnd members)
                    zorder @ (members |> List.filter (fun hwnd -> not (List.contains hwnd zorder)))
                let mutable anchors = Map.ofList [(window.isTopMost, front)]
                for hwnd in ordered do
                    if this.isSameWindow(hwnd) then
                        followerPlacements.Synchronous(hwnd, fun () ->
                            this.withoutTransitions(hwnd, fun () ->
                                let memberWindow = this.os.windowFromHwnd(hwnd)
                                let minimized = memberWindow.isMinimized
                                if not minimized && hwnd <> front then
                                    let initialDpi = WinUserApi.GetDpiForWindow(hwnd)
                                    memberWindow.setPositionOnly targetArea.x targetArea.y
                                    waitForMoveDpi hwnd initialDpi
                                let normal, measured = normalFor hwnd
                                let placementNormal =
                                    if int(memberWindow.styleEx) &&& WindowsExtendedStyles.WS_EX_TOOLWINDOW <> 0 then normal
                                    else normal.move(targetDisplay.x-targetArea.x, targetDisplay.y-targetArea.y)
                                let mutable restoreWritten = true
                                let mutable orderKept = true
                                let applied =
                                    if minimized then
                                        // Keep native minimized bookkeeping; Windows performs the later restore.
                                        let current = memberWindow.placement
                                        memberWindow.setPlacement
                                            { current with
                                                rcNormalPosition=placementNormal
                                                flags=current.flags ||| WindowPlacementFlags.WPF_RESTORETOMAXIMIZED
                                                showCmd=ShowWindowCommands.SW_SHOWMINNOACTIVE }
                                    else
                                        let placed = Win32Helper.SetMaximizedPlacementNoActivate(hwnd, normal.RECT, finalMaximized.RECT)
                                        // The style-toggled write does not update the restore
                                        // rectangle Windows keeps for the window. Any member can be
                                        // the one the user restores, so write it through the
                                        // placement record. SW_SHOWNA keeps the state and focus
                                        // but raises the window, so put it back behind the
                                        // previous member. A hidden member stays hidden.
                                        if placed && hwnd <> front then
                                            let current = memberWindow.placement
                                            let showCmd =
                                                if WinUserApi.IsWindowVisible(hwnd) then ShowWindowCommands.SW_SHOWNA
                                                else ShowWindowCommands.SW_HIDE
                                            restoreWritten <-
                                                memberWindow.setPlacement
                                                    { current with rcNormalPosition=placementNormal; showCmd=showCmd }
                                            let layer = memberWindow.isTopMost
                                            let anchor = MemberZorder.layerAnchor WindowHandleTypes.HWND_TOP layer anchors
                                            let inserted =
                                                match anchor with
                                                | Some peer -> memberWindow.tryInsertAfterPreservingLayer(peer)
                                                | None -> true
                                            anchors <- MemberZorder.recordPlacement layer hwnd inserted anchors
                                            if not inserted then
                                                // Never leave a raised member above the active tab.
                                                orderKept <- false
                                                window.tryInsertAfter(IntPtr.Zero) |> ignore
                                        placed
#if DEBUG
                                WindowFrameMargin.trace (sprintf "maximized-screen-member hwnd=%X normalNative=%A maximizedNative=%A insetsMeasured=%b minimized=%b applied=%b restoreWritten=%b orderKept=%b restoreRecord=%A zoomed=%b"
                                    (int64 hwnd) normal finalMaximized measured minimized applied restoreWritten orderKept
                                    memberWindow.placement.rcNormalPosition (WinUserApi.IsZoomed(hwnd)))
#endif
                                if applied && this.hasWindowMargin(hwnd) then
                                    marginShrunkSizes.set(marginShrunkSizes.value.Add(hwnd, (normal.width, normal.height)))))
#if DEBUG
                WindowFrameMargin.trace (sprintf "maximized-screen-front front=%X foreground=%X" (int64 front) (int64 (WinUserApi.GetForegroundWindow())))
#endif
            finally
                maximizedScreenMove <- false
                this.saveTopWindowPlacement()
                isMaximizedExport.update()
                isFullscreenExport.update()
                updateTabVisibility()
                snapRoomStateEvent.Trigger()

    member this.hasWindowMargin(hwnd: IntPtr) =
        let (top, left, right, bottom) = frameMargins.Get(hwnd, 96)
        top <> 0 || left <> 0 || right <> 0 || bottom <> 0 ||
        this.configuredInsets(hwnd) <> FramelessWindow.zeroInsets

    member private this.publishMarginBase() =
#if DEBUG
        placement.value |> Option.iter (fun (bounds, _) ->
            WindowFrameMargin.publishBase this.hwnd placementSource
                { x=bounds.x; y=bounds.y; width=bounds.width; height=bounds.height })
#else
        ()
#endif

#if DEBUG
    // Read only this group's cells. All native reads and formatting finish before
    // the logger is called; no reader is passed through the logger's gate.
    member this.traceMarginGeometry(reason: string, extra: IntPtr option) =
        try
            let context = try Some(MarginGeometryNative.GetThreadDpiAwarenessContext()) with _ -> None
            let awareness = context |> Option.map WinUserApi.GetAwarenessFromDpiAwarenessContext
            let live = VirtualDesktopGroups.Live.snapshot()
            let header = sprintf "geometry reason=%s group=%X thread=%d context=%A awareness=%A shown=%b current=%A snapTabHeightMargin=%b stripScale=%f tabHeight=%d cachedBase=%A source=%X lastSnapRequest=%A"
                            reason (int64 this.hwnd) Thread.CurrentThread.ManagedThreadId context awareness
                            desktopShown stripView.current this.snapTabHeightMargin this.ts.scale
                            (this.tabAppearanceAt this.ts.scale).tabHeight (placement.value |> Option.map fst)
                            (int64 placementSource) lastSnapGeometry
            let members = this.windows.items.list
            let handles = members @ (extra |> Option.toList |> List.filter (fun h -> not (List.contains h members)))
            let lines = handles |> List.map (fun hwnd ->
                let window = this.os.windowFromHwnd(hwnd)
                let mutable native = RECT()
                let nativeOk = WinUserApi.GetWindowRect(hwnd, &native)
                let raw = if nativeOk then Some native.Rect else None
                let mutable frame = RECT()
                let dwmResult = DwmApi.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &frame, 16)
                let dwm = if dwmResult = 0 then Some frame.Rect else None
                let wp = window.placement
                let arranged = try Some(MarginGeometryNative.IsWindowArranged(hwnd)) with _ -> None
                let desktop = VirtualDesktopGroups.Live.read live hwnd
                let margin = raw |> Option.map (fun r -> this.getWindowMargin(hwnd, r))
                let monitor = Mon.fromHwnd(hwnd) |> Option.map (fun m -> m.displayRect, m.workRect)
                sprintf "geometry-member reason=%s group=%X hwnd=%X existing=%b rectOk=%b raw=%A dwmHr=%d dwm=%A dpi=%d windowContext=%X show=%A normal=%A minimized=%b maximized=%b arranged=%A margin=%A shrunkSize=%A monitor=%A desktop=%A presence=%A cloak=%A"
                    reason (int64 this.hwnd) (int64 hwnd) (List.contains hwnd members) nativeOk raw dwmResult dwm
                    (WinUserApi.GetDpiForWindow(hwnd)) (int64 (WinUserApi.GetWindowDpiAwarenessContext(hwnd)))
                    wp.showCmd wp.rcNormalPosition window.isMinimized window.isMaximized arranged margin
                    (marginShrunkSizes.value |> Map.tryFind hwnd) monitor desktop.desktop desktop.presence window.cloakedValue)
            WindowFrameMargin.trace header
            lines |> List.iter WindowFrameMargin.trace
        with error ->
            WindowFrameMargin.trace (sprintf "geometry-unavailable reason=%s kind=%s" reason (error.GetType().Name))

    member this.traceSnapGeometry(detail: string) =
        lastSnapGeometry <- Some detail
        this.traceMarginGeometry("snap-calculate", None)

    member private this.traceMarginCompensation(name: string, hwnd: IntPtr, before: Rect, after: Rect) =
        WindowFrameMargin.trace (
            sprintf "geometry-compensation name=%s group=%X hwnd=%X before=%A after=%A deltaXYWH=(%d,%d,%d,%d)"
                name (int64 this.hwnd) (int64 hwnd) before after
                (after.x-before.x) (after.y-before.y) (after.width-before.width) (after.height-before.height))
#endif

    member private this.traceMarginPlacement(reason, hwnd) =
#if DEBUG
        WindowFrameMargin.trace (
            sprintf "%s group=%X hwnd=%X margin=%A base=%A source=%X"
                reason (int64 this.hwnd) (int64 hwnd) (frameMargins.Get(hwnd, 96))
                (placement.value |> Option.map fst) (int64 placementSource))
#else
        ()
#endif

    member private this.refreshWindowMargin(hwnd) =
        let before =
            match appliedMargins.TryGetValue hwnd with
            | true, margin -> margin
            | _ -> frameMargins.Measurement(hwnd)
        let window = this.os.windowFromHwnd(hwnd)
        let normal = window.isWindow && not window.isMinimized && not window.isMaximized
        if normal && not maximizedScreenMove then
            let outer = window.bounds
            let mutable frame = RECT()
            if DwmApi.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, &frame, 16) = 0 then
                let top, left, right, bottom =
                    WindowFrameMargin.frameInsets
                        { x=outer.x; y=outer.y; width=outer.width; height=outer.height }
                        { x=frame.Left; y=frame.Top; width=frame.Right-frame.Left; height=frame.Bottom-frame.Top }
                normalMoveInsets.[hwnd] <- max 96 (int (Math.Round(Dpi.scaleForRect outer * 96.0))),
                                          { top=top; left=left; right=right; bottom=bottom }
        let moving = maximizedScreenMove || inMoveSize.value || window.isInMoveSize
        if not moving then
            frameMargins.Refresh(hwnd, fun candidate ->
                // Our strip and guard are owned popups too. Neither is an app frame.
                candidate = this.ts.hwnd || TopEdgeGuardPlacement.isGuard candidate) |> ignore
        let after = frameMargins.Measurement(hwnd)
        if before <> after then
            this.traceMarginPlacement("change", hwnd)
        if WindowFrameMargin.needsReplacement
               (this.windows.contains(hwnd) && placement.value.IsSome) normal moving before after then
            // Frame discovery is not a move. Keep the published group rectangle
            // and correct only this member before any live geometry is adopted.
            let bounds, _ = placement.value.Value
            let wanted = this.applyWindowMarginForWrite(hwnd, bounds)
            pendingBackgroundMoves.Remove(hwnd) |> ignore
            this.traceMarginPlacement("replace-member", hwnd)
            this.recordJoinTarget(hwnd, wanted)
            followerPlacements.Synchronous(hwnd, fun () -> this.applyWindowBoundsWithDpiHandling(hwnd, wanted))
#if DEBUG
            WindowFrameMargin.trace (
                sprintf "replace-result group=%X hwnd=%X wanted=%A actual=%A base=%A source=%X"
                    (int64 this.hwnd) (int64 hwnd) wanted window.bounds bounds (int64 placementSource))
#endif
            marginShrunkSizes.set(marginShrunkSizes.value.Add(hwnd, (wanted.width, wanted.height)))
        // Defer a change seen during a native move or a minimized/maximized state.
        // The first normal reading will still see it as a change.
        if normal && not moving || not (this.windows.contains(hwnd)) then
            appliedMargins.[hwnd] <- after
        before <> after

    // The front member plus one rotating follower per existing upkeep tick
    // discovers late frames without global hooks or scans in painting.
    member this.refreshWindowMargins() = this.withUpdate <| fun () ->
        if not inMoveSize.value && not this.isEmpty then
            let members = this.windows.items.list
            let hwnd = members.[marginPollIndex % members.Length]
            marginPollIndex <- (marginPollIndex + 1) % members.Length
            let targets = if hwnd = this.topWindow then [hwnd] else [this.topWindow; hwnd]
            for target in targets do this.refreshWindowMargin(target) |> ignore

    // Record that margin was applied to a window (for tracking shrunk state)
    member this.recordMarginApplied(hwnd:IntPtr, width:int, height:int) =
        marginShrunkSizes.set(marginShrunkSizes.value.Add(hwnd, (width, height)))

    // Positive margins inset external frames; negative margins expand shadows.
    // Left/Top: +margin, Width/Height: -(left+right)/(top+bottom).
    // A normal destination needs its shadow even before a maximized source restores.
    member this.applyWindowMarginForWrite(hwnd:IntPtr, bounds:Rect) : Rect =
        if this.hasWindowMargin(hwnd) then
            let (top, left, right, bottom) = this.windowMargin(hwnd, bounds, true)
            let result = WindowFrameMargin.inset (top, left, right, bottom)
                             { x=bounds.x; y=bounds.y; width=bounds.width; height=bounds.height }
            Rect(Pt(result.x, result.y), Sz(result.width, result.height))
        else bounds

    // Reverse the signed write margin: include external frames and exclude
    // interior shadows when deriving the group's visible reference rectangle.
    member private this.removeWindowMarginForRead(hwnd:IntPtr, bounds:Rect) : Rect =
        if this.hasWindowMargin(hwnd) then
            let (top, left, right, bottom) = this.getWindowMargin(hwnd, bounds)
            let result = WindowFrameMargin.outset (top, left, right, bottom)
                             { x=bounds.x; y=bounds.y; width=bounds.width; height=bounds.height }
            Rect(Pt(result.x, result.y), Sz(result.width, result.height))
        else bounds

    member private this.adjustWindowPlacement(hwnd) =
        this.adjustWindowPlacementCore(hwnd, None) |> ignore

    member private this.adjustWindowPlacementCore(hwnd, backgroundBounds: Rect option) = PerfTrace.time "group.adjustOne" <| fun () ->
        let canPlace = not maximizedScreenMove && placement.value.IsSome
        // Observe pending work before cleanup; a rejected duplicate leaves its
        // approved DPI wait and final size correction alive.
        let allowed = canPlace &&
                      this.allowJoinFollower(hwnd, defaultArg backgroundBounds (fst placement.value.Value), (snd placement.value.Value).showCmd)
        let keepPending = JoinSelfMove.keepPending canPlace allowed (pendingBackgroundMoves.ContainsKey(hwnd))
        if not keepPending then
            pendingBackgroundMoves.Remove(hwnd) |> ignore
            sharedPlacementWrites.Remove(hwnd) |> ignore
            snapRoomPendingWrites.Remove(hwnd) |> ignore
        let mutable queuedAsync = keepPending
        let window = this.os.windowFromHwnd(hwnd)
        if allowed then
            let bounds,wp = placement.value.Value
            this.traceMarginPlacement("follower-adjust", hwnd)
#if DEBUG
            let sourceState = window.placement.showCmd
            if sourceState <> wp.showCmd then
                InputStallTrace.context
                    (if wp.showCmd = ShowWindowCommands.SW_SHOWMAXIMIZED then InputStallTrace.Kind.Maximize
                     elif wp.showCmd = ShowWindowCommands.SW_SHOWMINIMIZED ||
                          wp.showCmd = ShowWindowCommands.SW_MINIMIZE ||
                          wp.showCmd = ShowWindowCommands.SW_SHOWMINNOACTIVE then InputStallTrace.Kind.Minimize
                     else InputStallTrace.Kind.Restore) hwnd 0.0
#endif
            let sourceNormal = window.placement.showCmd = ShowWindowCommands.SW_SHOWNORMAL
            let useAsync = backgroundBounds.IsSome && desktopShown &&
                            BackgroundPlacementPolicy.useAsync true
                                (hwnd <> this.os.foreground.hwnd && not (this.isTop hwnd))
                                (window.tid <> WinBaseApi.GetCurrentThreadId()) sourceNormal
                                (wp.showCmd = ShowWindowCommands.SW_SHOWNORMAL)
                                ((VirtualDesktopGroups.Live.shared()).Contains hwnd)
            let bounds = if useAsync then backgroundBounds.Value else bounds
            // Skip detected frame margin when target is maximized: bounds already match the work rect.
            let targetMaximized = wp.showCmd = ShowWindowCommands.SW_SHOWMAXIMIZED
            let adjustedBounds =
                if targetMaximized then bounds
                else this.applyWindowMarginForWrite(hwnd, bounds)
            let followerBounds =
                if targetMaximized then maximizedFrameBounds |> Option.defaultValue adjustedBounds
                else adjustedBounds
#if DEBUG
            WindowFrameMargin.trace (
                sprintf "follower-target reason=group-placement group=%X hwnd=%X source=%X base=%A target=%A show=%A"
                    (int64 this.hwnd) (int64 hwnd) (int64 placementSource) bounds followerBounds wp.showCmd)
#endif
            snapRoomBounds.[hwnd] <- followerBounds
            let mutable nativeBounds = followerBounds.RECT
            let source = zorderCell.value.tryHead
            let canPost =
#if DEBUG
                not StallExperiment.syncFollowers &&
#endif
                not (synchronousFollowers.Contains hwnd) && desktopShown && source.IsSome &&
                source.Value <> hwnd && hwnd <> this.os.foreground.hwnd && window.isVisible &&
                not window.isMinimized &&
                (targetMaximized || wp.showCmd = ShowWindowCommands.SW_SHOWNORMAL) &&
                (targetMaximized || window.isMaximized || followerPlacements.HasPending(hwnd)) &&
                not ((VirtualDesktopGroups.Live.shared()).Contains hwnd) &&
                WinUserApi.GetDpiForWindow(hwnd) <> 0u &&
                WinUserApi.GetDpiForWindow(hwnd) = WinUserApi.GetDpiForWindow(source.Value) &&
                WinUserApi.MonitorFromWindow(hwnd, MonitorFlags.MONITOR_DEFAULTTONEAREST) =
                    WinUserApi.MonitorFromRect(&nativeBounds, MonitorFlags.MONITOR_DEFAULTTONEAREST)
            if canPost then
#if DEBUG
                WindowFrameMargin.trace (
                    sprintf "move reason=follower-post group=%X hwnd=%X source=%X target=%A"
                        (int64 this.hwnd) (int64 hwnd) (int64 source.Value) followerBounds)
#endif
                queuedAsync <- true
                snapRoomPendingWrites.Add(hwnd) |> ignore
                followerPlacements.Post(hwnd, source.Value, this.os.windowFromHwnd(source.Value).bounds,
                    targetMaximized, followerBounds, fun revision ->
                        // Do not hold a strip batch across the fallback. As in
                        // queueChildPlacement, publish/flush the live top state
                        // before touching any follower.
                        invoker.asyncInvoke <| fun () ->
#if DEBUG
                            if TabRevertTrace.level = 2 then TabRevertTrace.record "follower-fallback" hwnd (fun () -> sprintf "revision=%d" revision)
#endif
                            if isDestroyed.value.not && desktopShown && inMoveSize.value.not && this.windows.contains(hwnd) &&
                               not (this.isTop hwnd) && hwnd <> this.os.foreground.hwnd &&
                               followerPlacements.IsCurrent(hwnd, revision) then
                                match zorderCell.value.tryHead with
                                | Some top ->
                                    let sourceWindow = this.os.windowFromHwnd(top)
                                    let liveBounds = sourceWindow.bounds
                                    if sourceWindow.isWindow && sourceWindow.isMinimized.not && sourceWindow.isInMoveSize.not &&
                                       liveBounds.width > 0 && liveBounds.height > 0 then
                                        this.withUpdate <| fun () ->
                                            this.saveTopWindowPlacement()
                                            isMaximizedExport.update()
                                            isFullscreenExport.update()
                                            updateTabVisibility()
                                        // One correction per current lane revision.
                                        // Pending posts coalesce in the lane; a newer
                                        // revision invalidates this callback. Forcing
                                        // synchronous placement prevents a retry loop
                                        // even if the source keeps changing.
                                        this.withUpdate <| fun () ->
                                            synchronousFollowers.Add(hwnd) |> ignore
                                            try this.adjustWindowPlacementCore(hwnd, None) |> ignore
                                            finally synchronousFollowers.Remove(hwnd) |> ignore
                                | None -> ()) |> ignore
            else followerPlacements.Synchronous(hwnd, fun () ->
                //if you remove this check, then when you drag a window into an Aero Snapp'ed window
                //the dragged in window will be placed at the restore location for the target, instead of
                //at its snapped location - this is because GetWindowPlacement rcNormal is the restore
                //location for snapped windows
                if  wp.showCmd = ShowWindowCommands.SW_SHOWNORMAL &&
                    window.placement.showCmd = ShowWindowCommands.SW_SHOWNORMAL
                    then
                    if useAsync then
                        queuedAsync <- true
                        this.applyBackgroundWindowBounds(hwnd, adjustedBounds)
                    else
                        this.writeSharedFollowerBounds(hwnd, adjustedBounds, fun () ->
                            this.applyWindowBoundsWithDpiHandling(hwnd, adjustedBounds, preserveSharedWrite=true))
                else
                    if window.isMinimized && not targetMaximized then
                        // Un-minimize and reposition asynchronously so busy apps do
                        // not stall the strip. Keep transitions disabled until the
                        // queued operations have had time to run.
                        queuedAsync <- true
                        snapRoomPendingWrites.Add(hwnd) |> ignore
                        this.disableTransitions(hwnd)
                        let registerEcho = this.windows.contains(hwnd)
                        try
                            if registerEcho then
                                pendingMinMaxEchoes.[(hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)] <- DateTime.Now
#if DEBUG
                                Debug.WriteLine(sprintf "[Issue34] register MINIMIZEEND reason=follower-restore group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                            let started = WinUserApi.ShowWindowAsync(hwnd, ShowWindowCommands.SW_SHOWNOACTIVATE)
                            if not started && registerEcho then
                                pendingMinMaxEchoes.Remove((hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)) |> ignore
#if DEBUG
                                Debug.WriteLine(sprintf "[Issue34] cancel MINIMIZEEND reason=follower-restore-failed group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                            window.moveAsync(adjustedBounds)
                            // Post the sibling directly behind the restore-front window
                            // so it surfaces already below it instead of flickering on
                            // top. Ordered after the show on the target's queue.
                            if restoreFrontHwnd <> IntPtr.Zero && restoreFrontHwnd <> hwnd &&
                               DateTime.Now < restoreFrontUntil && restoreFrontMembers.Contains(hwnd) then
                                window.insertAfterAsyncPreservingLayer(restoreFrontHwnd)
                            ThreadHelper.cancelablePostBack 500 (fun() -> this.enableTransitions(hwnd)) |> ignore
                        with _ ->
                            if registerEcho && pendingMinMaxEchoes.Remove((hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)) then
#if DEBUG
                                Debug.WriteLine(sprintf "[Issue34] cancel MINIMIZEEND reason=follower-restore-exception group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                                ()
                            // No delayed cleanup is guaranteed if posting fails.
                            this.enableTransitions(hwnd)
                            reraise()
                    elif not window.isMinimized &&
                         (targetMaximized || wp.showCmd = ShowWindowCommands.SW_SHOWNORMAL) then
                        // Native show commands raise followers even with transitions
                        // disabled. Apply WS_MAXIMIZE and the final frame/bounds as
                        // one position change, retaining z-order and activation.
                        this.withoutTransitions(hwnd, fun() ->
                            let followerBounds =
                                if targetMaximized then maximizedFrameBounds |> Option.defaultValue adjustedBounds
                                else adjustedBounds
                            if Win32Helper.SetWindowMaximizedNoActivate(hwnd, targetMaximized, followerBounds.RECT,
                                    Win32Helper.PlacementTiming(fun name ms -> PerfTrace.recordTime name ms), null) then
                                // Correct any app/DPI adjustment, or move an already
                                // matching state. This is a no-op when bounds match.
                                this.applyWindowBoundsWithDpiHandling(hwnd, followerBounds)
                            else
                                // A blocked or refused style change must not stop
                                // the follower. Retain the native placement fallback.
                                if targetMaximized then
                                    this.applyWindowBoundsWithDpiHandling(hwnd, adjustedBounds)
                                PerfTrace.time "group.follower.setPlacement" <| fun () -> window.setPlacement(wp) |> ignore)
                    else
                        // Keep native placement for minimized followers; their
                        // restore bookkeeping must still be performed by Windows.
                        let registerEcho = this.windows.contains(hwnd) && window.isMinimized && targetMaximized
                        try
                            if registerEcho then
                                pendingMinMaxEchoes.[(hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)] <- DateTime.Now
#if DEBUG
                                Debug.WriteLine(sprintf "[Issue34] register MINIMIZEEND reason=follower-maximized-restore group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                            this.withoutTransitions(hwnd, fun() ->
                                if targetMaximized then
                                    // Placement alone cannot move a maximized window
                                    // between monitors. Suppress the preparatory move too.
                                    this.applyWindowBoundsWithDpiHandling(hwnd, adjustedBounds)
                                let placed = PerfTrace.time "group.follower.setPlacement" <| fun () -> window.setPlacement(wp)
                                if not placed && registerEcho then
                                    pendingMinMaxEchoes.Remove((hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)) |> ignore
#if DEBUG
                                    Debug.WriteLine(sprintf "[Issue34] cancel MINIMIZEEND reason=follower-maximized-restore-failed group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                                    ())
                        with _ ->
                            if registerEcho && pendingMinMaxEchoes.Remove((hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)) then
#if DEBUG
                                Debug.WriteLine(sprintf "[Issue34] cancel MINIMIZEEND reason=follower-maximized-restore-exception group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                                ()
                            reraise()

            )
            if not queuedAsync then snapRoomBounds.[hwnd] <- window.bounds
            // Track the margin-shrunk size for this window
            if this.hasWindowMargin(hwnd) && not targetMaximized then
                marginShrunkSizes.set(marginShrunkSizes.value.Add(hwnd, (adjustedBounds.width, adjustedBounds.height)))

        queuedAsync

    member this.setTabName(hwnd,name) =
        Services.program.setWindowNameOverride(hwnd, name)
        this.setTabInfo(hwnd)

    member this.isMaximized = isMaximizedExport :> ICellOutput<bool>

    member this.isFullscreen = isFullscreenExport :> ICellOutput<bool>

    member this.isMouseOver = this.ts.isMouseOver

    member this.isDragging = isDraggingExport :> ICellOutput<bool>

    member this.flashTab(tab, flash) =
        flashEvent.Trigger(tab, flash)
        // Raw: a colour is DPI-independent, and reading the raw appearance
        // avoids issuing a monitor DPI query for it.
        this.ts.setTabBgColor(tab, if flash then Some(this.tabAppearanceRaw.tabFlashTabColor) else None)
        
    member this.shellEvents(hwnd, evt) = this.invokeAsync <| fun() -> PerfTrace.timeNamed (fun () -> sprintf "group.shell.%O" evt) <| fun () ->
        Cell.beginUpdate()
        match evt with
        | ShellEvent.HSHELL_FLASH ->
            if this.windows.contains(hwnd) then
                let suppressed = DateTime.Now < suppressFlashUntil
                if suppressed then
                    // The flash was caused by the group's own minimize/restore
                    // (activation denied for a background window). The OS keeps
                    // re-flashing until the window is activated, so cancel the
                    // flash state at the source — this also stops the taskbar
                    // button blinking.
                    Win32Helper.FlashWindow(hwnd, FlashWindowExFlags.FLASHW_STOP, 0)
                //don't flash if its only a single window in the group
                elif this.windows.count > 1 then
                    this.flashTab(Tab(hwnd), true)
        | ShellEvent.HSHELL_REDRAW ->
            if this.windows.contains(hwnd) then
                this.flashTab(Tab(hwnd), false)
        | ShellEvent.HSHELL_WINDOWACTIVATED 
        | ShellEvent.HSHELL_RUDEAPPACTIVATED ->
            if this.windows.contains(hwnd) then
#if DEBUG
                this.saveZorder("shellEvents")
#else
                this.saveZorder()
#endif
        | _ -> ()
        Cell.endUpdate()
        

    // ----- Lock window position: MOVESIZESTART fallback -----
    //
    // CaptionDragPlugin swallows a press on a managed window's caption, so no
    // move loop starts (level 1). A loop that starts anyway came from a press
    // the hook let through - a custom title bar answering HTCLIENT, a child
    // window, a hit test that timed out, an app starting the loop itself - and
    // here the window is put back on every rectangle change for as long as the
    // loop runs (level 2). The decisions are in CaptionDragFallback.
    //
    // Scope:
    //  - Only a loop the hook saw the press for. Keyboard move/size
    //    (Alt+Space) and touch/pen drags that bypass the mouse hook are not
    //    locked; neither is a window that enters a loop before WindowTabs
    //    watches it (a Chrome tab torn off into a new window).
    //  - A maximized window's drag-to-restore is not undone here (undoing it
    //    means maximizing again, not moving back). The hook blocks it for
    //    standard captions; for custom ones it passes.
    //  - Moves that never enter a loop - the tab strip's drag and drop, its
    //    Move/Snap menu commands, workspace restore, Win+arrow, siblings
    //    following the top window - never arm anything.

    member private this.fallbackNowMs = Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency

    member private this.fallbackBoxOf (r: Rect) = CaptionDragFallback.box r.x r.y r.width r.height

    // Called from the WinEventProc of EVENT_SYSTEM_MOVESIZESTART, before the
    // event is queued: the held-button test must see the button as it is
    // when the loop starts. It sends no message to the window, so the
    // callback cannot be re-entered while it waits. The result travels with
    // the queued event. Costs one field read while the setting is off.
    member private this.captureCaptionDragFallback(hwnd: IntPtr) =
        if not captionDragEnabled || not (this.isTop hwnd) then None
        else
            match CaptionDragTargets.currentPress() with
            | Some press when press.hwnd = hwnd ->
                let window = this.os.windowFromHwnd(hwnd)
                if not window.isWindow || window.isMinimized || window.isMaximized then None
                else
                    let held = Win32Helper.IsKeyPressed(VirtualKeyCodes.VK_LBUTTON)
                    let current = this.fallbackBoxOf window.bounds
                    if not (CaptionDragFallback.pressApplies held (Environment.TickCount - press.tick) press.bounds current) then None
                    else
                        let band = CaptionDragFallback.edgeBand (int (WinUserApi.GetDpiForWindow(hwnd)))
                        Some(press, CaptionDragFallback.grabOfPress press.rootHit press.bounds press.x press.y band)
            | _ -> None

    member private this.endCaptionDragFallback(reason: string) =
        if fallbackSession.IsSome && fallbackCorrections > 0 then
            Debug.WriteLine(sprintf "[CaptionDrag] fallback ended hwnd=%X corrections=%d (%s)" (int64 fallbackHwnd) fallbackCorrections reason)
        fallbackSession <- None
        fallbackCorrections <- 0

    // Queued START handler. A new loop always replaces a session that is
    // still settling from the previous one.
    member private this.beginCaptionDragFallback(hwnd: IntPtr, armed: (CaptionDragTargets.Press * CaptionDragFallback.Grab) option) =
        this.endCaptionDragFallback "new loop"
        match armed with
        | Some(press, grab) when captionDragEnabled ->
            match CaptionDragFallback.start grab press.bounds with
            | Some(session) ->
                fallbackSession <- Some(session)
                fallbackHwnd <- hwnd
                fallbackPressSequence <- press.sequence
                Debug.WriteLine(sprintf "[CaptionDrag] fallback armed hwnd=%X grab=%A rootHit=%A" (int64 hwnd) grab press.rootHit)
            | None -> ()
        | _ -> ()

    member private this.finishCaptionDragFallback() =
        match fallbackSession with
        | Some(session) ->
            match CaptionDragFallback.finish this.fallbackNowMs session with
            | Some(settling) -> fallbackSession <- Some(settling)
            | None -> this.endCaptionDragFallback "loop ended"
        | None -> ()

    member private this.isCaptionDragFallbackArmedFor(hwnd: IntPtr) =
        fallbackSession.IsSome && fallbackHwnd = hwnd

    // Observe the armed window once and put it back if the drag moved it.
    // Runs for its LOCATIONCHANGEs (see addWindow) and once more at
    // MOVESIZEEND, always before the placement the tab strip and the sibling
    // windows follow is saved.
    member private this.enforceCaptionDragFallback(hwnd: IntPtr) =
        match fallbackSession with
        | Some(session) when fallbackHwnd = hwnd ->
            if not captionDragEnabled || not (this.windows.contains hwnd) || not (this.isTop hwnd) then
                this.endCaptionDragFallback "window left the top of the group"
            else
                let window = this.os.windowFromHwnd(hwnd)
                let isNormal = window.isWindow && not window.isMinimized && not window.isMaximized
                let newerPress = CaptionDragTargets.pressSequence() <> fallbackPressSequence
                let next, correction =
                    CaptionDragFallback.observe this.fallbackNowMs isNormal newerPress session (this.fallbackBoxOf window.bounds)
                if correction <> CaptionDragFallback.NoCorrection then
                    if fallbackCorrections = 0 then
                        let count = CaptionDragTargets.noteFallback()
                        Debug.WriteLine(sprintf "[CaptionDrag] fallback engaged #%d hwnd=%X grab=%A" count (int64 hwnd) session.grab)
                    fallbackCorrections <- fallbackCorrections + 1
                match next with
                | Some(s) -> fallbackSession <- Some(s)
                | None -> this.endCaptionDragFallback "observed the end"
                // Synchronous, like every other placement call here: the
                // window's thread is pumping inside its move loop. The move it
                // causes comes back as a LOCATIONCHANGE that matches the anchor.
                match correction with
                | CaptionDragFallback.NoCorrection -> ()
                | CaptionDragFallback.RestorePosition(x, y) ->
                    sharedPlacementWrites.Remove(hwnd) |> ignore
                    window.setPositionOnly x y
                | CaptionDragFallback.RestoreBounds(b) ->
                    sharedPlacementWrites.Remove(hwnd) |> ignore
                    window.move(Rect(Pt(b.x, b.y), Sz(b.width, b.height)))
        | Some(_) ->
            // Another window of the group changed. If the armed one is no
            // longer on top (a tab switch mid-drag), nothing is left to hold.
            if not (this.isTop fallbackHwnd) then this.endCaptionDragFallback "tab switched"
        | None -> ()

    /// Publish accepted tool-button placement before measuring the moved button.
    member this.refreshToolSnapPlacement() = this.withUpdate <| fun () ->
        this.beginUserPlacement()
        this.saveTopWindowPlacement()
        this.queueChildPlacement()

    member this.beginUserPlacement() = joinPlacements.Remove(this.topWindow) |> ignore

    member this.recordInternalSnapGeometry(hwnd) =
        snapRoomPendingWrites.Remove(hwnd) |> ignore
        if this.windows.contains(hwnd) then
            snapRoomBounds.[hwnd] <- this.os.windowFromHwnd(hwnd).bounds

    member this.resetExternalSnapGeometry(refreshBounds: bool) =
        snapRoomPendingWrites.Clear()
        if refreshBounds then
            this.windows.items.iter this.recordInternalSnapGeometry

    // Queued writes can be constrained by the target application. Read accepted
    // bounds on location notices and at consumption, never merely on activation.
    member private this.refreshInternalSnapGeometry(hwnd) =
        if snapRoomPendingWrites.Contains(hwnd) && this.windows.contains(hwnd) then
            let window = this.os.windowFromHwnd(hwnd)
            let moving = inMoveSize.value || window.isInMoveSize
            let arranged = Win32Helper.WindowArrangedState(hwnd)
            if moving || arranged = 1 then snapRoomPendingWrites.Remove(hwnd) |> ignore
            elif TabEdgeLayout.acceptInternalSnapGeometry true
                    (window.isWindow && not window.isMinimized && not window.isMaximized) moving arranged then
                snapRoomBounds.[hwnd] <- window.bounds

    // Seeded on attachment and refreshed by our placement writes. Consuming a
    // settled sample also prevents duplicate notifications from becoming snaps.
    member this.consumeExternalSnapGeometry(hwnd, bounds: Rect) =
        this.refreshInternalSnapGeometry(hwnd)
        snapRoomPendingWrites.Remove(hwnd) |> ignore
        let box (r: Rect) = r.x, r.y, r.width, r.height
        let previous =
            match snapRoomBounds.TryGetValue hwnd with
            | true, value -> Some(box value)
            | _ -> None
        snapRoomBounds.[hwnd] <- bounds
        not (this.observeJoinPosition(hwnd)) && TabEdgeLayout.externalSnapGeometryChanged previous (box bounds)

    member this.snapRoomChanged = snapRoomEvent.Publish
    member this.snapRoomStateChanged = snapRoomStateEvent.Publish
    // A state-only wake may arrive without the location event that normally
    // refreshes this cache. Do this only for a deferred candidate.
    member this.refreshSnapRoomState() = isFullscreenExport.update()
    member this.canApplySnapRoom = desktopShown && not isDestroyed.value && not maximizedScreenMove
    member this.adoptSnapRoomPlacement() = this.withUpdate <| fun () ->
        // Release normal, visible followers at their current accepted bounds
        // before the queued move. Their subsequent normal move updates their
        // restore rectangle; minimized/hidden/maximized members are untouched.
        let released =
            if this.snapTabHeightMargin && this.canApplySnapRoom then
                this.windows.items.list |> List.filter (fun hwnd ->
                    hwnd <> this.topWindow && this.isSameWindow(hwnd) && not (OS().windowFromHwnd(hwnd).isCloaked) &&
#if DEBUG
                    (if TabRevertTrace.level = 2 then TabRevertTrace.record "ReleaseWindowArrangement" hwnd (fun () -> "")
                     Win32Helper.ReleaseWindowArrangement(hwnd)))
#else
                    Win32Helper.ReleaseWindowArrangement(hwnd))
#endif
            else []
        this.saveTopWindowPlacement()
        this.queueChildPlacement()
        released

    member this.onEnterMoveSize() =
        this.beginUserPlacement()
        snapRoomEvent.Trigger(true)
        inMoveSizeSnapshot <- true
        inMoveSize.set(true)
        updateTabVisibility()
        this.hideChildWindows()
        this.saveTopWindowPlacement()
        this.updateIsVisible()

    member this.onExitMoveSize() =
        // However the loop ended - MOVESIZEEND, or CASE 777 where the window
        // leaves the group inside it - the fallback settles or goes.
        this.finishCaptionDragFallback()
        inMoveSizeSnapshot <- false
        inMoveSize.set(false)
        this.saveTopWindowPlacement()
        this.adjustChildWindows()
        this.restoreParkedWindows()
        this.makeTopWindowForeground()
        this.updateIsVisible()
        updateTabVisibility()
        snapRoomEvent.Trigger(false)

    // Thread-safe version for cross-thread reads (reads from volatile snapshot)
    member this.isInMoveSizeThreadSafe = inMoveSizeSnapshot

    member this.shouldShowTabs = shouldShowTabStrip()

    // ----- A group of another virtual desktop -----
    //
    // Its windows that live on that desktop are not in anyone's hands right
    // now, and nothing they do may reach the desktop being looked at. Its
    // windows shown on all desktops are, and what is done to them here is
    // done to them in this group as well - a move, a maximize, a minimize or
    // a restore - so that the group is found as it should be when its desktop
    // is looked at again, and switching desktops never has to move anything.
    // Nothing here activates a window or touches the z-order: that would
    // switch the desktop.
    member private this.backgroundEvent(hwnd, evt) =
        let isSharedMember =
            this.windows.contains(hwnd) &&
            VirtualDesktopGroups.adoptsMoveOf false ((VirtualDesktopGroups.Live.shared()).Contains hwnd) false
        match evt with
        | WinEvent.EVENT_OBJECT_NAMECHANGE ->
            if this.windows.contains(hwnd) then TaskbarAppId.nameChanged hwnd
            TitleTrace.log (fun () -> sprintf "namechange(background) hwnd=%X member=%b" (hwnd.ToInt64()) (this.windows.contains(hwnd)))
            if this.windows.contains(hwnd) then this.setTabInfo hwnd
        | WinEvent.EVENT_SYSTEM_FOREGROUND ->
            this.foreground <- hwnd
        | WinEvent.EVENT_OBJECT_LOCATIONCHANGE
        | WinEvent.EVENT_SYSTEM_MOVESIZEEND when isSharedMember ->
            this.followSharedWindow(hwnd)
        | WinEvent.EVENT_SYSTEM_MINIMIZESTART when isSharedMember ->
            if this.consumeMinMaxEcho(hwnd, evt) then this.updateIsVisible()
            else this.followSharedMinimize(hwnd)
        | WinEvent.EVENT_SYSTEM_MINIMIZEEND when isSharedMember ->
            this.followSharedRestore(hwnd)
        | _ -> ()

    /// Takes the rectangle a member was given somewhere else as the group's,
    /// and puts the other members there - as the group would if the member
    /// had been dragged while in front. Not while it is being dragged (the
    /// end of the drag brings it here once), not minimized, not parked off
    /// every monitor (a group parks its other windows there while its front
    /// window is dragged).
    member private this.followSharedWindow(hwnd) =
        this.refreshWindowMargin(hwnd) |> ignore
        let window = this.os.windowFromHwnd(hwnd)
        if not maximizedScreenMove && window.isWindow && not window.isMinimized && not window.isInMoveSize &&
           this.isSameWindow(hwnd) then
            let live = window.bounds
            if live.width > 0 && live.height > 0 && this.os.isOnScreen(live) then
                let bounds =
                    if window.isMaximized then
                        match Mon.fromHwnd(hwnd) with
                        | Some(mon) -> mon.workRect.move(-1,-1)
                        | None -> live
                    else live
                let adjusted =
                    if this.hasWindowMargin(hwnd) && not window.isMaximized then this.removeWindowMarginForRead(hwnd, bounds)
                    else bounds
                let observedBounds = adjusted
                let adjusted = this.joinBaseBounds(hwnd, observedBounds)
                let wp = window.placement
                let wp =
                    match placement.value with
                    | Some(_, previous) when adjusted.location <> observedBounds.location ->
                        { wp with rcNormalPosition = Rect(previous.rcNormalPosition.location, wp.rcNormalPosition.size) }
                    | _ -> wp
                let expected =
                    match sharedPlacementWrites.TryGetValue hwnd with
                    | true, value -> Some value
                    | _ -> None
                let echo = VirtualDesktopGroups.placementEcho expected (live, wp.showCmd)
                if echo.IsNone then sharedPlacementWrites.Remove(hwnd) |> ignore
                let unchanged =
                    match placement.value with
                    | Some(r, p) -> r = adjusted && p.showCmd = wp.showCmd
                    | None -> false
                if not unchanged && echo.IsNone then
                    VirtualDesktopTrace.log (fun () ->
                        sprintf "group=%X follows %X to %d,%d %dx%d (shown=%b)"
                            (this.hwnd.ToInt64()) (hwnd.ToInt64())
                            adjusted.x adjusted.y adjusted.width adjusted.height desktopShown)
                    maximizedFrameBounds <- if window.isMaximized then Some live else None
                    placementSource <- hwnd
                    placement.set(Some(adjusted, wp))
                    this.publishMarginBase()
                    this.traceMarginPlacement("shared-adopt", hwnd)
                    // Checked just before each is moved: a handle Windows has
                    // given to another window since it joined is left alone.
                    zorderCell.value
                        .where((<>) hwnd)
                        .where(isMinimized >> not)
                        .iter(fun other ->
                            if this.isSameWindow(other) then this.adjustWindowPlacement(other)
                            else
                                VirtualDesktopTrace.log (fun () ->
                                    sprintf "group=%X does not move %X: no longer the window that joined"
                                        (this.hwnd.ToInt64()) (other.ToInt64())))

    member private this.identityOf(hwnd: IntPtr) : VirtualDesktopGroups.Identity option =
        try
            let tid = Win32Helper.GetWindowThreadId(hwnd)
            let pid = Win32Helper.GetWindowProcessId(hwnd)
            if tid = 0 || pid = 0 then None
            else
                let exe = try this.os.windowFromHwnd(hwnd).pid.processPath with _ -> ""
                Some { VirtualDesktopGroups.Identity.pid = pid
                       VirtualDesktopGroups.Identity.tid = tid
                       VirtualDesktopGroups.Identity.exe = exe }
        with _ -> None

    member private this.isSameWindow(hwnd: IntPtr) =
        let joined =
            match memberIdentities.TryGetValue(hwnd) with
            | true, identity -> identity
            | _ -> None
        joined.IsNone || VirtualDesktopGroups.sameWindow joined (this.identityOf hwnd)

    member private this.followSharedMinimize(hwnd) =
        stripGroupMinimized <- true
        if taskbarOrderMode = "active" then this.requestTaskbarOrder(hwnd, true, "front")
        suppressFlashUntil <- DateTime.Now.AddSeconds(3.0)
        zorderCell.value.where((<>) hwnd).reverse.iter <| fun other ->
            if this.os.windowFromHwnd(other).isMinimized.not && this.isSameWindow(other) then
                pendingMinMaxEchoes.[(other, WinEvent.EVENT_SYSTEM_MINIMIZESTART)] <- DateTime.Now
                this.showWindowAsyncNoAnimation(other, ShowWindowCommands.SW_SHOWMINNOACTIVE)
        this.updateIsVisible()

    member private this.followSharedRestore(hwnd) =
        stripGroupMinimized <- false
        if taskbarOrderMode = "active" then this.requestTaskbarOrder(hwnd, false, "front")
        suppressFlashUntil <- DateTime.Now.AddSeconds(3.0)
        zorderCell.value.where((<>) hwnd).iter <| fun other ->
            if this.os.windowFromHwnd(other).isMinimized && this.isSameWindow(other) then
                pendingMinMaxEchoes.[(other, WinEvent.EVENT_SYSTEM_MINIMIZEEND)] <- DateTime.Now
#if DEBUG
                Debug.WriteLine(sprintf "[Issue34] register MINIMIZEEND reason=shared-restore group=%X hwnd=%X" (int64 this.hwnd) (int64 other))
#endif
                try
                    this.showWindowNoAnimation(other, ShowWindowCommands.SW_SHOWNOACTIVATE)
                with _ ->
                    if pendingMinMaxEchoes.Remove((other, WinEvent.EVENT_SYSTEM_MINIMIZEEND)) then
#if DEBUG
                        Debug.WriteLine(sprintf "[Issue34] cancel MINIMIZEEND reason=shared-restore-exception group=%X hwnd=%X" (int64 this.hwnd) (int64 other))
#endif
                        ()
                    reraise()
        this.updateIsVisible()
        this.followSharedWindow(hwnd)

    member this.main(hwnd, evt) =
        let fallbackPress =
            if evt = WinEvent.EVENT_SYSTEM_MOVESIZESTART then this.captureCaptionDragFallback(hwnd) else None
        this.dispatchEvent(hwnd, evt, fallbackPress)

    member private this.dispatchEvent(hwnd, evt, fallbackPress) = this.invokeAsync <| fun() -> this.ts.withContentSource(PerfTrace.label (fun () -> string evt), fun () -> this.dispatchStripEvent(hwnd, evt, fallbackPress))

    member private this.dispatchStripEvent(hwnd, evt, fallbackPress) = this.withUpdate <| fun() -> PerfTrace.timeNamed (fun () -> sprintf "group.%O" evt) <| fun () ->
#if DEBUG
        if evt = WinEvent.EVENT_SYSTEM_FOREGROUND then
            if TabRevertTrace.level > 0 then
                TabRevertTrace.recordGroup this "foreground-group" hwnd (fun () -> sprintf "group=%X" ((this.hwnd: IntPtr).ToInt64()))
#endif
#if DEBUG
        if evt = WinEvent.EVENT_SYSTEM_MOVESIZESTART then this.cancelTabActivationRetry("move-start")
#else
        if evt = WinEvent.EVENT_SYSTEM_MOVESIZESTART then this.cancelTabActivationRetry()
#endif
        this.checkTabActivationRetry()
        if evt = WinEvent.EVENT_SYSTEM_MOVESIZESTART then
            joinPlacements.Remove(hwnd) |> ignore
            snapRoomPendingWrites.Remove(hwnd) |> ignore
        elif evt = WinEvent.EVENT_OBJECT_LOCATIONCHANGE then
            this.refreshInternalSnapGeometry(hwnd)
        // A non-shared observation invalidates the old shared write even if
        // this event will not reach followSharedWindow.
        if evt = WinEvent.EVENT_OBJECT_LOCATIONCHANGE && sharedPlacementWrites.ContainsKey(hwnd) &&
           not ((VirtualDesktopGroups.Live.shared()).Contains hwnd) then
            sharedPlacementWrites.Remove(hwnd) |> ignore
        // Explicit interaction and show-state transitions end an old move echo.
        if evt = WinEvent.EVENT_SYSTEM_MOVESIZESTART ||
           evt = WinEvent.EVENT_SYSTEM_MINIMIZESTART || evt = WinEvent.EVENT_SYSTEM_MINIMIZEEND then
            joinPlacements.Remove(hwnd) |> ignore
            sharedPlacementWrites.Remove(hwnd) |> ignore
        if evt = WinEvent.EVENT_SYSTEM_MINIMIZEEND && this.windows.contains(hwnd) then
            stripGroupMinimized <- false
        let foregroundInvolvesGroup =
            VirtualDesktopGroups.stripForegroundInvolves (Set.ofList this.windows.items.list) this.foreground hwnd
        // An unrelated activation must not resample this group's native order.
        // Membership transitions still update activity, visibility and guard placement.
        if (evt = WinEvent.EVENT_SYSTEM_FOREGROUND && foregroundInvolvesGroup) ||
           (evt <> WinEvent.EVENT_SYSTEM_FOREGROUND && this.windows.contains(hwnd)) then
            let reason =
                if evt = WinEvent.EVENT_OBJECT_SHOW then "member-show"
                elif evt = WinEvent.EVENT_OBJECT_REORDER then "member-reorder"
                else PerfTrace.label (fun () -> string evt)
            this.refreshStripState(reason)
        if this.windows.contains(hwnd) &&
           (evt = WinEvent.EVENT_OBJECT_LOCATIONCHANGE || evt = WinEvent.EVENT_OBJECT_SHOW ||
            evt = WinEvent.EVENT_SYSTEM_MOVESIZEEND || evt = WinEvent.EVENT_SYSTEM_MINIMIZEEND ||
            evt = WinEvent.EVENT_SYSTEM_FOREGROUND) &&
           (not inMoveSize.value || evt = WinEvent.EVENT_SYSTEM_MOVESIZEEND) then
            this.refreshWindowMargin(hwnd) |> ignore
        if not desktopShown then this.backgroundEvent(hwnd, evt) else
        match evt with
        | WinEvent.EVENT_SYSTEM_MINIMIZESTART ->
#if DEBUG
            InputStallTrace.context InputStallTrace.Kind.Minimize hwnd 0.0
#endif
            if this.windows.contains(hwnd) then
                // Queued followers may finish after the initial visibility check.
                // Consume the echo without starting another batch, but refresh visibility.
                if this.consumeMinMaxEcho(hwnd, evt) then this.updateIsVisible() else
                let needsMinimized = zorderCell.value.any <| fun hwnd ->
                    this.os.windowFromHwnd(hwnd).isMinimized.not
                suppressFlashUntil <- DateTime.Now.AddSeconds(3.0)
                if needsMinimized then
                    this.minimizeAll()
                    // Every minimize is already posted. This orders handles only;
                    // it does not require the followers to be minimized yet.
                    this.os.setZorder(zorderCell.value.moveToEnd((=)hwnd))
                if taskbarOrderMode = "active" then this.requestTaskbarOrder(hwnd, true, "front")
                this.updateIsVisible()
        //this happens when a window is restored from minimize
        | WinEvent.EVENT_SYSTEM_MINIMIZEEND ->
            if this.windows.contains(hwnd) then
                stripGroupMinimized <- false
                let isEcho = this.consumeMinMaxEcho(hwnd, evt)
#if DEBUG
                Debug.WriteLine(sprintf "[Issue34] MINIMIZEEND group=%X hwnd=%X echo=%b" (int64 this.hwnd) (int64 hwnd) isEcho)
#endif
                if not isEcho then
                    if taskbarOrderMode = "active" then this.requestTaskbarOrder(hwnd, false, "front")
                    let needsRestore = zorderCell.value.any <| fun hwnd ->
                        this.os.windowFromHwnd(hwnd).isMinimized
                    suppressFlashUntil <- DateTime.Now.AddSeconds(3.0)
#if DEBUG
                    Debug.WriteLine(sprintf "[Issue34] MINIMIZEEND user-restore group=%X hwnd=%X restoreAll-and-bringRestoredToFront=%b" (int64 this.hwnd) (int64 hwnd) needsRestore)
#endif
                    if needsRestore then
                        this.restoreAll()
                        // Put the window the user restored in FRONT of the group:
                        // setZorder places the list head topmost, and the siblings
                        // were restored without activation, so they must stay
                        // behind it. (moveToEnd pushed the restored window to the
                        // BOTTOM of the group instead.)
                        this.bringRestoredToFront(hwnd)
                this.updateIsVisible()
                //foreground status may have changed
                this.foreground <- this.os.foreground.hwnd
                // A sibling just surfaced from its async un-minimize — push the
                // user-restored window back to the front so it never flickers
                // behind (the surfacing cascade IS this event stream).
                this.reassertRestoreFront()
        | WinEvent.EVENT_OBJECT_REORDER ->
#if DEBUG
            this.saveZorder("member-reorder")
#else
            this.saveZorder()
#endif
            this.repairStripZorder("member-reorder")
        | WinEvent.EVENT_OBJECT_NAMECHANGE ->
            if this.windows.contains(hwnd) then TaskbarAppId.nameChanged hwnd
            TitleTrace.log (fun () -> sprintf "namechange hwnd=%X member=%b inMoveSize=%b" (hwnd.ToInt64()) (this.windows.contains(hwnd)) inMoveSize.value)
            if  this.windows.contains(hwnd) &&
                //some windows (e.g. chrome on GoogleAnalitics page) fire namechange constantly as they are resized
                inMoveSize.value.not 
                then
                this.setTabInfo hwnd
        | WinEvent.EVENT_SYSTEM_MOVESIZESTART ->
            if this.isTop(hwnd) then
                this.beginCaptionDragFallback(hwnd, fallbackPress)
                this.onEnterMoveSize()

        | WinEvent.EVENT_SYSTEM_MOVESIZEEND ->
            if this.isTop(hwnd) then
                // Last correction inside the loop, before onExitMoveSize saves
                // the placement the siblings follow.
                this.enforceCaptionDragFallback(hwnd)
                this.onExitMoveSize()

        //this is here to detect transitions between maximized and
        //restored (both directions). MOVESIZE does not get triggered in this case
        //however, we need to be careful because some apps (Skype.exe) will trigger this
        //event when they loose focus, we don't want to automatically give them focus in this case
        //so make sure that the window HAD focus before reapplying it
        | WinEvent.EVENT_OBJECT_LOCATIONCHANGE ->
            if this.isTop(hwnd) then
                // Before either branch saves the placement. Outside the loop
                // this is the settle time after MOVESIZEEND.
                this.enforceCaptionDragFallback(hwnd)
                if inMoveSize.value then
                    // During move/size, update tab position to follow the window
                    this.saveTopWindowPlacement()
                else
                    //you can miss EVENT_SYSTEM_MOVESIZESTART events
                    //when a window is created and is immediatly in move size, we subscribe
                    //to the event too late (Chrome tab dragging is prime example)
                    //could be solved by subscribing only once for MOVESIZESTART gobally for all hwnds
                    //but instead, to keep it simple, we just check on all location changes if its in move size
                    let window = this.os.windowFromHwnd(hwnd)
                    if window.isInMoveSize then
                        this.onEnterMoveSize()
                    else
                        this.saveTopWindowPlacement()
                        isMaximizedExport.update()
                        isFullscreenExport.update()
                        updateTabVisibility()
                        this.queueChildPlacement()
                        snapRoomEvent.Trigger(false)
            // A window of this group that is shown on all desktops, moved by
            // something other than this group - its group on another desktop
            // following a move made there. Same as if it had been dragged
            // here (VirtualDesktopGroups.adoptsMoveOf).
            elif this.windows.contains(hwnd) && inMoveSize.value.not &&
                 VirtualDesktopGroups.adoptsMoveOf true ((VirtualDesktopGroups.Live.shared()).Contains hwnd) false then
                this.followSharedWindow(hwnd)
        | WinEvent.EVENT_SYSTEM_FOREGROUND ->
            this.foreground <- hwnd
#if DEBUG
            if foregroundInvolvesGroup then this.saveZorder("foreground")
#else
            if foregroundInvolvesGroup then this.saveZorder()
#endif
            this.repairStripZorder("foreground")
            // Update visibility for all groups when foreground changes
            // This is critical for detecting virtual desktop switches where windows become cloaked
            this.updateIsVisible()
            // Update fullscreen state and visibility when foreground changes
            if this.windows.contains(hwnd) then
                isFullscreenExport.update()
                updateTabVisibility()
        | _ -> ()
        // Wake only a deferred candidate, using existing state notifications.
        // No periodic strip-maintenance path sends this event.
        if this.windows.contains(hwnd) &&
           (evt = WinEvent.EVENT_SYSTEM_MINIMIZEEND || evt = WinEvent.EVENT_OBJECT_SHOW ||
            evt = WinEvent.EVENT_SYSTEM_FOREGROUND || evt = WinEvent.EVENT_SYSTEM_MOVESIZEEND) then
            snapRoomStateEvent.Trigger()
      
    /// The active strip, or the first allowed edge for an empty group.
    member this.joinEdge =
        let arrival =
            match zorderCell.value.tryHead with
            | Some(active) when this.ts.tabs.contains(Tab(active)) -> TabEdges.Joins(Some(this.ts.edgeOf(Tab(active))))
            | _ -> TabEdges.StartsGroup
        TabEdges.edgeFor this.ts.allowedEdges arrival |> Option.defaultValue TabEdges.Edge.Top

    member this.addWindow(hwnd, withDelay, ?alignment: TabAlign, ?pinned: bool, ?after: IntPtr,
                          ?restoreOrder: TabOrder.Placed list -> IntPtr list, ?edge: TabEdges.Edge,
                          ?replaceHiddenSelection: bool) =
        let isArrival = not (this.windows.contains(hwnd))
        let replaceHiddenSelection = defaultArg replaceHiddenSelection false
        // Read before the add: what the user had in front decides whether the
        // arrival may take it.
        let frontHeld =
            replaceHiddenSelection &&
            (match hiddenReplacement with
             | Some entry ->
                 HiddenReplacement.frontHeld (WinUserApi.GetForegroundWindow()) entry.neighbor hwnd
                     (this.os.windowFromHwnd(entry.neighbor).isMinimized)
             | None -> false)
        this.addWindowPlaced(hwnd, withDelay, true, ?alignment=alignment, ?pinned=pinned,
                             ?after=after, ?restoreOrder=restoreOrder, ?edge=edge)
        if replaceHiddenSelection && isArrival && this.windows.contains(hwnd) then
            let window = this.os.windowFromHwnd(hwnd)
            let skipActivation =
                Services.program.isShuttingDown || Services.program.isDisabled ||
                window.isCloaked || not desktopShown
            let activate =
                HiddenReplacement.shouldActivate stripClock.ElapsedMilliseconds this.topWindow
                    window.pid.pid window.isWindow window.isVisible skipActivation frontHeld hiddenReplacement
            let pendingBefore = hiddenReplacement
            DragTrace.log (fun () ->
                sprintf "hidden-replacement arrival group=%X hwnd=%X pending=%b activate=%b visible=%b skip=%b frontHeld=%b"
                    (this.hwnd.ToInt64()) (hwnd.ToInt64()) pendingBefore.IsSome activate window.isVisible skipActivation frontHeld)
            // Every eligible arrival consumes the record, including a mismatch.
            // Do not let an unrelated arrival leave a stale focus transfer armed.
            hiddenReplacement <- None
            if activate then this.tabActivate(Tab(hwnd), true)

    // Workspace placement precedes hooks and membership, so no sibling follows
    // an intermediate restore and no ordinary add path can activate a window.
    member this.addWindowForWorkspace(hwnd, placement: OSWindowPlacement, ?edge: TabEdges.Edge) =
#if DEBUG
        use trace = Bemo.Win32.GroupCallTrace.Operation("group.addWorkspace")
#endif
        followerPlacements.Synchronous(hwnd, fun () ->
            Dpi.withUnawareContext <| fun () ->
                if not (Win32Helper.PlaceWorkspaceWindowNoActivate(hwnd, placement.rcNormalPosition.RECT,
                            placement.showCmd = ShowWindowCommands.SW_SHOWMAXIMIZED)) then
                    invalidOp "Workspace placement was refused.")
        this.addWindowPlaced(hwnd, false, false, ?edge=edge)

    // The saved rectangle is the one the window in front had, and every window
    // was just given it as it stands. With frame margins in play (LINE) that
    // is not the group's rectangle: a window with a margin sits inside it, and
    // one saved from such a window is that much too small for the others. The
    // others are put where the group's rectangle puts them, as an ordinary add
    // does - without showing or activating any of them.
    member this.settleWorkspacePlacement(front: IntPtr) =
        let frontWindow = this.os.windowFromHwnd(front)
        if this.windows.contains(front) && frontWindow.isWindow &&
           not frontWindow.isMinimized && not frontWindow.isMaximized then
            let groupBounds =
                if this.hasWindowMargin(front) then this.removeWindowMarginForRead(front, frontWindow.bounds)
                else frontWindow.bounds
            this.windows.items.list
            |> List.filter ((<>) front)
            |> List.iter (fun hwnd ->
                let window = this.os.windowFromHwnd(hwnd)
                if window.isWindow && not window.isMinimized && not window.isMaximized then
                    let wanted = this.applyWindowMarginForWrite(hwnd, groupBounds)
                    if window.bounds <> wanted then
                        this.applyWindowBoundsWithDpiHandling(hwnd, wanted)
                        if this.hasWindowMargin(hwnd) then
                            marginShrunkSizes.set(marginShrunkSizes.value.Add(hwnd, (wanted.width, wanted.height))))

    // Recover a partial add without placing or activating the native window.
    member this.recoverWorkspaceWindow(hwnd, ?edge: TabEdges.Edge) =
        if not (this.windows.contains(hwnd) && this.ts.tabs.contains(Tab(hwnd))) then
            if this.windows.contains(hwnd) then this.removeWindow(hwnd, activate=false)
            this.addWindowPlaced(hwnd, false, false, ?edge=edge)
        else
            // A failure after tab creation may have preceded the membership notice.
            addedEvent.Trigger(hwnd)

    // Explicit links place only the joining window. Reading the destination's
    // placement must never restore or activate one of its existing members.
    member this.addWindowLinked(hwnd, withDelay, ?alignment: TabAlign, ?pinned: bool, ?after: IntPtr,
                                ?restoreOrder: TabOrder.Placed list -> IntPtr list, ?edge: TabEdges.Edge) = this.withUpdate <| fun () ->
#if DEBUG
        use trace = Bemo.Win32.GroupCallTrace.Operation("group.addLinked")
#endif
        if not (this.windows.contains(hwnd)) then
#if DEBUG
            this.traceMarginGeometry("link-before-read", Some hwnd)
#endif
            let target =
                zorderCell.value.tryHead |> Option.bind (fun front ->
                    let window = this.os.windowFromHwnd(front)
                    let wp = window.placement
                    if window.isMinimized then
                        // rcNormalPosition uses workspace coordinates except for tool
                        // windows, as in Win32Helper.RestoreWindowNoActivate.
                        let normal =
                            if int(window.styleEx) &&& WindowsExtendedStyles.WS_EX_TOOLWINDOW <> 0 then wp.rcNormalPosition
                            else
                                match Mon.fromHwnd(front) with
                                | Some mon -> wp.rcNormalPosition.move(mon.workRect.x - mon.displayRect.x,
                                                                      mon.workRect.y - mon.displayRect.y)
                                | None -> wp.rcNormalPosition
                        let baseBounds = this.removeWindowMarginForRead(front, normal)
#if DEBUG
                        this.traceMarginCompensation("link-workspace-to-screen", front, wp.rcNormalPosition, normal)
                        this.traceMarginCompensation("link-read-frame-margin", front, normal, baseBounds)
#endif
                        Some(baseBounds, false,
                             { wp with showCmd = ShowWindowCommands.SW_SHOWNORMAL; flags = 0 })
                    else
                        // Read without publishing placement: its listeners update the
                        // strip and guard. Linking needs only the destination rectangle.
                        let bounds = window.bounds
                        if window.isWindow && bounds.width > 0 && bounds.height > 0 then
                            let maximized = window.isMaximized
                            let baseBounds = if maximized then bounds else this.removeWindowMarginForRead(front, bounds)
#if DEBUG
                            this.traceMarginCompensation((if maximized then "link-maximized-identity" else "link-read-frame-margin"), front, bounds, baseBounds)
#endif
                            Some(baseBounds, maximized, wp)
                        else
                            placement.value |> Option.map (fun (bounds, cached) ->
#if DEBUG
                                WindowFrameMargin.trace (sprintf "geometry-base reason=link-cache-fallback group=%X source=%X base=%A maximizedFrame=%A"
                                                            (int64 this.hwnd) (int64 placementSource) bounds maximizedFrameBounds)
#endif
                                let maximized = cached.showCmd = ShowWindowCommands.SW_SHOWMAXIMIZED
                                (if maximized then maximizedFrameBounds |> Option.defaultValue bounds else bounds),
                                maximized, cached))
            // Place before registering membership and window event hooks, so
            // the joiner's restore cannot trigger a restore of existing members.
            frameMargins.Attach(hwnd)
            try
                this.refreshWindowMargin(hwnd) |> ignore
                target |> Option.iter (fun (bounds, maximized, _) ->
#if DEBUG
                    this.traceMarginGeometry("link-place", Some hwnd)
                    this.traceMarginCompensation("link-tab-height-identity", hwnd, bounds, bounds)
                    WindowFrameMargin.trace (
                        sprintf "link-place group=%X hwnd=%X margin=%A base=%A source=%X"
                            (int64 this.hwnd) (int64 hwnd) (frameMargins.Get(hwnd, 96)) bounds (int64 zorderCell.value.head))
#endif
                    if bounds.width > 0 && bounds.height > 0 then
                        let window = this.os.windowFromHwnd(hwnd)
#if DEBUG
                        let baseBounds = bounds
#endif
                        let bounds = if maximized then bounds else this.applyWindowMarginForWrite(hwnd, bounds)
#if DEBUG
                        this.traceMarginCompensation((if maximized then "link-write-maximized-identity" else "link-write-frame-margin"), hwnd, baseBounds, bounds)
#endif
                        followerPlacements.Synchronous(hwnd, fun () ->
                            this.withoutTransitions(hwnd, fun () ->
                                // Only the joiner may need restoring, including a joiner
                                // on another desktop. Its restoration must not activate it.
                                if window.isMinimized then
                                    window.showWindow(ShowWindowCommands.SW_SHOWNOACTIVATE)
                                if Win32Helper.SetWindowMaximizedNoActivate(hwnd, maximized, bounds.RECT) then
                                    this.applyWindowBoundsWithDpiHandling(hwnd, bounds)
                                else
                                    // A refused style change must not stop the link. The
                                    // bounds are still applied, to the joiner only, and
                                    // without a placement call: SetWindowPlacement activates
                                    // the window, and a joiner on another desktop would
                                    // switch to it.
                                    this.applyWindowBoundsWithDpiHandling(hwnd, bounds)))
                        if this.hasWindowMargin(hwnd) && not maximized then
                            marginShrunkSizes.set(marginShrunkSizes.value.Add(hwnd, (bounds.width, bounds.height))))
#if DEBUG
                this.traceMarginGeometry("link-after-write", Some hwnd)
#endif
                this.addWindowPlaced(hwnd, withDelay, false, ?alignment=alignment, ?pinned=pinned,
                                     ?after=after, ?restoreOrder=restoreOrder, ?edge=edge)
            finally
                if not (this.windows.contains(hwnd)) then
                    frameMargins.Remove(hwnd)
                    configuredInsets.Remove(hwnd) |> ignore
                    normalMoveInsets.Remove(hwnd) |> ignore

    // `place` false: the window joins where it is. A group made for a window
    // shown on all desktops, on another desktop, takes it as it is found - the
    // first member's own rectangle is the group's, and moving the others to it
    // would be switching desktops moving windows.
    member this.addWindowPlaced(hwnd, withDelay, place, ?alignment: TabAlign, ?pinned: bool,
                                ?after: IntPtr, ?restoreOrder: TabOrder.Placed list -> IntPtr list, ?edge: TabEdges.Edge) = this.withUpdate <| fun() ->
       if this.windows.contains(hwnd).not then
#if DEBUG
            use trace = Bemo.Win32.GroupCallTrace.Operation("group.addWindow")
#endif
            if withDelay then System.Threading.Thread.Sleep(250)
            snapRoomBounds.[hwnd] <- this.os.windowFromHwnd(hwnd).bounds
            let prepared = FramePlacement.take hwnd
            frameMargins.Attach(hwnd)
            prepared |> Option.iter (fun value ->
                let dpi = max 96 (int (WinUserApi.GetDpiForWindow(hwnd)))
                // The prepared reader contains negative interior insets too.
                // Seed only external frames; otherwise shadows would be applied twice.
                let hidden = FramelessWindow.scaledInsets dpi false (this.configuredInsets(hwnd))
                frameMargins.Seed(hwnd, dpi, FramelessWindow.externalMargins (value.margin dpi) hidden))
            this.refreshWindowMargin(hwnd) |> ignore
            let window = this.os.windowFromHwnd(hwnd)                
            // Per-event leading throttle intervals. LOCATIONCHANGE fires very frequently for
            // some apps (e.g. LibreOffice) even when the window has not actually moved, so throttle
            // it to at most one handler call every 50ms. MINIMIZE events need to be coalesced over
            // a full second because they can fire in rapid pairs as windows show/hide.
            let conflateIntervals =
                Map.ofList [
                    WinEvent.EVENT_OBJECT_LOCATIONCHANGE, TimeSpan.FromMilliseconds(50.0)
                    WinEvent.EVENT_SYSTEM_MINIMIZESTART,  TimeSpan.FromSeconds(1.0)
                    WinEvent.EVENT_SYSTEM_MINIMIZEEND,    TimeSpan.FromSeconds(1.0)
                ]
            let window = this.os.windowFromHwnd(hwnd)
            if place && not this.isEmpty then this.saveTopWindowPlacement()
            this.traceMarginPlacement("join-place", hwnd)
            if place && placement.value.IsSome then
                synchronousFollowers.Add(hwnd) |> ignore
                try this.adjustWindowPlacement(hwnd)
                finally synchronousFollowers.Remove(hwnd) |> ignore
                if not window.isMinimized && not window.isMaximized then
                    let wanted = this.applyWindowMarginForWrite(hwnd, fst placement.value.Value)
                    let bounds, wp = placement.value.Value
                    joinPlacements.[hwnd] <- JoinSelfMove.start joinClock.ElapsedMilliseconds
                                                (this.joinBounds wanted) (this.joinBounds bounds, int wp.showCmd)
                                                (Win32Helper.WindowArrangedState(hwnd))
            // The group's active tab as it is before this window is counted
            // in: setWindows puts the newcomer into the z-order, at its head
            // when it is in front, and read after that the group would look
            // new to it (TabEdges.arrivalOf).
            let zorderBefore = zorderCell.value.list
            this.setWindows(this.windows.add hwnd)
            // Foreground notification may have arrived before group membership.
            if this.os.foreground.hwnd = hwnd then
                this.cancelRestoreFront(hwnd, false) |> ignore
            if placement.value.IsNone then
                prevTop.set(Some(hwnd))
                match prepared with
                | Some value when WindowFrameMargin.usePreparedBase placement.value.IsSome
                                      (not window.isMinimized && not window.isMaximized) ->
                    this.applyWindowBoundsWithDpiHandling(hwnd, this.applyWindowMarginForWrite(hwnd, value.bounds))
                    placementSource <- hwnd
                    placement.set(Some(value.bounds, window.placement))
                    this.publishMarginBase()
                    this.traceMarginPlacement("detached-base", hwnd)
                | _ -> this.saveTopWindowPlacement()
            let registerEvent evt =
                let handler = fun() ->
                    if evt = WinEvent.EVENT_OBJECT_CLOAKED || evt = WinEvent.EVENT_OBJECT_UNCLOAKED then
                        this.invokeAsync (fun () ->
                            // Cloaking need not send WM_WINDOWPOSCHANGED to a strip.
                            for strip in this.ts.hwnd :: this.ts.edgeHwnds do
                                TabGlassHost.cloakNotice strip
                            stripSwitchUntil <- stripClock.ElapsedMilliseconds + 1500L
                            this.repairStripZorder(if evt = WinEvent.EVENT_OBJECT_UNCLOAKED then "uncloak" else "cloak")
                            if evt = WinEvent.EVENT_OBJECT_UNCLOAKED then snapRoomStateEvent.Trigger())
                    else this.main(hwnd, evt)
                let handler =
                    match Map.tryFind evt conflateIntervals with
                    | Some(interval) ->
                        // LOCATIONCHANGE uses leading+trailing so the tab strip
                        // settles at the final position after a drag stops instead
                        // of being left ~50 ms behind. Other events (MINIMIZE pair
                        // coalescing) don't need the trailing edge.
                        match evt with
                        | WinEvent.EVENT_OBJECT_LOCATIONCHANGE ->
                            let throttled = Helper.conflateWithTrailing interval handler
                            fun() ->
                                // A window held by the lock fallback is corrected
                                // on every change, not on the 50 ms throttle, or it
                                // visibly follows the cursor before jumping back.
                                // Queued, so the correction's synchronous
                                // SetWindowPos cannot re-enter this callback, and
                                // at most one is waiting. Nothing is armed while
                                // the setting is off.
                                if this.isCaptionDragFallbackArmedFor(hwnd) && not fallbackCorrectionQueued then
                                    fallbackCorrectionQueued <- true
                                    this.invokeAsync <| fun() ->
                                        fallbackCorrectionQueued <- false
                                        this.enforceCaptionDragFallback(hwnd)
                                throttled()
                        | _ -> Helper.conflate interval handler
                    | None -> handler
                if evt = WinEvent.EVENT_OBJECT_CLOAKED || evt = WinEvent.EVENT_OBJECT_UNCLOAKED then
                    // Shell notifications need not originate on the member's thread.
                    this.os.setWinEventHook(evt, evt,
                        (fun _ _ _ _ _ _ _ -> handler()), 0, 0,
                        beforePost=(fun candidate -> candidate = hwnd), targetHwnd=hwnd)
                elif evt = WinEvent.EVENT_OBJECT_SHOW then
                    // Reuse the member's SHOW hook, restricted to its process.
                    // CREATE/SHOW for owned frames wakes a coalesced refresh;
                    // no global hook or enumeration in the callback.
                    let refreshFrames = Helper.conflateWithTrailing (TimeSpan.FromMilliseconds(50.0)) (fun () ->
                        this.invokeAsync <| fun () ->
                            if this.windows.contains(hwnd) then
                                frameMargins.Invalidate(hwnd)
                                this.refreshWindowMargin(hwnd) |> ignore)
                    this.os.setWinEventHook(WinEvent.EVENT_OBJECT_CREATE, WinEvent.EVENT_OBJECT_SHOW,
                        (fun _ event candidate _ _ _ _ ->
                            if event = int WinEvent.EVENT_OBJECT_CREATE || event = int WinEvent.EVENT_OBJECT_SHOW then
                                if candidate = hwnd then
                                    handler()
                                    refreshFrames()
                                elif TopEdgeGuardPlacement.ownerOf candidate = hwnd &&
                                     WindowFrameMargin.isExternalFrame candidate then
                                    refreshFrames()), window.pid.pid, 0)
                else window.setWinEventHook evt handler
            let hooks = 
                List2([
                    WinEvent.EVENT_OBJECT_NAMECHANGE
                    WinEvent.EVENT_OBJECT_CLOAKED
                    WinEvent.EVENT_OBJECT_UNCLOAKED
                    WinEvent.EVENT_OBJECT_SHOW
                    WinEvent.EVENT_OBJECT_HIDE
                    WinEvent.EVENT_OBJECT_DESTROY
                    WinEvent.EVENT_OBJECT_REORDER
                    WinEvent.EVENT_OBJECT_LOCATIONCHANGE
                    WinEvent.EVENT_SYSTEM_MOVESIZESTART
                    WinEvent.EVENT_SYSTEM_MOVESIZEEND
                    WinEvent.EVENT_SYSTEM_MINIMIZESTART
                    WinEvent.EVENT_SYSTEM_MINIMIZEEND
                ]).map(registerEvent)
            let dispose = 
                {
                    new IDisposable with
                        member this.Dispose() = hooks.iter(fun h -> h.Dispose())
                }
            hookCleanup.map(fun hooks -> hooks.add hwnd dispose)
            this.setTabInfo hwnd

            let tab = Tab(hwnd)
            let arrival =
                TabEdges.arrivalOf zorderBefore hwnd (fun active ->
                    if this.ts.tabs.contains(Tab(active)) then Some(this.ts.edgeOf(Tab(active))) else None)
            let defaultEdge = TabEdges.edgeFor this.ts.allowedEdges arrival |> Option.defaultValue TabEdges.Edge.Top
            let joinEdge = TabEdges.fallback this.ts.allowedEdges (defaultArg edge defaultEdge)
            let defaultAlignment =
                if joinEdge = TabEdges.Edge.Top then this.ts.getTabAlign(tab)
                else
                    let layout = TabEdgeSettings.edgeLayout (Services.settings.root) joinEdge
                    if layout.defaultAlign = TabEdges.AlignStart then TopLeft else TopRight
            let alignmentEdge = Services.program.getWindowAlignmentEdge(hwnd) |> Option.orElse edge
            let knownAlignment =
                alignment |> Option.orElseWith (fun () -> Services.program.getWindowAlignment(hwnd))
                |> TabEdges.alignmentOnArrival alignmentEdge joinEdge
            let initialAlignment, initialPinned =
                TabOrder.initialState defaultAlignment knownAlignment
                    (pinned |> Option.defaultWith (fun () -> Services.program.isWindowPinned(hwnd)))
            this.ts.addTabWithState(tab, initialAlignment, initialPinned, after |> Option.map Tab,
                                   ?restoreOrder=restoreOrder, edge=joinEdge, ?alignmentEdge=alignmentEdge)
            (alignment |> TabEdges.alignmentOnArrival alignmentEdge joinEdge) |> Option.iter (fun a -> Services.program.setWindowAlignment(hwnd, Some a))
            pinned |> Option.iter (fun p -> Services.program.setWindowPinned(hwnd, p))
            // Restore fill color from global (persists across group transfers)
            match Services.program.getWindowFillColor(hwnd) with
            | Some(c) -> this.ts.setTabFillColor(Tab(hwnd), Some(c))
            | None -> ()
            // Restore underline color from global (persists across group transfers)
            match Services.program.getWindowUnderlineColor(hwnd) with
            | Some(c) -> this.ts.setTabUnderlineColor(Tab(hwnd), Some(c))
            | None -> ()
            // Restore border color from global (persists across group transfers)
            match Services.program.getWindowBorderColor(hwnd) with
            | Some(c) -> this.ts.setTabBorderColor(Tab(hwnd), Some(c))
            | None -> ()
            memberIdentities.[hwnd] <- this.identityOf(hwnd)
            addedEvent.Trigger(hwnd)

    // Put one window of the group back where the group is. For the periodic
    // scan, which may find a live window of ours stranded at the iconic
    // position (-32000,-32000) after a restore; see the second pass of
    // adjustChildWindows for how that happened.
    member this.reseatWindow(hwnd) = this.withUpdate <| fun() ->
        if this.windows.contains(hwnd) && inMoveSize.value.not then
            this.adjustChildWindows()

    member this.removeWindow(hwnd, ?activate: bool) = this.withUpdate <| fun() ->
        joinPlacements.Remove(hwnd) |> ignore
        addTabArrivals <- Map.remove hwnd addTabArrivals
        snapRoomBounds.Remove(hwnd) |> ignore
        snapRoomPendingWrites.Remove(hwnd) |> ignore
        sharedPlacementWrites.Remove(hwnd) |> ignore
        followerPlacements.Synchronous(hwnd, ignore)
        pendingBackgroundMoves.Remove(hwnd) |> ignore
        frameMargins.Remove(hwnd)
        appliedMargins.Remove(hwnd) |> ignore
        configuredInsets.Remove(hwnd) |> ignore
        normalMoveInsets.Remove(hwnd) |> ignore
        if this.windows.contains(hwnd) then    
            // A window this group parked is put back before it leaves: once it
            // is in no group, nothing would. Every way out of a group passes
            // here - a closed tab, a drag into another group, a window no
            // longer shown on all desktops (VirtualDesktopGroups.leftBehind) -
            // and the move/size loop that would have restored it may never end
            // for this group.
            this.restoreParkedWindow hwnd
            //CASE 777 - chrome windows can close when you merge a single chrome tab
            //into another chrome group, need to exit the move/size and restore windows on screen in this case
            if inMoveSize.value then
                this.onExitMoveSize()
            
            // Check if this is the active window before removing
            let wasActiveWindow = (this.topWindow = hwnd)
            let allTabs = this.ts.visualOrder
            let closingTab = Tab(hwnd)
            let closingIndex = allTabs.tryFindIndex((=) closingTab)

            // Skip active tab switching during shutdown, restart, disable, or when window is cloaked
            // (cloaked = window moved to another virtual desktop, not actually closed)
            // to avoid excessive window switching during bulk close operations or virtual desktop switches
            // Nor in a group of another desktop: a window shown on all desktops
            // closed (or unpinned) here leaves that group too, and bringing the
            // next of its tabs forward would switch to that desktop.
            let window = this.os.windowFromHwnd(hwnd)
            let skipActivation =
                not (defaultArg activate true) || Services.program.isShuttingDown || Services.program.isDisabled || window.isCloaked || not desktopShown

            // Determine which tab to activate if this was the active window
            let tabToActivate =
                if wasActiveWindow && allTabs.count > 1 && not skipActivation then
                    closingIndex.bind <| fun index ->
                        // Get the next tab (or previous if it's the last tab)
                        TabEdges.indexAfterClose allTabs.count index |> Option.map allTabs.at
                else
                    None

            // A newer active removal supersedes any previous replacement.
            if wasActiveWindow then
                hiddenReplacement <- HiddenReplacement.remember wasActiveWindow window.isWindow
                    window.isVisible skipActivation window.pid.pid stripClock.ElapsedMilliseconds
                    (tabToActivate |> Option.map (fun (Tab h) -> h))
                let remembered = hiddenReplacement.IsSome
                DragTrace.log (fun () ->
                    sprintf "hidden-replacement removal group=%X hwnd=%X remembered=%b"
                        (this.hwnd.ToInt64()) (hwnd.ToInt64()) remembered)

            // Activate the next tab before removing the window.
            tabToActivate.iter <| fun tab ->
                this.tabActivate(tab, true)

            this.ts.removeTab(Tab(hwnd))
            this.setWindows(this.windows.remove hwnd)
            // Drop the closed hwnd from the multi-select set so a stale
            // entry can never linger past the tab's life.
            if selectedTabsCell.value.contains(hwnd) then
                this.applySelected(selectedTabsCell.value.remove(hwnd))
            hookCleanup.value.tryFind(hwnd) |> Option.iter(fun hooks -> hooks.Dispose())
            hookCleanup.map(fun hooks -> hooks.remove(hwnd))
            memberIdentities.Remove(hwnd) |> ignore
            removedEvent.Trigger(hwnd)
    
    member this.activateIndex(index, force) =
        let nextTab = this.ts.visualOrder.tryAt(index)
        nextTab.iter <| fun(nextTab) ->
            this.tabActivate(nextTab, force, userInitiated=true)

    member private this.activateResponsiveIndex(index, forward, force) =
        let order = this.ts.visualOrder
        TabActivationComparison.responsiveIndex order.count index forward (fun i ->
            let (Tab hwnd) = order.list.[i]
            this.isTabResponsive(hwnd))
        |> Option.iter (fun i -> this.activateIndex(i, force))

    member this.switchWindowByWheel steps =
        let order = this.ts.visualOrder
        zorderCell.value.tryHead
        |> Option.bind (fun hwnd -> order.tryFindIndex ((=) (Tab hwnd)))
        |> Option.bind (fun index -> WheelSwitchTab.targetIndex order.count index steps)
        // The wheel reaches the strip as a posted message and a hover is no
        // click: neither lets this process take the foreground, and a plain
        // request would only flash the target. Use the forced path.
        |> Option.iter (fun index -> this.activateResponsiveIndex(index, steps > 0, true))

    member this.switchWindow(next,force) =
        if this.windowCount > 1 then
            let order = this.ts.visualOrder
            let top = zorderCell.value.tryHead
            top.iter <| fun top ->
                (order.tryFindIndex((=)(Tab(top)))).iter <| fun index ->
                    this.activateResponsiveIndex(TabEdges.stepIndex order.count index next, next, force)
                        
    // The drag's capture window and timer belong to this thread, even after
    // its last tab has left. Release only once the terminal callback has run.
    member this.retainForTabDrag() =
        tabDragOwners <- tabDragOwners + 1
        let mutable released = false
        { new IDisposable with
            member _.Dispose() =
                this.invokeAsync <| fun () ->
                    if not released then
                        released <- true
                        tabDragOwners <- tabDragOwners - 1
                        if tabDragOwners = 0 && destroyAfterTabDrag then
                            destroyAfterTabDrag <- false
                            // It may have acquired a tab again while dragging.
                            if this.isEmpty then this.destroy() }

    member this.destroy() =
        if tabDragOwners > 0 && this.isEmpty then destroyAfterTabDrag <- true
        elif isDestroyed.value.not then
#if DEBUG
            this.clearTabActivationRetry("destroy")
#else
            this.clearTabActivationRetry()
#endif
            frameMargins.Clear()
            appliedMargins.Clear()
            configuredInsets.Clear()
            normalMoveInsets.Clear()
#if DEBUG
            WindowFrameMargin.forgetBase this.hwnd
#endif
            followerPlacements.CancelAll()
            pendingBackgroundMoves.Clear()
            sharedPlacementWrites.Clear()
            taskbarIdAppliedHook |> Option.iter (fun hook -> hook.Dispose())
            taskbarIdAppliedHook <- None
            this.cancelTaskbarOrder("destroyed")
            isDestroyed.set(true)
            this.windows.items.iter (CaptionDragTargets.remove captionDragOwner)
            stripMaintenanceTimer.Stop()
            stripMaintenanceTimer.Dispose()
            stripOrderHook |> Option.iter (fun h -> h.Dispose())
            stripPredictionHook |> Option.iter (fun h -> h.Dispose())
            let stripHwnd = this.ts.hwnd
            this.ts.destroy()
            TopEdgeGuardPlacement.unregisterStripOwner stripHwnd
#if DEBUG
            Bemo.Win32.GroupCallTrace.Unregister()
#endif
            shellHookWindow.value.iter <| fun d -> d.Dispose()
            winEventHandler.value.iter <| fun d -> d.Dispose()
            exitedEvent.Trigger()
            (invoker :> IDisposable).Dispose()

   

    // Run a window state change without the DWM transition animation. Only
    // the window the user actually operated should animate — the rest of the
    // group follows silently. DWMWA_TRANSITIONS_FORCEDISABLED is per-window
    // and is restored right after the state change. (The old approach toggled
    // the SYSTEM-wide SPI_SETANIMATION setting around the loop, which was
    // unreliable and mutated the user's setting.)
    member private this.disableTransitions(hwnd: IntPtr) =
        let mutable disabled = 1
        DwmApi.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_TRANSITIONS_FORCEDISABLED, &disabled, sizeof<int>) |> ignore

    member private this.enableTransitions(hwnd: IntPtr) =
        let mutable enabled = 0
        DwmApi.DwmSetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_TRANSITIONS_FORCEDISABLED, &enabled, sizeof<int>) |> ignore

    member private this.withoutTransitions(hwnd: IntPtr, f: unit -> unit) =
        this.disableTransitions(hwnd)
        try
            f()
        finally
            this.enableTransitions(hwnd)

    member private this.showWindowNoAnimation(hwnd, cmd) =
        this.withoutTransitions(hwnd, fun() -> this.os.windowFromHwnd(hwnd).showWindow(cmd))

    // Post without waiting for a follower's UI thread. As in async restore,
    // leave transitions disabled briefly while the target processes the show.
    member private this.showWindowAsyncNoAnimation(hwnd, cmd) =
        followerPlacements.Cancel(hwnd)
        this.disableTransitions(hwnd)
        try
            this.os.windowFromHwnd(hwnd).showWindowAsync(cmd)
            ThreadHelper.cancelablePostBack 500 (fun() -> this.enableTransitions(hwnd)) |> ignore
        with _ ->
            this.enableTransitions(hwnd)
            reraise()

    // Consume an expected echo of our own group operation. Returns true if
    // the event was caused by the group and must be ignored.
    member private this.consumeMinMaxEcho(hwnd, evt) =
        let stale =
            pendingMinMaxEchoes
            |> Seq.filter (fun kv -> (DateTime.Now - kv.Value).TotalSeconds > 5.0)
            |> Seq.map (fun kv -> kv.Key)
            |> List.ofSeq
        stale |> List.iter (fun k -> pendingMinMaxEchoes.Remove(k) |> ignore)
        pendingMinMaxEchoes.Remove((hwnd, evt))

    member this.minimizeAll() =
        stripGroupMinimized <- true
        suppressFlashUntil <- DateTime.Now.AddSeconds(3.0)
        zorderCell.value.reverse.iter <| fun hwnd ->
            let window = this.os.windowFromHwnd(hwnd)
            if window.isMinimized.not then
                pendingMinMaxEchoes.[(hwnd, WinEvent.EVENT_SYSTEM_MINIMIZESTART)] <- DateTime.Now
                this.showWindowAsyncNoAnimation(hwnd, ShowWindowCommands.SW_SHOWMINNOACTIVE)

    member this.restoreAll() =
        stripGroupMinimized <- false
#if DEBUG
        InputStallTrace.context InputStallTrace.Kind.Restore this.ts.hwnd 0.0
#endif
        suppressFlashUntil <- DateTime.Now.AddSeconds(3.0)
        zorderCell.value.iter <| fun hwnd ->
            let window = this.os.windowFromHwnd(hwnd)
            if window.isMinimized then
                pendingMinMaxEchoes.[(hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)] <- DateTime.Now
#if DEBUG
                Debug.WriteLine(sprintf "[Issue34] register MINIMIZEEND reason=restore-all group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                try
                    this.showWindowNoAnimation(hwnd, ShowWindowCommands.SW_SHOWNOACTIVATE)
                with _ ->
                    if pendingMinMaxEchoes.Remove((hwnd, WinEvent.EVENT_SYSTEM_MINIMIZEEND)) then
#if DEBUG
                        Debug.WriteLine(sprintf "[Issue34] cancel MINIMIZEEND reason=restore-all-exception group=%X hwnd=%X" (int64 this.hwnd) (int64 hwnd))
#endif
                        ()
                    reraise()
        
    // Restore without arming or clearing the manual restore front hold.
    member private this.restoreForMenuLink(sourceFront: IntPtr) =
        zorderCell.value.tryHead |> Option.iter (fun front ->
            if (this.os.windowFromHwnd(front)).isMinimized then
                // SW_SHOWNOACTIVATE raises restored windows above the foreground without focusing them.
                // Place them directly below the source front so the incoming window stays above them.
                this.restoreAll()
                let order = zorderCell.value
                this.os.setZorder(if WinUserApi.IsWindow(sourceFront) && not (order.contains ((=) sourceFront)) then List2([sourceFront]).appendList(order) else order)
            this.updateIsVisible()
            this.foreground <- this.os.foreground.hwnd)

    // Publish success only after the cell listeners and strip batch have finished.
    member this.restoreForMenuLinkAsync(sourceFront: IntPtr, canRestore: unit -> bool, completed: bool -> unit) =
        invoker.asyncInvoke(fun () ->
            let success =
                try
                    if Services.program.isDisabled || Services.program.isShuttingDown || not (canRestore()) then false else
                    this.withUpdate(fun () -> this.restoreForMenuLink(sourceFront))
                    true
                with _ -> false
            completed success)

    member this.tabActivate(Tab(hwnd), force, ?drag: bool, ?userInitiated: bool, ?mouseClick: bool) =
        // Keep selection aligned with the actual front; the user can click again after recovery.
        // Reject before placement waits, preview changes, or any native activation work.
        if not (defaultArg drag false) && not (this.allowResponsiveTabActivation(hwnd)) then () else
#if DEBUG
        this.cancelTabActivationRetry("activation-request")
#else
        this.cancelTabActivationRetry()
#endif
        let previous = zorderCell.value.tryHead |> Option.defaultValue IntPtr.Zero
        let retryDeadline = stripClock.ElapsedMilliseconds + 400L
#if DEBUG
        TabRevertTrace.beginClick this hwnd previous force (defaultArg drag false) (defaultArg userInitiated false)
        let attachStatus = TabRevertTrace.createAttachStatus()
        TabRevertTrace.beginComparison this hwnd previous this.windows.items.list attachStatus
            (defaultArg userInitiated false) (defaultArg drag false) |> ignore
#endif
        // Cancel before placement or activation can deliver foreground events.
        if defaultArg userInitiated false then
            this.prepareUserTabActivation(hwnd)
        let retryRequest = TabActivationRequests.current()
        tabActivationRetryReady <- false
        if defaultArg userInitiated false && not (defaultArg drag false) &&
           previous <> IntPtr.Zero && previous <> hwnd && this.windows.contains(hwnd) then
            let seen = WinUserApi.GetForegroundWindow() = hwnd
            lock retryGate (fun () ->
                tabActivationRetry <- Some(hwnd, previous, retryDeadline, retryRequest, force, seen))
#if DEBUG
            if TabRevertTrace.level > 0 then
                TabRevertTrace.recordGroup this "retry-armed" hwnd (fun () -> sprintf "previous=%X" (previous.ToInt64()))
#endif
#if DEBUG
        let preparation = Stopwatch.StartNew()
        let mutable paintedAt = 0.0
#endif
        let state = VirtualDesktopGroups.Live.snapshot()
        let reads = this.windows.items.list |> List.map (fun h ->
            let reading = VirtualDesktopGroups.Live.read state h
            { reading with presence=stripView.presence |> Map.tryFind h |> Option.defaultValue reading.presence })
        let preview = VirtualDesktopGroups.previewStrip stripClock.ElapsedMilliseconds this.ts.visible state.stripShared hwnd reads
#if DEBUG
        if preview.IsSome then this.clearTabActivationRetry("desktop-preview")
#else
        if preview.IsSome then this.clearTabActivationRetry()
#endif
        this.withUpdate <| fun () ->
            match preview with
            | Some p ->
#if DEBUG
                let publication = Stopwatch.StartNew()
#endif
                let request = VirtualDesktopGroups.Live.requestPrediction p.destination "click" this.ts.hwnd
#if DEBUG
                VirtualDesktopTrace.handover (fun () ->
                    sprintf "prediction-dispatch strip=%X elapsedMs=%.3f" (this.ts.hwnd.ToInt64()) publication.Elapsed.TotalMilliseconds)
#endif
                VirtualDesktopTrace.noticeSwitch()
                stripClickedAt <- DateTime.UtcNow
                shellStripHold <- false
                stripPreview <- Some p
                predictingOtherGroup <- false
                stripSwitchUntil <- stripClock.ElapsedMilliseconds + 1500L
                this.repairStripZorder("prediction-click")
                followerPlacements.Cancel(hwnd)
                this.bringToTop(hwnd)
#if DEBUG
                predictedContent <- request |> Option.map (fun r -> r.id, r.tick, Some hwnd, List.sort p.dimmed, zorderCell.value.list)
#else
                predictedContent <- request |> Option.map (fun _ -> ())
#endif
                this.ts.prepareDesktopSwitch(Tab(hwnd), zorderCell.value.map(Tab), p.dimmed |> List.map Tab)
                if selectedTabsCell.value.contains(hwnd) then this.applySelected(selectedTabsCell.value.remove(hwnd))
                this.ts.presentDesktopSwitch()
#if DEBUG
                paintedAt <- preparation.Elapsed.TotalMilliseconds
#endif
#if DEBUG
                VirtualDesktopTrace.handover (fun () ->
                    sprintf "switch-painted strip=%X target=%X clickToPaintedMs=%.3f"
                        (this.ts.hwnd.ToInt64()) (hwnd.ToInt64()) preparation.Elapsed.TotalMilliseconds)
#endif
            | None -> followerPlacements.Synchronous(hwnd, ignore)
            let window = this.os.windowFromHwnd(hwnd)
            if selectedTabsCell.value.contains(hwnd) then this.applySelected(selectedTabsCell.value.remove(hwnd))
#if DEBUG
            VirtualDesktopTrace.handover (fun () ->
                sprintf "switch-request strip=%X target=%X elapsedMs=%.3f paintedToRequestMs=%.3f"
                    (this.ts.hwnd.ToInt64()) (hwnd.ToInt64()) preparation.Elapsed.TotalMilliseconds
                    (preparation.Elapsed.TotalMilliseconds - paintedAt))
#endif
#if DEBUG
            let activation = Stopwatch.StartNew()
            if TabRevertTrace.level > 0 then
                TabRevertTrace.activation "setForegroundOrRestore-before" hwnd (fun () -> "")
#endif
            let attachResult =
                if defaultArg mouseClick false && not (defaultArg drag false) && preview.IsNone then
                    // Membership is read on the UI thread immediately before handing off immutable values.
                    let eligibleThread () =
                        let foreground = WinUserApi.GetForegroundWindow()
                        let targetThread = Win32Helper.GetWindowThreadId(hwnd)
                        let foregroundThread = Win32Helper.GetWindowThreadId(foreground)
                        if TabActivationComparison.eligibleNow true false false (window.isWindow)
                               (retryRequest = TabActivationRequests.current()) hwnd foreground
                               (this.windows.contains(hwnd)) (this.windows.contains(foreground)) targetThread foregroundThread then
                            Some targetThread
                        else None
                    match eligibleThread() with
                    | None -> TabActivationComparison.Fallback
                    | Some _ ->
                        if window.isMinimized then window.setForegroundOrRestore(force)
                        match eligibleThread() with
                        | Some targetThread -> TabForegroundWorker.activate hwnd targetThread retryRequest TabActivationRequests.current
                        | None -> TabActivationComparison.Fallback
                else TabActivationComparison.Fallback
            let attachResult =
                if retryRequest <> TabActivationRequests.current() then TabActivationComparison.Superseded
                else attachResult
            let canContinue () = TabActivationComparison.canContinue retryRequest (TabActivationRequests.current()) attachResult
#if DEBUG
            attachStatus.Publish(attachResult)
#endif
            let raisedWithAttachedInput = TabActivationComparison.useAttachedResult attachResult
            if canContinue() && not raisedWithAttachedInput then window.setForegroundOrRestore(force)
            if canContinue() then this.observeTabActivationForeground(WinUserApi.GetForegroundWindow())
#if DEBUG
            if TabRevertTrace.level > 0 then
                TabRevertTrace.activation "setForegroundOrRestore-after" hwnd (fun () -> "")
            VirtualDesktopTrace.handover (fun () ->
                sprintf "switch-activation-return strip=%X elapsedMs=%.3f" (this.ts.hwnd.ToInt64()) activation.Elapsed.TotalMilliseconds)
#endif
            // SetForegroundWindow already raises a successfully activated target.
            // Avoid a second cross-process activation while the shell switches.
            if preview.IsNone && not (defaultArg drag false) then
#if DEBUG
                let raising = Stopwatch.StartNew()
                if TabRevertTrace.level > 0 then
                    TabRevertTrace.activation "bringToTop-before" hwnd (fun () -> "")
#endif
                if canContinue() && not raisedWithAttachedInput then window.bringToTop()
                if canContinue() then this.observeTabActivationForeground(WinUserApi.GetForegroundWindow())
#if DEBUG
                if TabRevertTrace.level > 0 then
                    TabRevertTrace.activation "bringToTop-after" hwnd (fun () -> "")
                VirtualDesktopTrace.handover (fun () ->
                    sprintf "switch-raise-return strip=%X elapsedMs=%.3f" (this.ts.hwnd.ToInt64()) raising.Elapsed.TotalMilliseconds)
#endif
            if canContinue() then this.bringToTop(hwnd)
            if canContinue() then
                tabActivationRetryReady <- true
                if defaultArg drag false then
                    this.applyDragStack("drop-activate", [hwnd], WindowHandleTypes.HWND_TOP)
                else this.repairStripZorder("tab-activate")

    member this.onTabMoved(hwnd, index) =
        // Sync pinned state to global after drag-based auto-pin/unpin
        Services.program.setWindowPinned(hwnd, this.ts.isPinned(Tab(hwnd)))
        movedEvent.Trigger(hwnd, index)

    member x.exited = exitedEvent.Publish
    member this.lockChanged = lockChangedEvent.Publish
    member this.bounds = boundsExport :> ICellOutput<_>
    member this.isForeground = isForegroundExport :> ICellOutput<_>
    member this.zorder = zorderExport :> ICellOutput<_>
    member this.added = addedEvent.Publish
    member this.moved = movedEvent.Publish
    member this.foregroundChanged = foregroundEvent.Publish
    member this.flash = flashEvent.Publish
    member this.removed = removedEvent.Publish
    member this.visualOrder = this.ts.visualOrder.map(fun(Tab(hwnd)) -> hwnd)


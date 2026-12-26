namespace Bemo
open System
open System.Collections
open System.Drawing
open System.Drawing.Drawing2D
open System.Drawing.Imaging
open System.Reflection
open System.IO
open System.Windows.Forms
open Bemo.Win32.Forms

module private StripComposition =
    [<System.Runtime.InteropServices.DllImport("dwmapi.dll")>]
    extern int DwmFlush()

// Keep tooltip display and mouse interaction from activating the window.
type TabTooltipForm() =
    inherit Form()
    override this.ShowWithoutActivation = true
    override this.CreateParams =
        let parameters = base.CreateParams
        parameters.ExStyle <- parameters.ExStyle ||| WindowsExtendedStyles.WS_EX_NOACTIVATE
        parameters

// The strip owns capture; the group supplies its existing placement operations.
type TitleBarDragSession = {
    move: Pt -> bool
    // Cancellation restores placement; only a button release commits a drop.
    finish: bool * bool -> unit
}

type ITabStripMonitor =
    abstract member titleBarDrag : TabEdges.Edge * Pt * int -> TitleBarDragSession option
    abstract member titleBarDoubleClick : unit -> unit
    // A right click on the bar itself: its edge, its rectangle and the pointer, on the screen.
    abstract member titleBarMenu : TabEdges.Edge * Rect * Pt -> unit
    abstract member titleBarResizeAllowed : bool
    abstract member beforeToolButtonClick : AddTabButton.Slot * MouseButton -> unit
    abstract member groupMenuClick : Pt -> unit
    abstract member toolButtonClick : TabEdges.Edge * AddTabButton.Slot * MouseButton * Pt -> unit
    // A click on the group's close-all button (AddTabButton.CloseAll).
    abstract member closeAllClick : MouseButton * Pt -> unit
    // A click on an add-tab button: the mouse button, the edge of the strip,
    // the group of tabs the button stands after, and where a menu goes.
    abstract member addTabClick : MouseButton * TabEdges.Edge * TabAlign * Pt -> unit
    abstract member tabClick : (MouseButton * Tab * TabPart * MouseAction * Pt) -> unit
    abstract member tabActivate : (Tab) -> unit
    abstract member wheelSwitch : int -> unit
    abstract member tabClose : Tab -> unit
    abstract member tabPin : Tab -> unit
    abstract member tabMoved : Tab * int -> unit
    abstract member windowMsg : Win32Message -> unit

// Owns only the final strip bitmap. Window.update borrows it synchronously;
// its temporary composite and native HBITMAP are released before returning.
// A failed render leaves the previous entry intact so the next update retries.
type StripRenderCache() =
    let mutable cached : ((string * obj) list * Img) option = None
#if DEBUG
    let mutable changedKeys : string list = []
    member this.ChangedKeys = changedKeys
#endif
    member this.Get(key, render: unit -> Img) =
        match cached with
        | Some(previous, image) when previous = key -> image, false
        | previous ->
            let image = PerfTrace.time "stripRender" render
#if DEBUG
            changedKeys <- key |> List.choose (fun (name, value) ->
                if previous |> Option.forall (fun (old, _) -> List.tryFind (fst >> (=) name) old <> Some(name, value)) then Some name else None)
            for name, value in key do
                if previous |> Option.forall (fun (old, _) -> List.tryFind (fst >> (=) name) old <> Some(name, value)) then
                    PerfTrace.count ("stripCause." + name)
#endif
            cached <- Some(key, image)
            previous |> Option.iter (fun (_, old) -> old.bitmap.Dispose())
            image, true
    member this.Clear() =
        let old = cached
        cached <- None
        old |> Option.iter (fun (_, image) -> image.bitmap.Dispose())
    interface IDisposable with
        member this.Dispose() = this.Clear()

/// How the strip of an edge other than the top is drawn where it has been
/// placed (TabEdgeLayout.place): inside the window or outside it, and, on a
/// left or right edge, as rows written across or as tabs written upwards.
type EdgeDraw = {
    inside: bool
    across: bool
}

/// The rows of a left or right strip written across as they are drawn now:
/// the view they are shown in along the strip (between the scroll buttons,
/// when there are any), how far they are scrolled, and each row with the
/// column it starts at, where it starts along the strip in the strip
/// window's coordinates, and the sprite that draws it.
type AcrossLayout = {
    rows: TabEdgeLayout.Rows
    viewStart: int
    viewLength: int
    scroll: int
    button: int
    count: int
    stripWidth: int
    stripLength: int
    layoutLength: int
    // In the order they are drawn, the topmost first.
    placed: (Tab * int * int * AcrossTabSprite<Tab>) list
    hiddenBefore: int
    hiddenAfter: int
    } with
    member this.rowOf (tab: Tab) =
        this.placed |> List.tryPick (fun (t, x, y, s) -> if t = tab then Some(x, y, s) else None)

    member this.tryHit (pt: Pt) : (Tab * int * int * AcrossTabSprite<Tab>) option =
        if pt.x < 0 || pt.x >= this.stripWidth ||
           pt.y < this.viewStart || pt.y >= this.viewStart + this.viewLength then None
        else
            // As on the top strip, overlap midpoints own rectangular regions.
            // Drawing order only resolves visible controls after ownership.
            let starts = this.placed |> List.map (fun (tab, _, y, _) -> tab, y)
            match this.placed with
            | [] -> None
            | (_, _, _, sprite) :: _ ->
                let isBox = TabShape.isBox sprite.appearance.tabShape
                let inset = float(TabShape.boxInset sprite.band)
                let leading = if isBox then inset else 0.0
                let trailing = if isBox then inset else max 0.0 (float this.rows.overlap / 2.0)
                let hit = TabEdgeLayout.rowAt this.rows starts leading trailing pt.y
                let owned = hit |> Option.bind (fun tab -> this.placed |> List.tryFind (fun (t, _, _, _) -> t = tab))
                match owned with
                | None when TabShape.normalize sprite.appearance.tabShape = TabShape.rounded ->
                    // Rounded feet at group ends follow the top strip's fallback.
                    this.placed |> List.tryFind (fun (_, x, y, row) ->
                        let hasBefore = starts |> List.exists (fun (_, s) -> s < y && y - s <= this.rows.pitch)
                        let hasAfter = starts |> List.exists (fun (_, s) -> s > y && s - y <= this.rows.pitch)
                        (not hasBefore || not hasAfter) && row.containsOutline(Pt(pt.x - x, pt.y - y), true))
                | _ -> owned

    member this.partAt (pt: Pt) =
        this.tryHit pt |> Option.map (fun (tab, x, y, sprite) ->
            let part = sprite.partAt(Pt(pt.x - x, pt.y - y))
            let resolved =
                if TabShape.needsOutlineHit sprite.appearance.tabShape && part <> TabBackground then
                    let visible =
                        this.placed |> List.tryFind (fun (other, ox, oy, row) ->
                            row.containsOutline(Pt(pt.x - ox, pt.y - oy), other <> tab))
                    if (visible |> Option.map (fun (other, _, _, _) -> other)) = Some tab then part
                    else TabBackground
                else part
            tab, resolved)

type TabStrip(monitor:ITabStripMonitor) as this =
    let Cell = CellScope(false, true)
    let renderCache = new StripRenderCache()
    let mutable destroyed = false
    let mutable wheelRemainder = 0
    let mutable wheelEnabled = false
#if DEBUG
    let mutable contentSource = "cells"
    let mutable lastContentSource = "initial"
    let mutable paintReason = "initial"
#endif
    let mutable contentHold : (Tab option * List2<Tab> * Tab list) option = None
#if DEBUG
    let mutable paintSequence = 0L
#endif
    let mutable heldDesktopShared : Set<IntPtr> = Set.empty
#if DEBUG
    let mutable paintedDimmed : Tab list = []
    let mutable paintedShared : IntPtr list = []
#endif
    let systemAppearanceCell = Cell.create(0)
    let mutable lastPresentation : (Img * Pt * byte) option = None
    // TabGlass.generation when the strip was last shown, so a new wallpaper
    // redraws the glass even if the strip itself has not changed.
    let mutable lastGlass = 0
    let mutable glassSubscription : IDisposable option = None
    let mutable hostStripSubscription : IDisposable option = None
    let edgePresentations = System.Collections.Generic.Dictionary<TabEdges.Edge, byte[] * Rectangle list * Pt * Sz * byte * (int * (Color * Color) option)>()
    let edgePixelBuffers = System.Collections.Generic.Dictionary<TabEdges.Edge, byte[]>()
    let _os = OS()
    let taskbar = _os.getTaskbar()
    let tabMovedEvent = Event<_>()
    let orderChangedEvent = Event<string>()
    let contentBoundsCell = Cell.create(Rect())
    let appearanceCell = Cell.create(None)
    let foregroundCell = Cell.create(None:Tab option)
    let prevForegroundCell = Cell.create(None)
    let sizeCell = Cell.create(Sz.empty)
    let locationCell = Cell.create(Pt.empty)
    // DPI scale of the monitor the strip is currently placed on (1.0 = 100%),
    // refreshed from every setPlacement. The process is Per-Monitor-V2 aware,
    // so the strip's bitmap is presented 1:1 on that monitor and every
    // self-drawn size has to be multiplied by this factor to keep its former
    // apparent size. It replaces the old non-integer-DPI draw correction: with
    // no OS bitmap stretch left there is no drift to compensate for.
    let scaleCell = Cell.create(1.0)
    let visualOrderCell = Cell.create(List2())
    let zorderCell = Cell.create(List2())
    let visibleCell = Cell.create(false)
#if DEBUG
    let mutable desktopNoticeTickValue : uint32 option = None
#endif
    let transparentCell = Cell.create(true)
    let showInsideCell = Cell.create(false)
    let isInAltTabCell = Cell.create(false)
    let pinnedTabsCell = Cell.create(Set2<Tab>())
    // Thread-safe snapshot of pinned tabs for cross-thread reads (e.g., save from main thread)
    [<VolatileField>]
    let mutable pinnedTabsSnapshot = Set2<Tab>()
    // Thread-safe snapshot of the on-screen visual order. GroupInfo's
    // windowsCell mirror misses reorders done by normalizeVisualOrder
    // (pin/unpin/align), so cross-thread readers that need the REAL order
    // (save, closed-tab recording) must use this instead.
    [<VolatileField>]
    let mutable visualOrderSnapshot = List2<Tab>()
    // Selected tabs (multi-select via Shift/Ctrl click). The active tab is
    // never part of this set — it is the implicit primary action target.
    let selectedTabsCell = Cell.create(Set2<Tab>())
    // Tabs of windows that are on another virtual desktop.
    let dimmedTabsCell = Cell.create(Set2<Tab>())
    let centeredEdgesCell = Cell.create(Set.empty<TabEdges.Edge>)
    [<VolatileField>]
    let mutable centeredEdgesSnapshot = Set.empty<TabEdges.Edge>
    let tabAlignmentCell = Cell.create(Map2<Tab, TabAlign>())
    [<VolatileField>]
    let mutable tabAlignmentSnapshot = Map2<Tab, TabAlign>()
    let defaultAlignmentCell = Cell.create(TopRight)
    let alignment = Cell.create(TopRight)
    let buttonModesCell = Cell.create(TabButtonPolicy.activeOnly, TabButtonPolicy.activeOnly)
    // The edges whose strip shows add-tab buttons (AddTabButton), as the
    // settings have them; an edge tabs may not use shows none.
    let titleBarEnabledCell = Cell.create(TabEdgeSettings.showTitleBar Services.settings.root)
    let titleBarOverrideCell = Cell.create(None: bool option)
    let titleBarOverrideSnapshot = titleBarOverrideCell.createSnapshot()
    let toolButtonsCell = Cell.create(TabEdgeSettings.toolButtons (Newtonsoft.Json.Linq.JObject()))
    let toolButtonOverrideCell = Cell.create(None: string option)
    let toolButtonOverrideSnapshot = toolButtonOverrideCell.createSnapshot()
    let addTabEdgesCell = Cell.create(Set.empty<TabEdges.Edge>)
    // Configured edge/end pairs; occupied bands determine visibility.
    let addTabHoverCell = Cell.create(None : (TabEdges.Edge * AddTabButton.Slot) option)
    let mutable titleBarDrag : (Window * TitleBarDragSession) option = None
    let mutable titleBarUpdating = false
    // The edge whose free bar space took the last left press. Closing the last
    // tab twice in a row must not count as a double click on the bar.
    let mutable titleBarPressEdge : TabEdges.Edge option = None
    let mutable titleBarMenuPress : TabEdges.Edge option = None
    let titleBarTimer = new Timer(Interval = 16)
    let mutable addTabPress : (TabEdges.Edge * AddTabButton.Slot * MouseButton) option = None
    let capturedCell = Cell.create(None : Option<Tab*TabPart>)
    let hoverCell = Cell.create(None : Option<Tab*TabPart>)
    // Where the last mouse move was: the edge and the point as the strip got
    // them, and the cursor on the screen.
    let mutable hoverActivateLast : (TabEdges.Edge * Pt * System.Drawing.Point) option = None
    let slideCell = Cell.create(None)
    // Multi-tab drag group: set by the decorator on drag begin to the
    // contiguous selected range (in visualOrder). The first element is the
    // pivot (= slide.tab). Cleared on drag end.
    let dragGroupCell = Cell.create<Tab list>([])
    let ptCell = Cell.create(None)
    let tabInfoCell = Cell.create(Map2():Map2<Tab,TabInfo>)
    let layeredWindowCell = Cell.create(None)
    let eventHandlersCell = Cell.create(Set2())
    let tabBgColor = Cell.create(Map2())
    let tabFillColor = Cell.create(Map2() : Map2<Tab, Color>)
    let tabUnderlineColor = Cell.create(Map2() : Map2<Tab, Color>)
    let tabBorderColor = Cell.create(Map2() : Map2<Tab, Color>)
    // Thread-safe snapshots for cross-thread reads
    [<VolatileField>]
    let mutable tabFillColorSnapshot = Map2<Tab, Color>()
    [<VolatileField>]
    let mutable tabUnderlineColorSnapshot = Map2<Tab, Color>()
    [<VolatileField>]
    let mutable tabBorderColorSnapshot = Map2<Tab, Color>()
    let hwndRef = ref IntPtr.Zero
    // ----- Tabs on the other edges (four-edge tabs, TabEdges) -----
    // This strip holds the whole group: every tab, its order, pin and
    // alignment, and here its edge. Its own window draws the top edge's
    // tabs, and its handle stays the group's; each other edge has a window of
    // its own (edgeWindows) that draws that edge's tabs from the same state.
    //
    // Only a tab NOT on the top edge has an entry. While the top edge is the
    // only one the map stays empty, and every path that tests it runs as it
    // did before there were edges.
    let tabEdgeCell = Cell.create(Map2<Tab, TabEdges.Edge>())
    [<VolatileField>]
    let mutable tabEdgeSnapshot = Map2<Tab, TabEdges.Edge>()
    // The edge a tab was on when it left the strip, for a close that is
    // recorded from another thread after the tab has gone.
    [<VolatileField>]
    let mutable departedEdgeSnapshot = Map2<Tab, TabEdges.Edge>()
    let allowedEdgesCell = Cell.create(TabEdges.topOnly)
    let edgeWindows = System.Collections.Generic.Dictionary<TabEdges.Edge, IWindow>()
    let edgeHwndsSnapshot = PublishedSnapshot<IntPtr list>([])
    // Where each other edge's strip goes on screen, and the appearance and
    // scale it is drawn with there (setEdgePlacement).
    let edgePlacementCell = Cell.create(Map.empty<TabEdges.Edge, Rect * TabAppearanceInfo * float>)
    // How each other edge's strip is drawn there; an edge placed without it
    // is drawn outside, written upwards.
    let edgeDrawCell = Cell.create(Map.empty<TabEdges.Edge, EdgeDraw>)
    let textBottomInsideCell = Cell.create(Map.empty<TabEdges.Edge, bool>)
    let edgeDefaultAlignments = Cell.create(Map.empty<TabEdges.Edge, TabAlign>)
    // How far the rows of a strip written across are scrolled, in device
    // pixels along it (clamped where it is used).
    let edgeScrollCell = Cell.create(Map.empty<TabEdges.Edge, int>)
    // The edge whose window the mouse is in: the point in ptCell is that
    // window's.
    let mouseEdgeCell = Cell.create(TabEdges.Edge.Top)
    // Empty allowed edges keep an invisible hit surface during a drag.
    let receivingCell = Cell.create(false)
    let destroyingEvent = Event<unit>()
    let isShrunkCell = Cell.create(false)
    let shrunkEdgesCell = Cell.create(Set.empty<TabEdges.Edge>)
    let dragScrollInterval = 180
    let mutable lastDragScroll = -int64 dragScrollInterval
    let dragScrollTimer = new Timer(Interval = dragScrollInterval)
    let mutable wheelRemainders = Map.empty<TabEdges.Edge, int>
    let mutable dragScrollTarget : (TabEdges.Edge * Pt) option = None
    // Tooltip implementation
    let preview = new TabPreview()
    let previewTimer = new Timer()
    let mutable previewTab: Tab option = None
    let mutable previewReady = false
    let mutable shownTooltipTab: Tab option = None
    let mutable previewWarm = false
    let dismissPreview() =
        previewTimer.Stop()
        preview.Dismiss()
        previewTab <- None
        previewWarm <- false
        previewReady <- false
    let tooltipForm = new TabTooltipForm()
    let tooltipLabel = new Label()
    let tooltipTimer = new Timer(Interval = 500)
    // Polling fallback for stuck tooltips: WM_MOUSELEAVE does not always fire
    // (e.g. when the cursor glides off the leftmost tab along a screen edge
    // and then moves further), which would otherwise leave the tooltip
    // permanently on screen. While the tooltip is visible, this re-checks the
    // real cursor position on a short interval and force-hides the tooltip
    // once the cursor has actually left the strip's tooltip hit area.
    let tooltipHideTimer = new Timer(Interval = 200)
    let lastToolTipTab = ref None
    let pendingTooltipTab = ref None
    let mutable tooltipDragActive = false
    let dismissTooltip() =
        tooltipTimer.Stop()
        pendingTooltipTab := None
        lastToolTipTab := None
        shownTooltipTab <- None
        dismissPreview()
        tooltipForm.Visible <- false
    // Tooltip metrics are scaled per strip (see this.scale), not from the
    // system DPI as before: on a desktop whose primary monitor is scaled, the
    // old Graphics.FromHwnd(IntPtr.Zero) reading made tooltips on the 100%
    // monitors 1.5x too wide as well.
    let tooltipBaseMaxWidth = 500

    let isMouseOverExport = Cell.export <| fun() ->
        hoverCell.value.IsSome || addTabHoverCell.value.IsSome

    let hoveredEdgeExport = Cell.export <| fun() ->
        match addTabHoverCell.value with
        | Some(edge, _) -> Some edge
        | None -> if hoverCell.value.IsSome then Some mouseEdgeCell.value else None

    let occupiedEdgesCached = Cell.cache <| fun () ->
        visualOrderCell.value.list
        |> List.map (fun tab -> tabEdgeCell.value.tryFind(tab) |> Option.defaultValue TabEdges.Edge.Top)
        |> Set.ofList

    let shownEdgesExport = Cell.export <| fun() -> Set.ofList this.shownEdges, this.occupiedEdges

    let insideHideEdgesExport = Cell.export <| fun() ->
        if TabEdges.isTopOnly allowedEdgesCell.value then
            Set.empty
        else
            TabEdges.priority
            |> List.filter (fun edge ->
                this.isInsideOn edge &&
                this.edgeShown edge)
            |> Set.ofList

    let addEvent(evt,handler) =
        eventHandlersCell.map(fun s -> s.add(_os.setSingleWinEvent evt handler))
    do
        // Direct events cross CellScope boundaries; dependency tracking cannot.
        (tabEdgeCell :> ICellOutput<_>).changed.Add(fun () -> orderChangedEvent.Trigger("edge"))
        (pinnedTabsCell :> ICellOutput<_>).changed.Add(fun () -> orderChangedEvent.Trigger("pin"))
        titleBarTimer.Tick.Add(fun _ -> this.updateTitleBarDrag())
        dragScrollTimer.Tick.Add(fun _ ->
            match dragScrollTarget with
            | Some(edge, pt) when (Control.MouseButtons &&& MouseButtons.Left) <> MouseButtons.None ->
                let now = System.Diagnostics.Stopwatch.GetTimestamp() * 1000L / System.Diagnostics.Stopwatch.Frequency
                this.dragScrollAcross(edge, pt, now)
            | _ -> this.stopDragScroll())
        addEvent(WinEvent.EVENT_SYSTEM_SWITCHSTART, fun(hwnd) -> isInAltTabCell.set(true))
        addEvent(WinEvent.EVENT_SYSTEM_SWITCHEND, fun(hwnd) -> isInAltTabCell.set(false))
        
        // Initialize tooltip with Windows 10/11 dark theme style
        tooltipForm.FormBorderStyle <- FormBorderStyle.None
        tooltipForm.ShowInTaskbar <- false
        tooltipForm.StartPosition <- FormStartPosition.Manual
        tooltipForm.BackColor <- TooltipColors.darkBackground // Dark gray background
        tooltipForm.AutoSize <- false  // Manual size control
        tooltipForm.Padding <- new Padding(8, 8, 8, 8) // Equal padding on all sides (rescaled per monitor on show)
        // Size and font are computed in device pixels for the strip's monitor;
        // WinForms must not apply its own scaling on top of them.
        tooltipForm.AutoScaleMode <- AutoScaleMode.None
        // Form.TopMost makes Framework SetVisibleCore explicitly focus the form.
        // Raise it through native makeTopMost instead, which uses SWP_NOACTIVATE.
        // Set form opacity for modern look
        tooltipForm.Opacity <- 0.95
        
        tooltipLabel.ForeColor <- TooltipColors.darkForeground
        tooltipLabel.BackColor <- TooltipColors.darkBackground
        tooltipLabel.Font <- SystemFonts.MenuFont // replaced with the DPI-scaled font on show
        tooltipLabel.TextAlign <- ContentAlignment.TopLeft  // Top-left aligned for proper wrapping
        tooltipLabel.AutoSize <- false  // Keep false for proper width control
        tooltipLabel.MaximumSize <- new Size(tooltipBaseMaxWidth, 0)
        tooltipLabel.Dock <- DockStyle.Fill  // Fill the parent container
        tooltipLabel.Parent <- tooltipForm
        
        // Rounded corners. The region follows the size, not the paint: setting
        // it inside Paint makes the window repaint again, and a paint could
        // then leave the padding unfilled (black) around the label.
        tooltipForm.SizeChanged.Add(fun _ ->
            let rect = new Rectangle(0, 0, tooltipForm.Width - 1, tooltipForm.Height - 1)
            use path = new GraphicsPath()
            let radius = Dpi.px scaleCell.value 4
            path.AddArc(rect.X, rect.Y, radius * 2, radius * 2, 180.0f, 90.0f)
            path.AddArc(rect.Right - radius * 2, rect.Y, radius * 2, radius * 2, 270.0f, 90.0f)
            path.AddArc(rect.Right - radius * 2, rect.Bottom - radius * 2, radius * 2, radius * 2, 0.0f, 90.0f)
            path.AddArc(rect.X, rect.Bottom - radius * 2, radius * 2, radius * 2, 90.0f, 90.0f)
            path.CloseFigure()
            let previous = tooltipForm.Region
            tooltipForm.Region <- new Region(path)
            if not (isNull previous) then previous.Dispose()
            tooltipForm.Invalidate(true)
        )
        
        tooltipForm.VisibleChanged.Add(fun _ ->
            if not tooltipForm.Visible then
                shownTooltipTab <- None
                dismissPreview())

        previewTimer.Tick.Add(fun _ ->
            previewTimer.Stop()
            previewReady <- true
            previewTab |> Option.iter this.showPreview)

        tooltipTimer.Tick.Add(fun _ ->
            tooltipTimer.Stop()
            match !pendingTooltipTab with
            | Some(tab) when this.tooltipEligible ->
                this.updateTooltipTarget(tab, this.hitForTooltipTab)
                pendingTooltipTab := None
            | Some _ -> dismissTooltip()
            | None -> ()
        )

        tooltipHideTimer.Tick.Add(fun _ ->
            PerfTrace.time "tooltipHideTick" (fun () ->
                this.validatePreview()
                this.tryHideTooltipIfCursorLeft()
                this.validateHoverAgainstCursor()))
        tooltipHideTimer.Start()
        
        layeredWindowCell.value <-
            let style = WindowsStyles.WS_POPUP
            let styleExe =
                WindowsExtendedStyles.WS_EX_LAYERED ||| 
                WindowsExtendedStyles.WS_EX_TOOLWINDOW
            Some(_os.createWindow (SwitchCursor.wrap this.wndProc) style styleExe)
        hwndRef := layeredWindowCell.value.Value.hwnd
        
        isMouseOverExport.init()
        hoveredEdgeExport.init()
        insideHideEdgesExport.init()
        shownEdgesExport.init()

        // Sync pinned tabs snapshot for thread-safe cross-thread reads
        Cell.listen <| fun() ->
            pinnedTabsSnapshot <- pinnedTabsCell.value
        Cell.listen <| fun() ->
            centeredEdgesSnapshot <- centeredEdgesCell.value
            tabAlignmentSnapshot <- tabAlignmentCell.value
        Cell.listen <| fun() ->
            visualOrderSnapshot <- visualOrderCell.value
        Cell.listen <| fun() ->
            tabEdgeSnapshot <- tabEdgeCell.value

        // Sync tab color snapshots for thread-safe cross-thread reads
        Cell.listen <| fun() ->
            tabFillColorSnapshot <- tabFillColor.value
        Cell.listen <| fun() ->
            tabUnderlineColorSnapshot <- tabUnderlineColor.value
        Cell.listen <| fun() ->
            tabBorderColorSnapshot <- tabBorderColor.value

        let invoker = InvokerService.invoker
        this.refreshWheelSettings()
        Services.settings.notifyValue "enableWheelSwitchTab" (fun _ ->
            invoker.tryAsyncInvoke(fun () -> if not destroyed then this.refreshWheelSettings()) |> ignore)
        glassSubscription <- Some(TabGlass.subscribeChanged (fun () ->
            try
                invoker.tryAsyncInvoke(fun () -> if not destroyed then this.update()) |> ignore
            with _ -> ()))
        hostStripSubscription <- Some(TabGlassHost.subscribeStrip invoker (fun hwnd ->
            try
                invoker.tryAsyncInvoke(fun () ->
                    if not destroyed then
                        if hwnd = this.hwnd then
                            lastPresentation <- None
                            this.update()
                        else
                            match edgeWindows |> Seq.tryFind (fun kv -> kv.Value.hwnd = hwnd) with
                            | Some kv ->
                                edgePresentations.Remove kv.Key |> ignore
                                this.updateEdgeWindows()
                            | None -> ()) |> ignore
            with _ -> ()))
        // Observe the same rectangles used by drawing and hit testing. This tracks
        // every layout dependency, including size, DPI, placement and dragging.
        // Never mutate hover Cells from a computation or rendering listener.
        // Dispatch the captured layout to the owner after computations unwind;
        // a transient disappearance still cancels input even if the band returns.
        let mutable previousButtons = Set.empty
        Cell.listen <| fun() ->
            let buttons =
                // listen evaluates immediately, before the decorator supplies appearance.
                // Read the Cell even while uninitialized so setting it wakes this listener.
                if appearanceCell.value.IsNone then Set.empty
                else
                    TabEdges.priority |> List.collect (fun edge ->
                        this.addButtonsOn edge |> List.choose (fun (slot, rect) ->
                            if rect.Width > 0 && rect.Height > 0 then Some(edge, slot) else None))
                    |> Set.ofList
            if previousButtons <> buttons then
                previousButtons <- buttons
                invoker.tryAsyncInvoke(fun () ->
                    if not destroyed then this.clearStaleButtonInput(buttons)) |> ignore
        Cell.listen <| fun() ->
            this.update()
       
    member private this.refreshWheelSettings() =
        let read key = Services.settings.getValue key |> unbox<bool>
        wheelEnabled <- read "enableWheelSwitchTab"
        wheelRemainder <- 0
        for hwnd in this.hwnd :: this.edgeHwnds do
            WheelSwitchTargets.set hwnd wheelEnabled

    member private this.wheelSwitch(delta) =
        if DialogState.isSwitching() then true
        elif wheelEnabled then
            dismissPreview()
            let steps, remainder = WheelSwitchTab.accumulate wheelRemainder delta
            wheelRemainder <- remainder
            if steps <> 0 then monitor.wheelSwitch steps
            true
        else
            wheelRemainder <- 0
            false

    member private this.nativeWheelSwitch(msg: Win32Message) =
        if not wheelEnabled then false else
        let bits = int64 msg.wParam
        // A focused/captured receiver must not consume input outside its strip.
        let hit = WinUserApi.WindowFromPoint(msg.lParam.location.POINT)
        if hit = msg.hwnd then
            this.wheelSwitch(int (int16 ((bits >>> 16) &&& 0xFFFFL)))
        else false

    member private this.inAltSwitch = isInAltTabCell.value

    member private this.layeredWindow = layeredWindowCell.value.Value
    member private this.os = _os
    member private this.window : Window = this.os.windowFromHwnd(this.hwnd)
    member private this.pt = ptCell.value.Value
    member private this.ptScreen = this.window.ptToScreen(this.pt)
    member private this.setPt = ptCell.set

    member private this.size : Sz = sizeCell.value

    member this.showInside = showInsideCell.value

    // DPI scale of the monitor the strip is placed on. Every hand-drawn size
    // in the strip is written as a 96-dpi design unit and multiplied by this.
    member this.scale = scaleCell.value

    // Which of the window's two published icons to use as the drawing source.
    //
    // Above 100% the icon box is bigger than 16 px, so the small icon would
    // have to be enlarged and would stay soft while everything around it is
    // finally crisp; the big icon (usually 32 px) is the better source, and
    // ScaledIcon then asks Windows for the exact box size from the underlying
    // resource. A window that publishes no big icon gets the shared
    // SystemIcons.Application instance from Window.icon - detected by
    // reference, so such windows keep their real small icon instead of being
    // silently replaced by the generic one.
    member private this.tabIcon (ti: TabInfo) = this.tabIconAt this.scale ti

    member private this.tabIconAt (scale: float) (ti: TabInfo) =
        let isGeneric (icon: Icon) = Object.ReferenceEquals(icon, SystemIcons.Application)
        if isGeneric ti.iconBig then ti.iconSmall
        elif isGeneric ti.iconSmall then ti.iconBig
        elif scale > 1.0 then ti.iconBig
        else ti.iconSmall

    // ----- edges -----

    /// The edge a tab is on; the top edge unless the map says otherwise.
    member this.edgeOf (tab: Tab) =
        match tabEdgeCell.value.tryFind(tab) with
        | Some(edge) -> edge
        | None -> TabEdges.Edge.Top

    /// The same for another thread (a save, a closed tab being recorded),
    /// and for a tab that has just left: the edge it was on. A tab that is
    /// in the strip is answered from where it is now and nothing else - a
    /// record of an earlier departure must not outlive its return.
    member this.edgeOfThreadSafe (tab: Tab) =
        match tabEdgeSnapshot.tryFind(tab) with
        | Some(edge) -> edge
        | None when visualOrderSnapshot.any((=) tab) -> TabEdges.Edge.Top
        | None ->
            match departedEdgeSnapshot.tryFind(tab) with
            | Some(edge) -> edge
            | None -> TabEdges.Edge.Top

    /// Whether any tab is on an edge other than the top. False all the time
    /// while the top edge is the only one.
    member private this.hasOtherEdges = not tabEdgeCell.value.items.isEmpty

    /// One edge's tabs in their order. The top edge with no tab anywhere else
    /// is the whole list, the very value it always was.
    member this.bandOf (edge: TabEdges.Edge) : List2<Tab> =
        if this.hasOtherEdges then visualOrderCell.value.where(fun t -> this.edgeOf t = edge)
        elif edge = TabEdges.Edge.Top then visualOrderCell.value
        else List2()

    member private this.occupiedEdges =
        // Register dependencies on cache hits too; Cell caches do not forward them.
        visualOrderCell.value |> ignore
        tabEdgeCell.value |> ignore
        occupiedEdgesCached()

    member this.hasTabsOn edge = Set.contains edge this.occupiedEdges

    member this.edgesInUse =
        let occupied = this.occupiedEdges
        TabEdges.priority |> List.filter (fun edge -> Set.contains edge occupied)

    member this.edgeShown edge =
        TabEdgeSettings.edgeShown this.allowedEdges this.effectiveToolButtons this.occupiedEdges edge

    member this.shownEdges =
        TabEdgeSettings.shownEdges this.allowedEdges this.effectiveToolButtons this.occupiedEdges
    member this.shownEdgesOutput = shownEdgesExport :> ICellOutput<_>

    // ----- the close-all button (AddTabButton.CloseAll) -----
    //
    // The close-all button shares drawing and input with add-tab buttons.
    // Its place is reserved outside the tab layout on the selected edge.

    member this.setToolButtons(settings: TabEdgeSettings.ToolButtons) =
        let settings = { settings with position = TabEdgeSettings.normalizeToolButtonPosition this.allowedEdges settings.position }
        this.batch (fun () ->
            let next = TabEdgeSettings.toolButtonOverrideAfterChange toolButtonsCell.value.position settings.position toolButtonOverrideCell.value
            if toolButtonOverrideCell.value <> next then toolButtonOverrideCell.set(next)
            if toolButtonsCell.value <> settings then toolButtonsCell.set(settings))

    member this.toolButtonsPositionThreadSafe = toolButtonOverrideSnapshot.value
    member this.toolButtonsOverride = toolButtonOverrideCell.value
    member this.setToolButtonsOverride(position: string option) =
        toolButtonOverrideCell.set(TabEdgeSettings.inheritToolButtonOverride position
            |> Option.map (TabEdgeSettings.normalizeToolButtonPosition this.allowedEdges))

    member this.toolButtonsPosition = this.effectiveToolButtons.position

    member this.setToolButtonsPosition(position: string) =
        if TabEdgeSettings.toolButtonPositionEnabled this.allowedEdges position then
            toolButtonOverrideCell.set(Some position)

    member private this.effectiveToolButtons : TabEdgeSettings.ToolButtons =
        TabEdgeSettings.effectiveToolButtons toolButtonsCell.value toolButtonOverrideCell.value

    member private this.toolButtonEdge =
        TabEdgeSettings.toolButtonEdge this.effectiveToolButtons this.occupiedEdges
        |> Option.filter (TabEdges.isAllowed this.allowedEdges)

    member this.setTitleBarEnabled(enabled) =
        this.batch (fun () ->
            let next = TabEdgeSettings.titleBarOverrideAfterChange titleBarEnabledCell.value enabled titleBarOverrideCell.value
            if titleBarOverrideCell.value <> next then titleBarOverrideCell.set(next)
            if titleBarEnabledCell.value <> enabled then titleBarEnabledCell.set(enabled))

    member this.titleBarOverrideThreadSafe = titleBarOverrideSnapshot.value
    member this.titleBarOverride = titleBarOverrideCell.value
    member this.setTitleBarOverride(value: bool option) = titleBarOverrideCell.set(value)

    member this.titleBarRequested edge =
        let occupied = this.occupiedEdges
        let settings = this.effectiveToolButtons
        let position = if settings.position = "none" then "first" else settings.position
        this.anyTitleBarEnabled && TabEdges.isAllowed this.allowedEdges edge &&
        TabEdgeSettings.toolButtonEdge { settings with position = position } occupied = Some edge

    member this.anyTitleBarEnabled = defaultArg titleBarOverrideCell.value titleBarEnabledCell.value

    member this.titleBarOutside edge =
        TitleBarPolicy.outside (this.titleBarRequested edge) (this.isInsideOn edge)

    member private this.titleBarOn edge =
        this.titleBarOutside edge && slideCell.value.IsNone

    member private this.leadingToolSlots edge =
        if this.toolButtonEdge <> Some edge then []
        else
            let settings = this.effectiveToolButtons
            [ if settings.groupMenu then yield AddTabButton.GroupMenu
              if settings.settingsButton then yield AddTabButton.Settings
              if settings.snapPanelButton then yield AddTabButton.SnapPanel
              if settings.snapLeftButton then yield AddTabButton.SnapLeft
              if settings.snapRightButton then yield AddTabButton.SnapRight
              if settings.snapUpButton then yield AddTabButton.SnapUp
              if settings.snapDownButton then yield AddTabButton.SnapDown
              if settings.snapTopLeftButton then yield AddTabButton.SnapTopLeft
              if settings.snapTopRightButton then yield AddTabButton.SnapTopRight
              if settings.snapBottomLeftButton then yield AddTabButton.SnapBottomLeft
              if settings.snapBottomRightButton then yield AddTabButton.SnapBottomRight
              if settings.snapMaximizeButton then yield AddTabButton.SnapMaximize ]

    member private this.resolvedCloseAll =
        if toolButtonsCell.value.closeAll then
            this.toolButtonEdge |> Option.toList |> List.map (fun edge -> edge, edge = TabEdges.Edge.Right) |> Set.ofList
        else Set.empty

    member private this.clearStaleButtonInput(buttons: Set<TabEdges.Edge * AddTabButton.Slot>) =
        let missing target = not (Set.contains target buttons)
        Cell.beginUpdate()
        try
            match addTabHoverCell.value with
            | Some target when missing target -> addTabHoverCell.set(None)
            | _ -> ()
            match addTabPress with
            | Some(edge, slot, _) when missing (edge, slot) ->
                addTabPress <- None
                this.windowOf edge |> Option.iter (fun w -> if w.hasCapture then w.releaseCapture())
            | _ -> ()
        finally Cell.endUpdate()

    member this.hasCloseAllOn (edge: TabEdges.Edge) : bool =
        this.edgeShown edge &&
        (this.resolvedCloseAll |> Set.exists (fun (selected, _) -> selected = edge))

    // How long a button of an edge's strip wants to be: as long as the
    // strip's tabs are high - a square on every strip, a row written across
    // included. `size` is the strip's, along it and then across.
    member private this.buttonWanted (edge: TabEdges.Edge) (size: Sz) : int =
        if this.isAcross edge then
            match edgePlacementCell.value.TryFind(edge) with
            | Some((_, a, _)) -> min (max 1 (a.tabHeight - 1)) size.height
            | None -> 0
        else size.height - 1

    // Read appearance without asking for a layout: layout itself reserves these offsets.
    member private this.buttonOffsetsFor (edge: TabEdges.Edge) lengthOverride closeAll =
        let a =
            match edgePlacementCell.value.TryFind(edge) with
            | Some(_, appearance, _) when edge <> TabEdges.Edge.Top -> appearance
            | _ -> this.appearance
        let band = Dpi.px (this.scaleOn edge) TabShape.edgeBand
        let length, height, overlap =
            if this.isAcross edge then
                let margins = TabShape.sideMargins a.tabMaxWidth band
                let rows = TabEdgeLayout.rowsWithMargins (Dpi.px (this.scaleOn edge)) a.tabHeight a.tabOverlap margins
                rows.length, max 1 (this.logicalSizeOf edge).height, rows.overlap
            else defaultArg lengthOverride a.tabMaxWidth, max 1 (a.tabHeight - 1), a.tabOverlap
        let first, last = TabShape.buttonInsets a.tabShape length height band
        let insets =
            if not (TabEdges.runsHorizontally edge) && not (this.isAcross edge) && not (this.sideTextClockwise edge) then last, first
            else first, last
        let offsets = AddTabButton.offsets insets overlap
        if this.isAcross edge then
            // A scroll control, not a tab, borders each reserved button place.
            let size = this.logicalSizeOf edge
            let candidate = AddTabButton.layoutWithTools (this.buttonWanted edge size) size.width true
                                (this.addButtonsEnabledOn edge) (Set.contains (edge, true) closeAll)
                                (Set.contains (edge, false) closeAll) (this.leadingToolSlots edge) offsets
            let count = (this.bandOf edge).list.Length
            if count > 0 && (count - 1) * (length - overlap) + length > candidate.tabLength then 0, 0
            else offsets
        else offsets

    member private this.buttonLayout (edge: TabEdges.Edge) =
        let closeAll = this.resolvedCloseAll
        let size = this.logicalSizeOf edge
        let hasTabs = this.hasTabsOn edge
        let layout =
            AddTabButton.layoutWithTools (this.buttonWanted edge size) size.width hasTabs
                (this.addButtonsEnabledOn edge) (Set.contains (edge, true) closeAll)
                (Set.contains (edge, false) closeAll) (this.leadingToolSlots edge) (this.buttonOffsetsFor edge None closeAll)
            |> fun layout ->
                // Reserve grips before fitting; only unoccupied ends may expand.
                if this.titleBarOutside edge then
                    AddTabButton.withTitleGap (this.buttonWanted edge size) layout
                else layout
        let a =
            match edgePlacementCell.value.TryFind(edge) with
            | Some(_, appearance, _) when edge <> TabEdges.Edge.Top -> appearance
            | _ -> this.appearance
        let band = Dpi.px (this.scaleOn edge) TabShape.edgeBand
        let margins = TabShape.sideMargins a.tabMaxWidth band
        // Scroll controls own the ends of overflowing horizontal-text strips.
        let scrolling =
            if not (this.isAcross edge) then false else
            let rows = TabEdgeLayout.rowsWithMargins (Dpi.px (this.scaleOn edge)) a.tabHeight a.tabOverlap margins
            let count = (this.bandOf edge).list.Length
            count > 0 && (count - 1) * rows.pitch + rows.length > layout.tabLength
        if not hasTabs || scrolling then layout
        else
            if this.isAcross edge then
                AddTabButton.withEdgeInsets (this.isEdgeCentered edge) margins layout
            else
                let tabs = (this.bandOf edge).list
                let pinned tab = pinnedTabsCell.value.contains(tab)
                let pinnedCount = tabs |> List.filter pinned |> List.length
                let px = Dpi.px (this.scaleOn edge)
                let iconHeight = TabShape.iconHeight px (size.height - 1)
                let pinnedMin = float (px 18 + iconHeight + px 18)
                let pinnedMax = if a.tabPinnedTabWidthIcon then pinnedMin else max pinnedMin (float a.tabPinnedTabWidth)
                // Match the sprite's idle alignment groups and their order.
                let isStart tab =
                    if edge = TabEdges.Edge.Top then
                        tabAlignmentCell.value.tryFind(tab) |> Option.defaultValue TopLeft = TopLeft
                    else this.getTabAlign tab = TopLeft
                let startTabs, endTabs = List.partition isStart tabs
                let ordered = startTabs @ endTabs
                let firstPinned, lastPinned = pinned (List.head ordered), pinned (List.last ordered)
                let marginsAt area =
                    let pin, normal = AddTabButton.tabLengths area tabs.Length pinnedCount pinnedMax (float a.tabMaxWidth) (float a.tabOverlap)
                    let margin width = TabShape.sideMargins (int width) band |> fst
                    if slideCell.value.IsSome then
                        // A drag can change the endpoints; keep both types safe.
                        let smallest = if pinnedCount = 0 then normal elif pinnedCount = tabs.Length then pin else min pin normal
                        let m = margin smallest
                        m, m
                    else margin (if firstPinned then pin else normal), margin (if lastPinned then pin else normal)
                let maxMargins = TabShape.sideMargins (max a.tabMaxWidth (int pinnedMax)) band
                AddTabButton.withFittedEdgeInsets (this.isEdgeCentered edge) maxMargins marginsAt layout

    // Use the decorator placement for both tabs and empty-edge drop targets.
    member private this.placementOf (edge: TabEdges.Edge) : (Rect * TabAppearanceInfo * float) option =
        edgePlacementCell.value.TryFind(edge)

    member private this.closeButtonEnds (edge: TabEdges.Edge) =
        (this.buttonLayout edge).closeEnds

    member private this.closeButtonLength (edge: TabEdges.Edge) : int =
        (this.buttonLayout edge).closeReservation

    // How far along its strip an edge's layout starts in the strip's
    // window: past the close-all button's place where that is at the start.
    member private this.tabAreaStart (edge: TabEdges.Edge) : int =
        (this.buttonLayout edge).tabStart

    // A point of an edge's window, as the strip's layout has it.
    member private this.tabAreaPoint (edge: TabEdges.Edge) (pt: Pt) : Pt =
        let start = this.tabAreaStart edge
        if start = 0 then pt
        elif TabEdges.runsHorizontally edge then Pt(pt.x - start, pt.y)
        else Pt(pt.x, pt.y - start)

    // A rectangle of the picture of an edge's tabs, in the picture the
    // strip's window shows.
    member private this.offsetTabRect (edge: TabEdges.Edge) (r: Rectangle) : Rectangle =
        let start = this.tabAreaStart edge
        if start = 0 then r
        elif TabEdges.runsHorizontally edge then Rectangle(r.X + start, r.Y, r.Width, r.Height)
        else Rectangle(r.X, r.Y + start, r.Width, r.Height)

    // ----- add-tab buttons (AddTabButton) -----

    member private this.addButtonsEnabledOn (edge: TabEdges.Edge) =
        Set.contains edge addTabEdgesCell.value && TabEdges.isAllowed allowedEdgesCell.value edge

    /// The edges whose strip shows add-tab buttons, from the settings.
    member this.setAddTabEdges(edges: Set<TabEdges.Edge>) =
        if addTabEdgesCell.value <> edges then
            Cell.beginUpdate()
            addTabEdgesCell.set(edges)
            match addTabHoverCell.value with
            | Some(edge, _) when not (Set.contains edge edges) -> addTabHoverCell.set(None)
            | _ -> ()
            let pressed = addTabPress
            addTabPress <- None
            pressed |> Option.iter (fun (edge, _, _) ->
                this.windowOf edge |> Option.iter (fun w -> if w.hasCapture then w.releaseCapture()))
            Cell.endUpdate()

    member this.allowedEdges = allowedEdgesCell.value
    member this.allowedEdgesOutput = allowedEdgesCell :> ICellOutput<_>
    member this.hoveredEdge = hoveredEdgeExport :> ICellOutput<_>
    member this.insideHideEdges = insideHideEdgesExport :> ICellOutput<_>

    /// The edges tabs may use, as the settings file has them
    /// (TabEdgeSettings.allowedOf). Set before the other edges' windows are
    /// made, and again when the settings dialog changes them (then
    /// moveOffUnchecked takes the tabs off the edges no longer allowed).
    member this.setAllowedEdges(allowed: TabEdges.Allowed) =
        this.batch (fun () ->
            let normalize = TabEdgeSettings.normalizeToolButtonPosition allowed
            let settings = toolButtonsCell.value
            let normalized = { settings with position = normalize settings.position }
            let overridePosition = toolButtonOverrideCell.value |> Option.map normalize
            if toolButtonOverrideCell.value <> overridePosition then toolButtonOverrideCell.set(overridePosition)
            if settings <> normalized then toolButtonsCell.set(normalized)
            if allowed <> allowedEdgesCell.value then allowedEdgesCell.set(allowed))

    /// The edges that show a thin strip to drop on now: only while a tab is
    /// dragged, never while the top edge is the only one.
    member private this.receiverEdges =
        if receivingCell.value then
            TabEdges.receiverEdges allowedEdgesCell.value this.edgesInUse
        else []

    member this.isReceiving
        with get() = receivingCell.value
        and set(value) =
            if receivingCell.value <> value then receivingCell.set(value)

    member private this.setEdgeEntry (tab: Tab) (edge: TabEdges.Edge) =
        let (Tab hwnd) = tab
        Services.program.setWindowEdge(hwnd, edge)
        match edge, tabEdgeCell.value.tryFind(tab) with
        | TabEdges.Edge.Top, Some(_) -> tabEdgeCell.map(fun m -> m.remove tab)
        | TabEdges.Edge.Top, None -> ()
        | _, Some(current) when current = edge -> ()
        | _ -> tabEdgeCell.map(fun m -> m.add tab edge)

    /// Put tabs on an edge. They keep their pin and alignment, and go to the
    /// end of their zone on that edge in the order they are in, behind the
    /// tabs already there - as tabs moved off an unchecked edge do (1-5) and
    /// as a window joining a group does. Sorted by the zones alone they
    /// would land in front of that edge's tabs whenever they came from an
    /// edge before it: a group put back after a restart had its left tabs
    /// reversed. A move that means a position uses moveTabs or dropOnEdge.
    member this.setTabsEdge(tabs: Tab list, edge: TabEdges.Edge) =
        Cell.beginUpdate()
        let moving =
            tabs |> List.filter (fun t -> visualOrderCell.value.any((=) t) && this.edgeOf t <> edge)
        for (Tab hwnd as t) in moving do
            let alignment = tabAlignmentCell.value.tryFind(t) |> Option.defaultValue (this.defaultAlignOn (this.edgeOf t))
            this.setEdgeEntry t edge
            tabAlignmentCell.map(fun m -> m.add t alignment)
            Services.program.setWindowAlignment(hwnd, Some alignment)
            Services.program.setWindowAlignmentEdge(hwnd, edge)
        if not (List.isEmpty moving) then
            let movingSet = Set.ofList moving
            let order = visualOrderCell.value.list
            this.setOrder("edge", List2((order |> List.filter (movingSet.Contains >> not)) @ (order |> List.filter movingSet.Contains)))
        this.normalizeVisualOrder()
        Cell.endUpdate()

    member this.setTabEdge(tab: Tab, edge: TabEdges.Edge) = this.setTabsEdge([ tab ], edge)

    member this.moveTabsToEdgeFromMenu(tabs: Tab list, edge: TabEdges.Edge) =
        if not (TabEdges.isTopOnly allowedEdgesCell.value) && TabEdges.isAllowed allowedEdgesCell.value edge then
            // Moves keep each tab's stored alignment.
            let before =
                this.placedTabs |> List.map (fun (p: TabEdges.Placed<Tab>) ->
                    let alignment = tabAlignmentCell.value.tryFind(p.id) |> Option.defaultValue (this.defaultAlignOn p.edge)
                    { p with align = if alignment = TopLeft then TabEdges.AlignStart else TabEdges.AlignEnd })
            let targetAlignment =
                (this.bandOf edge).list |> List.tryLast |> Option.map this.getTabAlign
                |> Option.defaultValue (this.defaultAlignOn edge)
            let before = before |> List.map (fun p ->
                if p.edge <> edge && this.isEdgeCentered p.edge && not (this.isEdgeCentered edge) && List.contains p.id tabs then
                    { p with align = if targetAlignment = TopLeft then TabEdges.AlignStart else TabEdges.AlignEnd }
                else p)
            let after = TabEdges.moveFromMenu allowedEdgesCell.value edge tabs before
            let order = visualOrderCell.value.list
            let moving = after |> List.filter (fun p -> this.edgeOf p.id <> p.edge) |> List.map (fun p -> p.id) |> Set.ofList
            Cell.beginUpdate()
            try
                for p in after do
                    if this.edgeOf p.id <> p.edge then
                        this.setEdgeEntry p.id p.edge
                        let alignment = if p.align = TabEdges.AlignStart then TopLeft else TopRight
                        tabAlignmentCell.map(fun m -> m.add p.id alignment)
                        let (Tab hwnd) = p.id
                        Services.program.setWindowAlignment(hwnd, Some alignment)
                        Services.program.setWindowAlignmentEdge(hwnd, p.edge)
                // Preserve displayed order when stored alignment zones share one pin row.
                this.setOrder("edge", List2((order |> List.filter (moving.Contains >> not)) @ (order |> List.filter moving.Contains)))
                this.normalizeVisualOrder()
            finally Cell.endUpdate()

    /// Edges unchecked while the strip holds tabs (the settings dialog):
    /// the tabs of each edge no longer allowed go to the first allowed edge,
    /// behind the tabs there, preserving their order, pin and alignment,
    /// one edge after the other in priority order.
    /// Nothing moves while every
    /// edge in use is allowed.
    member this.moveOffUnchecked(allowed: TabEdges.Allowed) =
        Cell.beginUpdate()
        for edge in TabEdges.priority do
            if not (TabEdges.isAllowed allowed edge) then
                let tabs = (this.bandOf edge).list
                if not (List.isEmpty tabs) then
                    this.setTabsEdge(tabs, TabEdges.fallback allowed edge)
        Cell.endUpdate()

    // The window of an edge; the top edge's is this strip's own.
    member private this.windowOf (edge: TabEdges.Edge) : Window option =
        if edge = TabEdges.Edge.Top then Some(this.window)
        else
            match edgeWindows.TryGetValue(edge) with
            | true, w -> Some(_os.windowFromHwnd(w.hwnd))
            | _ -> None

    /// Where the rename box goes for a tab of a strip other than the top, on
    /// the screen: over the tab's own text for a bottom tab or a row written
    /// across, and beside a tab written upwards, on the window's side. None
    /// for a tab of the top strip, whose box is found as it always was.
    member this.sideRenameRect (tab: Tab) : Rect option =
        let edge = this.edgeOf tab
        if edge = TabEdges.Edge.Top then None
        else
            match edgePlacementCell.value.TryFind(edge) with
            | Some((bounds, appearance, scale)) ->
                let origin = bounds.location
                if this.isAcross edge then
                    this.acrossOf edge |> Option.bind (fun layout ->
                        layout.rowOf tab |> Option.map (fun (x, along, sprite) ->
                            Rect(Pt(origin.x + x + sprite.textLocation.x, origin.y + along + this.tabAreaStart edge),
                                 Sz(max (Dpi.px scale 60) sprite.textSize.width, layout.rows.length))))
                elif TabEdges.runsHorizontally edge then
                    let ts = this.tsOn edge
                    ts.sprite.children.tryPick (fun (at, sprite) ->
                        match sprite with
                        | :? TabSprite<Tab> as s when s.id = tab ->
                            Some(Rect(Pt(origin.x + at.x + this.tabAreaStart edge + s.textLocation.x, origin.y + at.y + s.textLocation.y), s.textSize))
                        | _ -> None)
                else
                    let ts = this.tsOn edge
                    let along = (ts.tabLocation tab).x
                    let length = int (ts.lengthOf tab)
                    let width = max (Dpi.px scale 160) length
                    let x =
                        if edge = TabEdges.Edge.Left then origin.x + bounds.size.width
                        else origin.x - width
                    Some(Rect(Pt(x, origin.y + along + this.tabAreaStart edge),
                              Sz(width, max 1 (appearance.tabHeight - Dpi.px scale 4))))
            | None -> None

    /// The handle of an edge's window: this strip's own for the top edge.
    member this.hwndOf (edge: TabEdges.Edge) =
        match this.windowOf edge with
        | Some(w) -> w.hwnd
        | None -> this.hwnd

    /// The windows of the other edges, made so far.
    member this.edgeHwnds = edgeWindows.Values |> Seq.map (fun w -> w.hwnd) |> List.ofSeq
    member this.edgeHwndsThreadSafe = edgeHwndsSnapshot.value

    member this.edgeOfHwnd (hwnd: IntPtr) =
        if hwnd = this.hwnd then Some(TabEdges.Edge.Top)
        else edgeWindows |> Seq.tryFind (fun kv -> kv.Value.hwnd = hwnd) |> Option.map (fun kv -> kv.Key)

    /// Whether `hwnd` is one of this group's strips, of any edge.
    member this.ownsHwnd (hwnd: IntPtr) = (this.edgeOfHwnd hwnd).IsSome

    /// Make the window of an edge other than the top (once). Nothing is made
    /// for an edge while the top edge is the only one, so the group has the
    /// one window it always had.
    member this.addEdge(edge: TabEdges.Edge) : IntPtr =
        if edge = TabEdges.Edge.Top then this.hwnd
        else
            match edgeWindows.TryGetValue(edge) with
            | true, w -> w.hwnd
            | _ ->
                let style = WindowsStyles.WS_POPUP
                let styleExe = WindowsExtendedStyles.WS_EX_LAYERED ||| WindowsExtendedStyles.WS_EX_TOOLWINDOW
                let w = _os.createWindow (SwitchCursor.wrap (this.edgeWndProc edge)) style styleExe
                edgeWindows.[edge] <- w
                WheelSwitchTargets.set w.hwnd wheelEnabled
                edgeHwndsSnapshot.publish(this.edgeHwnds)
                w.hwnd

    /// Where an edge's strip goes and what it is drawn with there: `bounds`
    /// on screen, the edge's appearance at `scale`.
    member this.setEdgePlacement(edge: TabEdges.Edge, bounds: Rect, appearance: TabAppearanceInfo, scale: float) =
        let value = (bounds, appearance, scale)
        let same =
            match edgePlacementCell.value.TryFind(edge) with
            | Some((b, a, s)) -> b.record = bounds.record && a = appearance && s = scale
            | None -> false
        if not same then edgePlacementCell.set(edgePlacementCell.value.Add(edge, value))

    /// The same, with how the strip is drawn there (TabEdgeLayout.place):
    /// inside or outside, and for a left or right strip whether its rows are
    /// written across.
    member this.setEdgePlacement(edge: TabEdges.Edge, bounds: Rect, appearance: TabAppearanceInfo, scale: float, draw: EdgeDraw) =
        Cell.beginUpdate()
        let wasAcross = this.isAcross edge
        if edgeDrawCell.value.TryFind(edge) <> Some(draw) then edgeDrawCell.set(edgeDrawCell.value.Add(edge, draw))
        if wasAcross <> this.isAcross edge then this.normalizeVisualOrder()
        this.setEdgePlacement(edge, bounds, appearance, scale)
        Cell.endUpdate()

    member this.setTextBottomInside(edge: TabEdges.Edge, inside: bool) =
        if textBottomInsideCell.value.TryFind(edge) <> Some inside then
            textBottomInsideCell.set(textBottomInsideCell.value.Add(edge, inside))

    member private this.sideTextClockwise edge =
        let inside = textBottomInsideCell.value.TryFind(edge) |> Option.defaultValue true
        TabEdges.sideTextClockwise inside edge

    member private this.edgeDraw (edge: TabEdges.Edge) =
        match edgeDrawCell.value.TryFind(edge) with
        | Some(draw) -> draw
        | None -> { inside = false; across = false }

    member this.isInsideOn edge =
        if edge = TabEdges.Edge.Top then this.showInside else (this.edgeDraw edge).inside

    /// A left or right strip written across (rows of text, 6-1).
    member this.isAcross (edge: TabEdges.Edge) =
        not (TabEdges.runsHorizontally edge) && (this.edgeDraw edge).across

    /// Whether any displayed strip is inside the window: the top strip's
    /// direction alone while the top edge is the only one. The strips inside
    /// are the ones "hide inside tabs" shrinks (5-3).
    member this.anyInside =
        TabEdges.priority |> List.exists (fun edge -> this.edgeShown edge && this.isInsideOn edge)

    // The way an edge's tabs point: away from the window outside it, into
    // it inside (a top strip's TabUp and TabDown). Left and right strips are
    // laid out as top strips. Their text rotation determines the unrotated
    // direction; their physical baseline always faces the window.
    member private this.directionOn (edge: TabEdges.Edge) =
        let inside = (this.edgeDraw edge).inside
        match edge with
        | TabEdges.Edge.Top -> this.direction
        | TabEdges.Edge.Left | TabEdges.Edge.Right ->
            let baselineInside = (this.sideTextClockwise edge) = (edge = TabEdges.Edge.Right)
            if inside = baselineInside then TabDown else TabUp
        | TabEdges.Edge.Bottom -> if inside then TabUp else TabDown

    // A left or right strip lays its tabs out along its height: the sprite
    // is built as a top strip as long as the column is high and as thick as
    // it is wide, and each tab is drawn turned (see renderSide).
    member private this.logicalSizeOf (edge: TabEdges.Edge) : Sz =
        if edge = TabEdges.Edge.Top then this.size
        else
            match this.placementOf edge with
            | Some((bounds, _, _)) ->
                if TabEdges.runsHorizontally edge then bounds.size
                else Sz(bounds.size.height, bounds.size.width)
            | None -> Sz.empty

    /// A point in an edge window, as that strip lays its tabs out: along the
    /// strip, then across it. The same point for the top strip.
    member private this.logicalPt (edge: TabEdges.Edge) (pt: Pt) =
        if TabEdges.runsHorizontally edge then pt else Pt(pt.y, pt.x)

    /// A point of the layout of a tab's strip, on the screen.
    member private this.screenPointOn (edge: TabEdges.Edge, pt: Pt) =
        match this.windowOf edge with
        | Some(w) -> w.ptToScreen(this.logicalPt edge pt)
        | None -> this.window.ptToScreen(pt)

    member this.screenPointOf (tab: Tab, pt: Pt) =
        this.screenPointOn(this.edgeOf tab, pt)

    member private this.tsBaseOnWithShared (edge: TabEdges.Edge) direction shared : TabStripSprite<Tab> =
        let isTop = edge = TabEdges.Edge.Top
        let others = this.hasOtherEdges
        let appearance, scale =
            if isTop then this.appearance, this.scale
            else
                match edgePlacementCell.value.TryFind(edge) with
                | Some((_, a, s)) -> a, s
                | None -> this.appearance, this.scale
        let onEdge (tabs: List2<Tab>) = if isTop && not others then tabs else tabs.where(fun t -> this.edgeOf t = edge)
        // One font instance for the whole sprite tree (pixel-sized, see Dpi).
        let textFont = Dpi.scaledFont SystemFonts.MenuFont scale
        {
            tabs = Map2(this.tabs.items.map <| fun tab ->
                let ti = this.tabInfo(tab)
                let tabInfo = {
                    bgColor = tabBgColor.value.tryFind(tab)
                    fillColor = tabFillColor.value.tryFind(tab)
                    underlineColor = tabUnderlineColor.value.tryFind(tab)
                    borderColor = this.shownBorderColor tab
                    TabDisplayInfo.text = ti.text
                    icon = this.tabIconAt scale ti
                    textFont = textFont
                    textBrush = SystemBrushes.MenuText
                }
                tab,tabInfo
            )
            hover = hoverCell.value
            captured = capturedCell.value
            visualOrder = this.bandOf edge
            zorder = onEdge zorderCell.value
            activeTabOverride = if others || not isTop then Some zorderCell.value.tryHead else None
            size = this.tabAreaSizeOf edge
            slide =
                match this.slide with
                | Some(tab, _) when this.edgeOf tab <> edge -> None
                | slide -> slide
            centered = this.isEdgeCentered edge
            forcedSlideAlignment = None
            direction = direction
            tabAlignments =
                if isTop && not (this.isEdgeCentered edge) then tabAlignmentCell.value
                else
                    (this.bandOf edge).list
                    |> List.fold (fun (values: Map2<Tab, TabAlign>) tab ->
                        values.add tab (this.getTabAlign tab)) tabAlignmentCell.value
            pinnedTabs = pinnedTabsCell.value
            selectedTabs = selectedTabsCell.value
            dimmedTabs = this.dimmedTabsFor shared
            transparent = this.transparent
            appearance = appearance
            buttonModes = buttonModesCell.value
            dragGroup =
                if others || not isTop then dragGroupCell.value |> List.filter (fun t -> this.edgeOf t = edge)
                else dragGroupCell.value
            scale = scale
        }
    member private this.tsBaseWithShared direction shared = this.tsBaseOnWithShared TabEdges.Edge.Top direction shared
    member private this.tsBaseOn edge direction = this.tsBaseOnWithShared edge direction this.desktopShared
    member private this.tsBase direction = this.tsBaseWithShared direction this.desktopShared
    member private this.ts = this.tsBase this.direction

    // The sprite of an edge's strip, laid out along the strip. Left and
    // right strips are laid out as top strips and drawn turned; a strip
    // written across is not a sprite of this kind (acrossOf).
    member private this.tsOn (edge: TabEdges.Edge) : TabStripSprite<Tab> =
        if edge = TabEdges.Edge.Top then this.ts else this.tsBaseOn edge (this.directionOn edge)

    // Drawing and hit testing share tabSpriteRec's group-active decision.
    // Keep each band's drawing order; top-only rendering uses the original sprite.
    member private this.bandSprites (ts: TabStripSprite<Tab>) : (Pt * TabSprite<Tab>) list =
        let order =
            if List.isEmpty ts.dragGroup then ts.zorder.list
            else
                (ts.zorder.list |> List.filter (fun t -> not (List.contains t ts.dragGroup)))
                @ (ts.visualOrder.list |> List.filter (fun t -> List.contains t ts.dragGroup))
        order |> List.map (fun t ->
            let sprite = ts.tabSpriteRec(t)
            ts.tabLocation t, sprite)

    // Without buttons, draw directly into the physical strip surface.
    member private this.directTabSurface edge =
        let layout = this.buttonLayout edge
        if layout.addLength <= 0 && layout.closeEnds.IsEmpty && layout.menuEnds.IsEmpty &&
           layout.titleGap = 0 && layout.titleLeadingGap = 0 && not (this.titleBarOn edge) then
            Some(this.logicalSizeOf edge, layout.tabStart)
        else None

    // One strip's sprite drawn with bandSprites.
    member private this.renderBand (ts: TabStripSprite<Tab>, surface: (Sz * int) option) : Img =
        let size, start = defaultArg surface (ts.size, 0)
        let img = Img(if size.isEmptyArea then Sz(1, 1) else size)
        use g = img.graphics
        let bg = if ts.transparent then Color.FromArgb(0, 0, 0, 0) else Color.FromArgb(1, 1, 1, 1)
        use brush = new SolidBrush(bg)
        g.FillRectangle(brush, Rect(Pt(), img.size).Rectangle)
        g.TranslateTransform(float32 start, 0.0f)
        for (at, sprite) in List.rev (this.bandSprites ts) do
            g.DrawImageUnscaled((sprite :> ISprite).render.bitmap, at.Point)
        img

    // ----- a left or right strip written across -----

    // What a row shows of its tab: the top strip's display values, in the
    // strip's own font.
    // A filled tab also gets the border of its color: the fill's color at
    // the opacity of the border colors. Drawing only; nothing is saved.
    member private this.shownBorderColor (tab: Tab) : Color option =
        tabBorderColor.value.tryFind(tab)
        |> Option.orElseWith (fun () ->
            tabFillColor.value.tryFind(tab) |> Option.map (fun fill -> Color.FromArgb(0xE6, fill)))

    member private this.acrossInfo (scale: float) (tab: Tab) (textFont: Font) : TabDisplayInfo =
        let ti = this.tabInfo(tab)
        { bgColor = tabBgColor.value.tryFind(tab)
          fillColor = tabFillColor.value.tryFind(tab)
          underlineColor = tabUnderlineColor.value.tryFind(tab)
          borderColor = this.shownBorderColor tab
          TabDisplayInfo.text = ti.text
          icon = this.tabIconAt scale ti
          textFont = textFont
          textBrush = SystemBrushes.MenuText }

    /// The rows of a strip written across as they are drawn now: laid out
    /// along it as a top strip lays out tabs of one length
    /// (TabEdges.tabStartsAt), scrolled when they do not fit
    /// (TabEdgeLayout), and while a tab is being slid along it, the rest
    /// where the drop would leave them (TabEdges.dropPositionAt).
    member this.acrossOf (edge: TabEdges.Edge) : AcrossLayout option =
        match edgePlacementCell.value.TryFind(edge) with
        | Some((bounds, a, scale)) when this.isAcross edge ->
            let px = Dpi.px scale
            let textFont = Dpi.scaledFont SystemFonts.MenuFont scale
            let margins = TabShape.sideMargins a.tabMaxWidth (px TabShape.edgeBand)
            let rows = TabEdgeLayout.rowsWithMargins px a.tabHeight a.tabOverlap margins
            let band = (this.bandOf edge).list
            let count = band.Length
            let button = px 14
            // The rows' own strip: less the places kept for an add-tab button
            // and for the close-all button.
            let stripLength = bounds.size.height - this.addButtonLength edge - this.closeButtonLength edge
            let viewStart, viewLength = TabEdgeLayout.viewport rows count stripLength button
            let stored = defaultArg (edgeScrollCell.value.TryFind(edge)) 0
            let scroll = TabEdgeLayout.clampScroll rows count viewLength stored
            let layoutLength = TabEdgeLayout.layoutLength rows count viewLength
            let lengths : TabEdges.StripLengths =
                { stripLength = float layoutLength; tabOverlap = float rows.overlap
                  pinnedLength = float rows.length; unpinnedLength = float rows.length }
            let pinned t = pinnedTabsCell.value.contains(t)
            let stripTab t : TabEdges.StripTab<Tab> =
                { tab = t; tabAlign = (if this.getTabAlign(t) = TopLeft then TabEdges.AlignStart else TabEdges.AlignEnd); tabPinned = pinned t }
            let strip = band |> List.map stripTab
            let dragGroup = dragGroupCell.value |> List.filter (fun t -> List.contains t band)
            let mutable previewPins = Map.empty<Tab, bool>
            let starts =
                match this.slide with
                | Some(pivot, at) when List.contains pivot band ->
                    let moving = if List.isEmpty dragGroup then [ pivot ] else dragGroup
                    let content = at - viewStart + scroll
                    let index, align = TabEdges.dropPositionWithCentered (this.isEdgeCentered edge) lengths strip dragGroup pivot content
                    let without = strip |> List.filter (fun s -> not (List.contains s.tab moving))
                    let index = max 0 (min without.Length index)
                    let arriving = moving |> List.map (fun t -> { stripTab t with tabAlign = align })
                    let preview : TabEdges.StripTab<Tab> list =
                        if this.isEdgeCentered edge then
                            TabEdges.moveIntoStripWithCentered centeredEdgesCell.value edge moving index None this.placedTabs
                            |> List.filter (fun p -> p.edge = edge)
                            |> List.map (fun p -> { tab=p.id; tabAlign=TabEdges.AlignStart; tabPinned=p.pinned })
                        else List.truncate index without @ arriving @ List.skip index without
                    previewPins <- preview |> List.map (fun t -> t.tab, t.tabPinned) |> Map.ofList
                    let resting =
                        TabEdges.tabStartsWithCentered (this.isEdgeCentered edge) lengths preview
                        |> List.filter (fun (t, _) -> not (List.contains t moving))
                    let pitch = rows.length - rows.overlap
                    let pivotIndex = moving |> List.findIndex ((=) pivot)
                    let pivotStart = max 0 (min (layoutLength - rows.length) content)
                    resting @ (moving |> List.mapi (fun i t -> t, pivotStart + (i - pivotIndex) * pitch))
                | _ -> TabEdges.tabStartsWithCentered (this.isEdgeCentered edge) lengths strip
            let standsOnRight = (edge = TabEdges.Edge.Left) <> (this.edgeDraw edge).inside
            let column = max 1 bounds.size.width
            // Horizontal rows keep the same width when pinned; pin state is shown by the button.
            let x = 0
            let top = zorderCell.value.tryHead
            let order = TabEdgeLayout.rowOrder zorderCell.value.list band dragGroup
            let startOf t = starts |> List.tryPick (fun (u, s) -> if u = t then Some(s) else None)
            let placed =
                order |> List.choose (fun t ->
                    startOf t |> Option.map (fun start ->
                        let sprite : AcrossTabSprite<Tab> =
                            { id = t
                              isTop = (top = Some(t))
                              isSelected = selectedTabsCell.value.contains(t)
                              appearance = a
                              buttonModes = buttonModesCell.value
                              displayInfo = this.acrossInfo scale t textFont
                              size = Sz(column, rows.length)
                              isPinned = previewPins |> Map.tryFind t |> Option.defaultValue (pinned t)
                              standsOnRight = standsOnRight
                              band = rows.band
                              iconSide = rows.icon
                              hover = (match hoverCell.value with Some(h, part) when h = t -> Some(part) | _ -> None)
                              captured = (match capturedCell.value with Some(h, part) when h = t -> Some(part) | _ -> None)
                              scale = scale }
                        t, x, viewStart + start - scroll, sprite))
            let before, after = TabEdgeLayout.hiddenRows rows count viewLength scroll
            Some({ rows = rows; viewStart = viewStart; viewLength = viewLength; scroll = scroll; button = button
                   count = count; stripWidth = bounds.size.width; stripLength = stripLength; layoutLength = layoutLength
                   placed = placed; hiddenBefore = before; hiddenAfter = after })
        | _ -> None

    /// A scroll button under a point of a strip written across: Some(true)
    /// for the one towards the first row.
    member private this.acrossButtonAt (edge: TabEdges.Edge) (pt: Pt) : bool option =
        let pt = this.tabAreaPoint edge pt
        match this.acrossOf edge with
        | Some(layout) when layout.viewStart > 0 && pt.x >= 0 && pt.x < layout.stripWidth ->
            if pt.y >= 0 && pt.y < layout.viewStart then Some(true)
            elif pt.y >= layout.viewStart + layout.viewLength && pt.y < layout.stripLength then Some(false)
            else None
        | _ -> None

    member private this.setScroll (edge: TabEdges.Edge) (scroll: int) =
        if edgeScrollCell.value.TryFind(edge) <> Some(scroll) then
            edgeScrollCell.set(edgeScrollCell.value.Add(edge, scroll))

    /// Scroll a strip written across by a turn of the wheel (WM_MOUSEWHEEL's
    /// delta) or by a page (a scroll button). Nothing on any other strip.
    member this.scrollAcross(edge: TabEdges.Edge, wheelDelta: int option, pageTowardsFirst: bool option) =
        match this.acrossOf edge with
        | Some(layout) ->
            let scroll =
                match wheelDelta, pageTowardsFirst with
                | Some(delta), _ ->
                    let remainder = defaultArg (wheelRemainders.TryFind edge) 0
                    let next, remaining = TabEdgeLayout.accumulateWheel layout.rows layout.count layout.viewLength layout.scroll remainder delta
                    wheelRemainders <- wheelRemainders.Add(edge, remaining)
                    next
                | None, Some(towardsFirst) -> TabEdgeLayout.pageScroll layout.rows layout.count layout.viewLength layout.scroll (not towardsFirst)
                | None, None -> layout.scroll
            this.setScroll edge scroll
        | None -> ()

    // Throttle drag scrolling independently of mouse-event frequency.
    member this.dragScrollAcross(edge, pt: Pt, elapsedMilliseconds: int64) =
        dragScrollTarget <- Some(edge, pt)
        match this.acrossButtonAt edge pt with
        | Some(first) when elapsedMilliseconds - lastDragScroll >= int64 dragScrollInterval ->
            dragScrollTimer.Start()
            lastDragScroll <- elapsedMilliseconds
            match this.acrossOf edge with
            | Some(layout) -> this.setScroll edge (TabEdgeLayout.rowScroll layout.rows layout.count layout.viewLength layout.scroll (not first))
            | None -> ()
        | None -> this.stopDragScroll(); lastDragScroll <- elapsedMilliseconds - int64 dragScrollInterval
        | _ -> ()

    member this.stopDragScroll() =
        dragScrollTimer.Stop()
        dragScrollTarget <- None

    // The active tab of a strip written across is scrolled into sight.
    member private this.scrollToShow (tab: Tab) =
        let edge = this.edgeOf tab
        if this.isAcross edge then
            match this.acrossOf edge with
            | Some(layout) ->
                match layout.rowOf tab with
                | Some(_, y, _) ->
                    let start = y - layout.viewStart + layout.scroll
                    this.setScroll edge (TabEdgeLayout.scrollToShow layout.rows layout.count layout.viewLength layout.scroll start)
                | None -> ()
            | None -> ()

    /// How far the dragged tab's point is from the start of its row along a
    /// strip written across: the offset it was grabbed at when that is inside
    /// a row, the row's middle when it came from a longer tab. Every other
    /// strip slides the tab by the offset it was grabbed at, as always.
    member this.alongOffset(tab: Tab, offset: int) =
        let edge = this.edgeOf tab
        if this.isAcross edge then
            match this.acrossOf edge with
            | Some(layout) when offset < 0 || offset >= layout.rows.length -> layout.rows.length / 2
            | _ -> offset
        else offset

    // `point` is the pointer in the strip's window, along the strip; the
    // slide is a place in the strip's layout (tabAreaStart).
    member this.slideFromPointer(tab: Tab, point: Pt, offset: Pt) =
        tab, point.x - this.tabAreaStart (this.edgeOf tab) - this.alongOffset(tab, offset.x)

    // Visible geometry of an additional strip: crop and screen position.
    member this.edgePresentation(edge: TabEdges.Edge, bounds: Rect) =
        let w, h = bounds.size.width, bounds.size.height
        let whole = Rect(Pt(), bounds.size)
        if not (this.isShrunkOn edge) || not (this.edgeDraw edge).inside then whole, bounds.location
        else
            let sliver = Dpi.px (this.scaleOn edge) 7
            match edge with
            | TabEdges.Edge.Left ->
                let s = min sliver w
                Rect(Pt(w-s,0), Sz(s,h)), bounds.location
            | TabEdges.Edge.Right ->
                let s = min sliver w
                Rect(Pt(), Sz(s,h)), Pt(bounds.right-s,bounds.top)
            | _ ->
                let s = min sliver h
                Rect(Pt(), Sz(w,s)), Pt(bounds.left,bounds.bottom-s)

    member private this.presentedPoint edge (pt: Pt) =
        match this.placementOf edge with
        | Some(bounds,_,_) when this.isShrunkOn edge && (this.edgeDraw edge).inside ->
            let crop,_ = this.edgePresentation(edge,bounds)
            pt.add(crop.location)
        | _ -> pt

    // A button is as long as the strip's tabs are high - a square on every
    // strip, a row written across included. Nothing where the edge shows no
    // button or the strip is too short for one.
    member private this.addButtonLength (edge: TabEdges.Edge) : int =
        (this.buttonLayout edge).addLength

    // The length an edge's tabs are laid out along, and the strip's width
    // across: the strip less the places kept for the add-tab button at its
    // far end and for the close-all button at its own end.
    // The layout, the hit test and the drop position of a dragged tab all
    // work in this size, as they did in the whole strip.
    member private this.tabAreaSizeOf (edge: TabEdges.Edge) : Sz =
        let size = this.logicalSizeOf edge
        Sz((this.buttonLayout edge).tabLength, size.height)

    // Compute shared button positions only while idle; dragging hides all buttons.
    // A hidden add button can supply the same anchor for the trailing close button.
    member private this.buttonPositionsOn (edge: TabEdges.Edge) (buttons: AddTabButton.Layout) button needFirst =
        let closeAll = this.resolvedCloseAll
        let area = (this.logicalSizeOf edge).width - buttons.addLength - buttons.closeReservation
        let leading, trailing = this.buttonOffsetsFor edge None closeAll |> AddTabButton.placementOffsets buttons
        match this.acrossOf edge with
        | _ when not (this.hasTabsOn edge) ->
            AddTabButton.emptyToolPositions buttons (this.isEdgeCentered edge)
                (this.defaultAlignOn edge = TopRight) button (leading, trailing)
        | Some(layout) ->
            let band = (this.bandOf edge).list
            let isStart t = this.getTabAlign(t) = TopLeft
            let startRows = layout.placed |> List.filter (fun (t, _, _, _) -> isStart t)
            let endRows = layout.placed |> List.filter (fun (t, _, _, _) -> not (isStart t))
            // Rows that scroll leave no free space between the groups.
            let startEnd =
                if layout.viewStart > 0 then float area
                elif startRows.IsEmpty then 0.0
                else startRows |> List.map (fun (_, _, y, _) -> float (y + layout.rows.length)) |> List.max
            let endStart =
                if endRows.IsEmpty then float area
                else endRows |> List.map (fun (_, _, y, _) -> float y) |> List.min
            let firstStart =
                if not needFirst || layout.viewStart > 0 || layout.placed.IsEmpty then 0.0
                else layout.placed |> List.map (fun (_, _, y, _) -> float y) |> List.min
            let startEnd = AddTabButton.fittedExtent area startEnd
            let endStart = AddTabButton.fittedExtent area endStart
            let positions = AddTabButton.positions (area + buttons.after) button (List.exists isStart band) (List.exists (isStart >> not) band) (if startEnd >= float area then float(area + buttons.after) else startEnd + float trailing) (endStart - float leading)
            let positions = AddTabButton.withTitleGapBeforeLastAdd buttons positions
            positions, leading, firstStart
        | None ->
            let ts = this.tsOn edge
            let startEnd, endStart, hasStart, hasEnd = ts.groupExtents
            let startEnd = AddTabButton.fittedExtent area startEnd
            let endStart = AddTabButton.fittedExtent area endStart
            // Without a slide, adjustedVisualOrder is visualOrder and tabOffsetInGroup
            // walks each alignment in that same order. No location sort is needed.
            let offsets tab = this.buttonOffsetsFor edge (Some(max 1 (int (ts.lengthOf tab)))) closeAll |> AddTabButton.placementOffsets buttons
            let startValue, headValue, _, firstValue =
                AddTabButton.endpointValues (fun t -> this.getTabAlign(t) = TopLeft) needFirst offsets ts.visualOrder.list
            let startTail = startValue |> Option.map snd |> Option.defaultValue trailing
            let endHead = headValue |> Option.map fst |> Option.defaultValue leading
            let positions = AddTabButton.positions (area + buttons.after) button hasStart hasEnd (if startEnd >= float area then float(area + buttons.after) else startEnd + float startTail) (endStart - float endHead)
            let positions = AddTabButton.withTitleGapBeforeLastAdd buttons positions
            let firstStart =
                if not needFirst then 0.0
                elif ts.centered then
                    // Anchor to the rendered origin inside the reserved tab area.
                    ts.adjustedVisualOrder.tryHead
                    |> Option.map (fun tab -> float ((ts.tabLocation tab).x))
                    |> Option.defaultValue 0.0
                elif hasStart || not hasEnd then 0.0 else endStart
            positions, (firstValue |> Option.map fst |> Option.defaultValue 0), firstStart

    // Shared physical geometry for buttons and the title-bar end bracket.
    // The leading tab-area offset changes only the along-strip coordinate.
    member private this.buttonRectangle edge at length =
        let full = this.logicalSizeOf edge
        let offset = match this.directionOn edge with TabUp -> 0 | TabDown -> 1
        if TabEdges.runsHorizontally edge then Rectangle(at, offset, length, full.height - 1)
        elif this.isAcross edge then
            let standsOnRight = (edge = TabEdges.Edge.Left) <> (this.edgeDraw edge).inside
            let width = min length full.height
            Rectangle(TabEdges.sideTabColumn standsOnRight full.height 0 width, at, width, length)
        else
            let column = TabEdges.sideTabColumn (this.sideTextClockwise edge) full.height offset (full.height - 1)
            Rectangle(column, at, full.height - 1, length)

    // Rectangles are relative to the tab area, before its leading offset.
    member private this.plusButtonsOn (edge: TabEdges.Edge) (layout: AddTabButton.Layout) positions : (AddTabButton.Slot * Rectangle) list =
        let button = layout.addLength
        if button <= 0 || slideCell.value.IsSome then []
        else positions |> List.map (fun (slot, at) -> slot, this.buttonRectangle edge at button)

    // The close-all button's rectangle in an edge's window, where it shows
    // one: following the tabs at the trailing end, placed across the strip as an
    // add-tab button is (against the window's frame on a strip written
    // across).
    member private this.closeButtonOn (edge: TabEdges.Edge) layout positions leading firstTabStart : (AddTabButton.Slot * Rectangle) list =
        if slideCell.value.IsSome then []
        else
            let ends =
                (AddTabButton.followingCloseEnds layout leading positions firstTabStart |> List.map (fun (first, at, size) -> AddTabButton.CloseAll first, at, size)) @
                (List.map2 (fun slot (_, at, size) -> slot, at, size) layout.toolSlots (AddTabButton.followingMenuEnds layout leading positions firstTabStart))
            ends |> List.map (fun (slot, at, length) -> slot, this.buttonRectangle edge at length)

    // Every button of an edge's strip - its add-tab buttons and the
    // close-all button - each with its rectangle in the strip window's
    // coordinates (the whole strip, before a shrunk strip is cropped).
    member private this.addButtonsOn (edge: TabEdges.Edge) : (AddTabButton.Slot * Rectangle) list =
        if slideCell.value.IsSome then []
        else
            let layout = this.buttonLayout edge
            let needFirst = layout.closeEnds @ layout.menuEnds |> List.exists (fun (first, _, _) -> first)
            let anchorLength =
                if layout.addLength > 0 then layout.addLength
                else layout.closeEnds |> List.tryPick (fun (first, _, size) -> if first then None else Some size) |> Option.defaultValue 0
            let positions, leading, firstTabStart =
                if anchorLength > 0 || needFirst then this.buttonPositionsOn edge layout anchorLength needFirst
                else [], 0, 0.0
            let plus = this.plusButtonsOn edge layout positions
            let anchored =
                if layout.closeEnds.IsEmpty && layout.menuEnds.IsEmpty then []
                else this.closeButtonOn edge layout positions leading firstTabStart
            let buttons = AddTabButton.inStripCoordinates (this.offsetTabRect edge) anchored plus
            let size = this.logicalSizeOf edge
            let width, height = if TabEdges.runsHorizontally edge then size.width, size.height else size.height, size.width
            buttons |> List.map (fun (slot, rect) -> slot, AddTabButton.clampRectangle width height rect)

    member private this.titleBarFrameRows edge =
        let size = this.logicalSizeOf edge
        let horizontal = TabEdges.runsHorizontally edge
        let width, height = if horizontal then size.width, size.height else size.height, size.width
        let rect =
            match this.addButtonsOn edge with
            | (_, rect) :: _ -> rect
            | [] ->
                // Hidden buttons use the same desired size, transform and clamp.
                this.buttonRectangle edge 0 (this.buttonWanted edge size)
                |> this.offsetTabRect edge
                |> AddTabButton.clampRectangle width height
        let fallback = if horizontal then rect.Top, rect.Bottom - 1 else rect.Left, rect.Right - 1
        TitleBarPolicy.frameRows (this.isAcross edge) width fallback

    member this.groupMenuAvailable =
        try
            TabEdges.edgesOf this.allowedEdges |> List.exists (fun edge ->
                this.addButtonsOn edge |> List.exists (fun (slot, _) -> slot = AddTabButton.GroupMenu))
        with _ -> false

    member private this.addButtonCropOrigin edge =
        if edge = TabEdges.Edge.Top && this.isShrunkOn edge && this.direction = TabDirection.TabDown then
            Pt(0, max 0 ((this.logicalSizeOf edge).height - Dpi.px this.scale 7))
        else this.presentedPoint edge (Pt())

    // The add-tab button under a point of an edge's window. None while a tab
    // is being dragged: the buttons take no part in a drag.
    member private this.addButtonAt (edge: TabEdges.Edge) (pt: Pt) : AddTabButton.Slot option =
        try
            if slideCell.value.IsSome then None
            else
                let pt = pt.add(this.addButtonCropOrigin edge)
                this.addButtonsOn edge
                |> AddTabButton.hitAt (pt.x, pt.y)
        with _ -> None

    // The reserved tail never belongs to a tab, including during a slide;
    // nor does the close-all button's place at the strip's start.
    member private this.inKeptPlace (edge: TabEdges.Edge) (pt: Pt) =
        let start = this.tabAreaStart edge
        let button = this.addButtonLength edge + this.closeButtonLength edge - start
        if button <= 0 && start <= 0 then false
        else
            let pt = pt.add(this.addButtonCropOrigin edge)
            let along = if TabEdges.runsHorizontally edge then pt.x else pt.y
            (start > 0 && along < start) || (button > 0 && along >= (this.logicalSizeOf edge).width - button)

    /// Resolve only the exposed strip window, using the normal cropped hit test.
    member this.menuButtonHit(point: Pt) =
        let target = WinUserApi.WindowFromPoint(POINT(point.x, point.y))
        TabEdges.edgesOf this.allowedEdges |> List.tryPick (fun edge ->
            this.windowOf edge |> Option.bind (fun w ->
                if w.hwnd <> target then None
                else this.addButtonAt edge (w.ptToClient point)
                     |> Option.map (fun slot -> (w.hwnd, edge), slot)))

    /// Visible button rectangle in physical screen coordinates.
    member this.menuButtonRect(point: Pt) : Rect option =
        TabEdges.edgesOf this.allowedEdges |> List.tryPick (fun edge ->
            this.windowOf edge |> Option.bind (fun w ->
                let crop = this.addButtonCropOrigin edge
                this.addButtonsOn edge |> List.tryPick (fun (_, r) ->
                    let at = w.ptToScreen(Pt(r.X - crop.x, r.Y - crop.y))
                    let rect = Rect(at, Sz(r.Width, r.Height)).intersection(w.bounds)
                    if not rect.isEmpty && rect.containsPoint point then Some rect else None)))

    member this.toolButtonRect(edge, slot) : Rect option =
        this.windowOf edge |> Option.bind (fun w ->
            let crop = this.addButtonCropOrigin edge
            this.addButtonsOn edge |> List.tryPick (fun (candidate, r) ->
                if candidate <> slot then None
                else
                    let at = w.ptToScreen(Pt(r.X - crop.x, r.Y - crop.y))
                    let rect = Rect(at, Sz(r.Width, r.Height)).intersection(w.bounds)
                    if rect.isEmpty then None else Some rect))

    /// Use the same tab geometry and cropping as the rendered strip.
    member this.menuTabRect(tab: Tab) : Rect option =
        let edge = this.edgeOf tab
        this.windowOf edge |> Option.bind (fun w ->
            this.tryTabLocation tab |> Option.bind (fun (at: Pt) ->
                let local =
                    match this.acrossOf edge with
                    | Some layout ->
                        layout.rowOf tab |> Option.map (fun (x, y, sprite) ->
                            let row = Rectangle(x, y, sprite.size.width, sprite.size.height)
                            let view = Rectangle(0, layout.viewStart, layout.stripWidth, layout.viewLength)
                            // Clip before adding the space reserved for edge buttons.
                            Rectangle.Intersect(row, view) |> this.offsetTabRect edge)
                    | None ->
                        let ts = this.tsOn edge
                        let size = (ts.tabSpriteRec tab).size
                        if TabEdges.runsHorizontally edge then
                            Some(Rectangle(at.x, at.y, size.width, size.height))
                        else
                            let column = TabEdges.sideTabColumn (this.sideTextClockwise edge) ts.size.height at.y size.height
                            Some(Rectangle(column, at.x, size.height, size.width))
                local |> Option.bind (fun r ->
                    if r.Width <= 0 || r.Height <= 0 then None else
                    let crop = this.addButtonCropOrigin edge
                    let origin = w.ptToScreen(Pt(r.X - crop.x, r.Y - crop.y))
                    let rect = Rect(origin, Sz(r.Width, r.Height)).intersection(w.bounds)
                    if rect.isEmpty then None else Some rect)))

    member private this.setAddTabHover (value: (TabEdges.Edge * AddTabButton.Slot) option) =
        if addTabHoverCell.value <> value then addTabHoverCell.set(value)

    // The button as it is drawn: a normal tab's colours (the mouse-over
    // ones under the pointer), a one-pixel border and a plus sign - or, the
    // close-all button, the same sign turned to a cross: its two strokes are
    // as long as the plus sign's.
    member private this.drawAddButton (g: Graphics) (r: Rectangle) (a: TabAppearanceInfo) (scale: float) (hover: bool) (slot: AddTabButton.Slot) =
        let cross = match slot with AddTabButton.CloseAll _ -> true | _ -> false
        let colors =
            if cross then
                if hover then a.closeAllTabsButtonMouseOverTabColor, a.closeAllTabsButtonMouseOverBorderColor, a.closeAllTabsButtonMouseOverTextColor
                else a.closeAllTabsButtonNormalTabColor, a.closeAllTabsButtonNormalBorderColor, a.closeAllTabsButtonNormalTextColor
            else
                if hover then a.addTabButtonMouseOverTabColor, a.addTabButtonMouseOverBorderColor, a.addTabButtonMouseOverTextColor
                else a.addTabButtonNormalTabColor, a.addTabButtonNormalBorderColor, a.addTabButtonNormalTextColor
        AddTabButton.drawButton g r scale colors slot

    // Paint the buttons after the tabs and the reserved area's background.
    // Drawing and input share addButtonsOn; all buttons are hidden during a slide.
    member private this.withAddButtons (edge: TabEdges.Edge) (tabs: Img) : Img =
        let img =
            try
                let layout = this.buttonLayout edge
                let logical = this.logicalSizeOf edge
                let horizontal = TabEdges.runsHorizontally edge
                let full = if horizontal then logical else Sz(logical.height, logical.width)
                let appearance, scale =
                    match edgePlacementCell.value.TryFind(edge) with
                    | Some((_, a, s)) when edge <> TabEdges.Edge.Top -> a, s
                    | _ -> this.appearance, this.scale
                let buttons = this.addButtonsOn edge
                let hoverOf slot = addTabHoverCell.value = Some(edge, slot)
                let img = Img(Sz(max 1 full.width, max 1 full.height))
                try
                    use g = img.graphics
                    g.CompositingMode <- CompositingMode.SourceCopy
                    let bg = if this.transparent then Color.FromArgb(0, 0, 0, 0) else Color.FromArgb(1, 1, 1, 1)
                    use brush = new SolidBrush(bg)
                    g.FillRectangle(brush, Rectangle(0, 0, img.width, img.height))
                    let start, area = layout.tabStart, layout.tabLength
                    if area > 0 then
                        if horizontal then
                            g.SetClip(Rectangle(start, 0, area, full.height))
                            g.DrawImageUnscaled(tabs.bitmap, start, 0)
                        else
                            g.SetClip(Rectangle(0, start, full.width, area))
                            g.DrawImageUnscaled(tabs.bitmap, 0, start)
                        g.ResetClip()
                    g.CompositingMode <- CompositingMode.SourceOver
                    for (slot, r) in buttons do
                        this.drawAddButton g r appearance scale (hoverOf slot) slot
                    img
                with _ ->
                    img.bitmap.Dispose()
                    reraise()
            with _ ->
                // An area image has a different origin and size. Never present
                // it as a fallback when strip composition fails.
                tabs.bitmap.Dispose()
                reraise()
        tabs.bitmap.Dispose()
        img

    // What the top strip's picture depends on besides its tabs.
    member private this.addButtonKey (edge: TabEdges.Edge) =
        let size = this.logicalSizeOf edge
        let closeAll = this.hasCloseAllOn edge
        this.addButtonsEnabledOn edge,
        // A drag hides the add and close buttons, keeping their reservations.
        ((this.addButtonsEnabledOn edge || closeAll || not (this.buttonLayout edge).menuEnds.IsEmpty) && slideCell.value.IsSome),
        (match addTabHoverCell.value with Some(e, slot) when e = edge -> Some slot | _ -> None),
        (size.width, size.height),
        // The close-all button's end of the strip, and the place kept there.
        this.closeButtonEnds edge, AddTabButton.leadingToolKey (this.buttonLayout edge), this.titleBarOn edge

    // Use the same screen conversion as a tab menu, at the mouse position.
    // Both buttons use screen coordinates for the group's close menu.
    member private this.addTabClicked (edge: TabEdges.Edge, slot: AddTabButton.Slot, btn: MouseButton, pt: Pt) =
        monitor.beforeToolButtonClick(slot, btn)
        match slot with
        | AddTabButton.Settings | AddTabButton.SnapLeft | AddTabButton.SnapRight | AddTabButton.SnapUp | AddTabButton.SnapDown | AddTabButton.SnapTopLeft | AddTabButton.SnapTopRight | AddTabButton.SnapBottomLeft | AddTabButton.SnapBottomRight | AddTabButton.SnapMaximize | AddTabButton.SnapPanel -> monitor.toolButtonClick(edge, slot, btn, this.screenPointOn(edge, this.logicalPt edge pt))
        | AddTabButton.GroupMenu -> monitor.groupMenuClick(this.screenPointOn(edge, this.logicalPt edge pt))
        | AddTabButton.CloseAll _ -> monitor.closeAllClick(btn, this.screenPointOn(edge, this.logicalPt edge pt))
        | _ ->
            let align = if slot = AddTabButton.AtStart then TopLeft else TopRight
            monitor.addTabClick(btn, edge, align, this.screenPointOn(edge, this.logicalPt edge pt))

    // A strip written across, drawn: the rows in the view, and the scroll
    // buttons at its ends when they do not all fit.
    member private this.renderAcross (edge: TabEdges.Edge, surface: (Sz * int) option) : Img =
        match this.acrossOf edge with
        | Some(layout) ->
            let size, start = defaultArg surface (Sz(layout.stripLength, layout.stripWidth), 0)
            let img = Img(Sz(max 1 size.height, max 1 size.width))
            use g = img.graphics
            let bg = if this.transparent then Color.FromArgb(0, 0, 0, 0) else Color.FromArgb(1, 1, 1, 1)
            use brush = new SolidBrush(bg)
            g.FillRectangle(brush, Rect(Pt(), img.size).Rectangle)
            g.TranslateTransform(0.0f, float32 start)
            let state = g.Save()
            g.SetClip(Rectangle(0, layout.viewStart, layout.stripWidth, layout.viewLength))
            let dimmed: Set2<Tab> = this.effectiveDimmedTabs
            for (tab, x, y, sprite) in List.rev layout.placed do
                let row = sprite.render
                try
                    // Fade the complete row, including its icon and buttons,
                    // without modifying any shared icon surface.
                    if dimmed.contains(tab) then
                        let bitmap = row.bitmap
                        let data = bitmap.LockBits(Rectangle(0, 0, bitmap.Width, bitmap.Height),
                                                   ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb)
                        try
                            let bytes : byte[] = Array.zeroCreate (abs data.Stride * data.Height)
                            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, bytes.Length)
                            for i in 3 .. 4 .. bytes.Length - 1 do
                                let alpha = int bytes.[i]
                                if alpha > 0 then bytes.[i] <- byte (max 1 (alpha * VirtualDesktopGroups.dimmedAlpha / 255))
                            System.Runtime.InteropServices.Marshal.Copy(bytes, 0, data.Scan0, bytes.Length)
                        finally bitmap.UnlockBits(data)
                    g.DrawImageUnscaled(row.bitmap, Point(x, y))
                finally row.bitmap.Dispose()
            g.Restore(state)
            if layout.viewStart > 0 then
                let a = match edgePlacementCell.value.TryFind(edge) with Some((_, a, _)) -> a | None -> this.appearance
                let scale = match edgePlacementCell.value.TryFind(edge) with Some((_, _, s)) -> s | None -> this.scale
                let column = max 1 layout.stripWidth
                let x = 0
                let drawButton (y: int) (towardsFirst: bool) (hidden: int) =
                    let rect = Rectangle(x, y, column - 1, max 1 (layout.button - 1))
                    use fill = new SolidBrush(a.tabNormalTabColor)
                    g.FillRectangle(fill, rect)
                    use pen = new Pen(a.tabNormalBorderColor, 1.0f)
                    g.DrawRectangle(pen, rect)
                    let cx = float32 rect.X + float32 rect.Width / 2.0f
                    let cy = float32 rect.Y + float32 rect.Height / 2.0f
                    let half = float32 (Dpi.px scale 4)
                    let rise = if towardsFirst then -half / 2.0f else half / 2.0f
                    let arrow = [| PointF(cx - half, cy - rise); PointF(cx + half, cy - rise); PointF(cx, cy + rise) |]
                    let c = a.tabNormalTextColor
                    use arrowBrush = new SolidBrush(if hidden > 0 then c else Color.FromArgb(0x60, int c.R, int c.G, int c.B))
                    g.SmoothingMode <- Drawing2D.SmoothingMode.AntiAlias
                    g.FillPolygon(arrowBrush, arrow)
                    g.SmoothingMode <- Drawing2D.SmoothingMode.Default
                drawButton 0 true layout.hiddenBefore
                drawButton (layout.viewStart + layout.viewLength) false layout.hiddenAfter
            img
        | None -> Img(Sz(1, 1))

    member private this.onMouse(down, pt:Pt, btn, (tab:Tab, part)) =
        monitor.tabClick(btn, tab, part, down, pt)

    // What is under a point of an edge's window. For a turned strip the tab
    // is found along the strip, and the point is turned back into that tab's
    // own coordinates to find the part (the close and pin buttons).
    member private this.hitTabsOn (edge: TabEdges.Edge) (pt: Pt) : Option<Tab*TabPart> =
        let pt = this.tabAreaPoint edge (this.presentedPoint edge pt)
        if TabEdges.runsHorizontally edge then (this.tsOn edge).tryHit(pt)
        elif this.isAcross edge then
            this.acrossOf edge |> Option.bind (fun layout -> layout.partAt pt)
        else
            let ts = this.tsOn edge
            let clockwise = this.sideTextClockwise edge
            let x, y = TabEdges.sideLayoutPoint clockwise ts.size.height (pt.x, pt.y)
            let logical = Pt(x, y)
            ts.tryHitForTooltip(logical) |> Option.map (fun tab ->
                let loc = ts.tabLocation tab
                let length = int (ts.lengthOf tab)
                let along = logical.x - loc.x
                let local = Pt((if clockwise then along else length - 1 - along), logical.y - loc.y)
                tab, ts.partOf tab local)

    /// What is under a point of an edge's window, in that window's own
    /// coordinates (a file dropped on a left strip's tab).
    member private this.hitWithAddButton edge pt (addHit: AddTabButton.Slot option) =
        if addHit.IsSome || this.inKeptPlace edge pt then None else this.hitTabsOn edge pt

    member private this.hitOn edge pt =
        this.hitWithAddButton edge pt (this.addButtonAt edge pt)

    member this.tryHitOn(edge: TabEdges.Edge, pt: Pt) = this.hitOn edge pt

    member private this.tooltipTabsOn (edge: TabEdges.Edge) (pt: Pt) : Option<Tab> =
        let pt = this.tabAreaPoint edge (this.presentedPoint edge pt)
        if this.isAcross edge then
            this.acrossOf edge |> Option.bind (fun layout -> layout.tryHit pt) |> Option.map (fun (tab, _, _, _) -> tab)
        else
            let ts = this.tsOn edge
            let logical =
                if TabEdges.runsHorizontally edge then pt
                else
                    let clockwise = this.sideTextClockwise edge
                    let x, y = TabEdges.sideLayoutPoint clockwise ts.size.height (pt.x, pt.y)
                    Pt(x, y)
            ts.tryHitForTooltip(logical)

    member private this.tooltipWithAddButton edge pt (addHit: AddTabButton.Slot option) =
        if addHit.IsSome || this.inKeptPlace edge pt then None else this.tooltipTabsOn edge pt

    member private this.tooltipHitOn edge pt =
        this.tooltipWithAddButton edge pt (this.addButtonAt edge pt)

    member private this.hit : Option<Tab*TabPart> = maybe {
        let! pt = ptCell.value
        let! hit = this.hitOn mouseEdgeCell.value pt
        return hit
        }

    // The screen rectangles of the strips being shown, the top one first.
    // Only the top strip's while the top edge is the only one.
    member private this.shownStripRects : (TabEdges.Edge * Pt * Sz) list =
        let top = [ TabEdges.Edge.Top, this.location, this.size ]
        if edgeWindows.Count = 0 then top
        else
            let others =
                edgeWindows.Keys
                |> Seq.choose (fun edge ->
                    match this.placementOf edge with
                    | Some((bounds, _, _)) when this.edgeShown edge ->
                        let crop, at = this.edgePresentation(edge, bounds)
                        Some(edge, at, crop.size)
                    | _ -> None)
                |> List.ofSeq
            (if this.topShows then top else []) @ others

    member private this.cursorOutsideStrips (c: System.Drawing.Point) =
        this.shownStripRects |> List.forall (fun (_, loc, sz) ->
            let clientX = c.X - loc.x
            let clientY = c.Y - loc.y
            clientX < 0 || clientX >= sz.width || clientY < 0 || clientY >= sz.height)

    member private this.cursorOnToolButton (c: System.Drawing.Point) =
        this.shownStripRects |> List.exists (fun (edge, loc, sz) ->
            let pt = Pt(c.X - loc.x, c.Y - loc.y)
            pt.x >= 0 && pt.x < sz.width && pt.y >= 0 && pt.y < sz.height &&
            AddTabButton.suppressTooltip (this.addButtonAt edge pt))

    // Polling fallback for stuck tooltips. Called from tooltipHideTimer; the
    // body lives on a member (not inline in the do block) so this.ts and
    // this.location resolve through normal forward-reference handling.
    //
    // Strict-bounds test instead of tryHitForTooltip: hitInGroup returns
    // Some(leftmost tab) for any clientX < 0 (cursor is to the left of the
    // strip on another monitor), so a tryHitForTooltip-based check misses
    // the case where the cursor moves to a display that sits to the left of
    // the strip's own display. Rectangle-only containment catches that.
    member private this.tryHideTooltipIfCursorLeft() =
        if tooltipForm.Visible || (!pendingTooltipTab).IsSome then
            try
                let c = System.Windows.Forms.Cursor.Position
                let outsideStrip = this.cursorOutsideStrips c
                if this.cursorOnToolButton c then dismissTooltip()
                elif tooltipForm.Visible && outsideStrip then
                    lastToolTipTab := None
                    pendingTooltipTab := None
                    tooltipTimer.Stop()
                    tooltipForm.Visible <- false
            with _ -> ()

    // Hover is otherwise driven purely by mouse Enter/Move/Leave events, so a
    // tab redrawn while the cursor is elsewhere (e.g. the strip reappearing
    // after a group restore) can keep a stale hover color forever. Reconcile
    // the hover state with the real cursor position: if the cursor is not
    // over the strip at all, there can be no hovered tab.
    member private this.validateHoverAgainstCursor() =
        if hoverCell.value.IsSome || addTabHoverCell.value.IsSome then
            try
                let c = System.Windows.Forms.Cursor.Position
                let outsideStrip = this.cursorOutsideStrips c
                if outsideStrip then
                    hoverActivateLast <- None
                    if hoverCell.value.IsSome then hoverCell.set(None)
                    this.setAddTabHover None
            with _ -> ()

    member private this.tooltipEligible =
        TabPreviewPolicy.tooltipEligible slideCell.value.IsSome tooltipDragActive

    // Tooltip hit test: boundary at midpoint of tab overlap area, ignoring z-order
    member private this.hitForTooltipTab : Option<Tab> = maybe {
        let! pt = ptCell.value
        let! tab = this.tooltipHitOn mouseEdgeCell.value pt
        return tab
        }

    member this.scaleOn edge =
        match edgePlacementCell.value.TryFind(edge) with
        | Some(_, _, scale) when edge <> TabEdges.Edge.Top -> scale
        | _ -> this.scale

    member private this.previewEligible(tab: Tab) =
        let (Tab hwnd) = tab
        this.tabs.contains tab && TabPreviewPolicy.eligible
            (unbox<bool>(Services.settings.getValue "enableTabPreview"))
            (unbox<bool>(Services.settings.getValue "enableHoverActivate"))
            (capturedCell.value.IsSome || slideCell.value.IsSome || tooltipDragActive) visibleCell.value
        && _os.windowFromHwnd(hwnd).isWindow

    member private this.tracePreview(where: string, tab: Tab, tooltipHit: Tab option) =
#if DEBUG
        let (Tab hwnd) = tab
        DragTrace.log (fun () ->
            sprintf "[preview] %s tab=%X enabled=%b hover=%b active=%b dimmed=%b dragging=%b visible=%b edge=%A isWindow=%b hit=%b shown=%b"
                where (int64 hwnd) (unbox<bool>(Services.settings.getValue "enableTabPreview"))
                (unbox<bool>(Services.settings.getValue "enableHoverActivate"))
                (this.isEmpty || this.top = tab) (dimmedTabsCell.value.contains tab)
                (capturedCell.value.IsSome || slideCell.value.IsSome || tooltipDragActive) visibleCell.value
                (this.edgeOf tab) (_os.windowFromHwnd(hwnd).isWindow)
                (tooltipHit = Some tab) preview.Visible)
#else
        ignore where
        ignore tab
        ignore tooltipHit
#endif

    member private this.tabMonitorAnchor(tab: Tab, at: Pt) : Pt option =
        let edge = this.edgeOf tab
        this.shownStripRects
        |> List.tryFind (fun (shownEdge, _, _) -> shownEdge = edge)
        |> Option.map (fun (_, origin, _) ->
            let x, y, width, height =
                match this.acrossOf edge |> Option.bind (fun layout -> layout.rowOf tab) with
                | Some(_, _, sprite) -> at.y, at.x, sprite.size.width, sprite.size.height
                | None ->
                    let ts = this.tsOn edge
                    let size = (ts.tabSpriteRec tab).size
                    if TabEdges.runsHorizontally edge then at.x, at.y, size.width, size.height
                    else
                        let column = TabEdges.sideTabColumn (this.sideTextClockwise edge) ts.size.height at.y size.height
                        column, at.x, size.height, size.width
            let crop = this.addButtonCropOrigin edge
            let x, y = TabPreviewPolicy.monitorPoint edge
                            (origin.x + x - crop.x, origin.y + y - crop.y, width, height)
            Pt(x, y))

    member private this.showPreviewWithHit(tab: Tab, tooltipHit: Tab option) =
        this.tracePreview("show", tab, tooltipHit)
        if previewReady && tooltipForm.Visible && shownTooltipTab = Some tab &&
           this.previewEligible tab && tooltipHit = Some tab then
            let (Tab hwnd) = tab
            let tabEdge = this.edgeOf tab
            match this.tryTabLocation tab with
            | None -> dismissPreview()
            | Some at ->
                this.tabMonitorAnchor(tab, at) |> Option.iter (fun anchor ->
                    let edge = max 80 (min 1000 (unbox<int>(Services.settings.getValue "tabPreviewSize")))
                    preview.ShowPreview(hwnd, anchor, tabEdge, tooltipForm.Bounds, edge))
            previewWarm <- preview.Visible
#if DEBUG
            DragTrace.log (fun () -> sprintf "[preview] shown visible=%b bounds=%A" preview.Visible preview.Bounds)
#endif
        else
            preview.Dismiss()

    member private this.showPreview(tab: Tab) =
        this.showPreviewWithHit(tab, this.hitForTooltipTab)

    member private this.validatePreview() =
        if previewTab.IsSome || previewWarm then
            let c = Cursor.Position
            let inside = not (this.cursorOutsideStrips c)
            if not inside || not visibleCell.value then dismissPreview()
            elif previewTab |> Option.exists (this.previewEligible >> not) then
                previewTimer.Stop()
                preview.Dismiss()
            elif preview.Visible && (not tooltipForm.Visible || shownTooltipTab <> previewTab || this.hitForTooltipTab <> previewTab) then
                dismissPreview()
            elif preview.Visible then
                previewTab |> Option.iter (fun (Tab hwnd) -> preview.ValidateSource(hwnd))

    member private this.movePreview(tab: Tab option) =
        if tab <> previewTab then
            previewTimer.Stop()
            preview.Dismiss()
            previewReady <- false
            previewTab <- tab
            tab |> Option.iter (fun t -> this.tracePreview("move", t, tab))
            match tab with
            | Some tab when this.previewEligible tab ->
                let delay = TabPreviewPolicy.delay previewWarm (unbox<int>(Services.settings.getValue "tabPreviewDelay"))
                if delay = 0 then
                    previewReady <- true
                    this.showPreviewWithHit(tab, Some tab)
                else
                    previewTimer.Interval <- delay
                    previewTimer.Start()
            | None -> dismissPreview()
            | _ -> ()

    member private this.updateTooltipWithHit(tab: Tab, tooltipHit: Tab option) =
        preview.Dismiss()
        shownTooltipTab <- None
        // Timer targets can outlive their tab's membership in this strip.
        if this.tooltipEligible && this.tabs.contains tab then this.showTextTooltip tab
        else
            lastToolTipTab := None
            dismissPreview()
            tooltipForm.Visible <- false
        if tooltipForm.Visible then
            shownTooltipTab <- Some tab
            // Keep the tooltip delay unchanged even when the preview is ready first.
            if previewTab = Some tab && previewReady then this.showPreviewWithHit(tab, tooltipHit)

    member private this.updateTooltipTarget(target, tooltipHit) =
        match target with
        | _ when not this.tooltipEligible -> dismissTooltip()
        // Recheck the real cursor: a queued target can survive a layout change.
        | _ when this.cursorOnToolButton System.Windows.Forms.Cursor.Position -> dismissTooltip()
        | tab -> this.updateTooltipWithHit(tab, tooltipHit)

    member private this.showTextTooltip(tab: Tab) =
        match this.tryTabLocation tab with
        | Some at when this.tooltipEligible ->
            this.showTooltipText((this.tabInfo tab).text, this.edgeOf tab, at, this.tabMonitorAnchor(tab, at))
        | _ -> dismissTooltip()

    member private this.showTooltipText(text: string, edge: TabEdges.Edge, tabLoc: Pt, monitorAnchor: Pt option) =
        if text <> "" then
            // Measure and place title tooltips at the anchor monitor's DPI.
            // Keep the strip's scale when there is no monitor anchor.
            // The font uses device pixels regardless of the control's DC.
            let scale =
                match monitorAnchor with
                | Some anchor -> Dpi.scaleForPoint anchor
                | None -> this.scaleOn edge
            let scaled = Dpi.px scale
            let tooltipMaxWidth = scaled tooltipBaseMaxWidth
            let padding = scaled 8
            tooltipForm.Padding <- new Padding(padding, padding, padding, padding)
            tooltipLabel.Font <- Dpi.scaledFont SystemFonts.MenuFont scale
            tooltipLabel.MaximumSize <- new Size(tooltipMaxWidth, 0)
            // Move off-screen and ensure visible so rendering can occur
            tooltipForm.Location <- new Point(-10000, -10000)
            if not tooltipForm.Visible then
                tooltipForm.Visible <- true

            // Update text and size while off-screen
            tooltipLabel.Text <- text

            // Calculate proper size based on text
            use g = tooltipLabel.CreateGraphics()
            let textSize = g.MeasureString(text, tooltipLabel.Font, tooltipMaxWidth)
            let charWidth = g.MeasureString("W", tooltipLabel.Font).Width
            let labelWidth = min tooltipMaxWidth (int(textSize.Width + charWidth) + scaled 16)
            let labelHeight = int(textSize.Height) + scaled 16
            tooltipForm.Size <- new Size(labelWidth, labelHeight)

            // Force synchronous repaint with new content while off-screen
            tooltipForm.Update()

            // Calculate final position based on tab's left edge, always below tab strip
            let otherStrip =
                if edge = TabEdges.Edge.Top then None
                else this.placementOf edge |> Option.map (fun (bounds, _, _) -> bounds)
            let tabScreenX, tabScreenY =
                match otherStrip with
                // A bottom strip: above the tab, on the window's side.
                | Some(bounds) when TabEdges.runsHorizontally edge -> bounds.location.x + tabLoc.x, bounds.location.y
                // A left or right strip: beside the tab's top end, on the
                // window's side of the strip - where "below the strip" is
                // for a top strip.
                | Some(bounds) -> bounds.location.x, bounds.location.y + tabLoc.x
                | None ->
                    let stripLoc : Pt = this.location
                    stripLoc.x + tabLoc.x, stripLoc.y
            match otherStrip with
            | Some(bounds) when TabEdges.runsHorizontally edge ->
                tooltipForm.Location <- new Point(tabScreenX, tabScreenY - tooltipForm.Height - scaled 2)
            | Some(bounds) when edge = TabEdges.Edge.Right ->
                tooltipForm.Location <- new Point(tabScreenX - tooltipForm.Width - scaled 2, tabScreenY)
            | Some(bounds) ->
                tooltipForm.Location <- new Point(tabScreenX + bounds.size.width + scaled 2, tabScreenY)
            | None ->
                let tabStripHeight = this.ts.size.height
                tooltipForm.Location <- new Point(tabScreenX, tabScreenY + tabStripHeight + scaled 2)

            // Ensure tooltip is within screen bounds. Mon (a live
            // MonitorFromPoint query) instead of Screen.FromPoint: the WinForms
            // screen cache is process-wide and may hold the virtualized
            // rectangles of the DPI-unaware settings dialog.
            // Use the hovered tab's window-facing edge, as the preview does.
            let anchor = defaultArg monitorAnchor (Pt(tabScreenX, tabScreenY))
            Mon.nearestFromPoint(anchor) |> Option.iter (fun mon ->
                let work = mon.workRect
                let formRight = tooltipForm.Location.X + tooltipForm.Width
                let formBottom = tooltipForm.Location.Y + tooltipForm.Height
                if formRight > work.right then
                    tooltipForm.Location <- new Point(work.right - tooltipForm.Width, tooltipForm.Location.Y)
                if formBottom > work.bottom then
                    tooltipForm.Location <- new Point(tooltipForm.Location.X, tabScreenY - tooltipForm.Height - scaled 5)
                // Preserve the preferred position when it fits, including
                // after flipping above; constrain oversized tooltips too.
                let x, y, w, h = TabEdgeLayout.fitPopup
                                    (work.location.x, work.location.y, work.size.width, work.size.height)
                                    (tooltipForm.Left, tooltipForm.Top, tooltipForm.Width, tooltipForm.Height)
                tooltipForm.Bounds <- Rectangle(x, y, w, h))

            // BringToFront activates top-level forms; preserve the application's focus.
            _os.windowFromHwnd(tooltipForm.Handle).makeTopMost()
        else
            tooltipForm.Visible <- false

    member private this.finishTitleBarDrag(cancel, reason, ?releasePoint: Pt) =
        let active = titleBarDrag
        // Clear first: ReleaseCapture and placement can synchronously reenter.
        titleBarDrag <- None
        titleBarTimer.Stop()
        active |> Option.iter (fun (window, session) ->
            try
                let mutable released = false
                try
                    // Only normal button release supplies a final screen point.
                    releasePoint |> Option.iter (fun point -> released <- session.move point)
                finally session.finish(cancel, released)
            finally
                window.releaseCapture()
                DragTrace.log (fun () -> "[TitleBar] end reason=" + reason))

    member private this.updateTitleBarDrag() =
        if not titleBarUpdating then
            titleBarUpdating <- true
            try
                try
                    match titleBarDrag with
                    | None -> ()
                    | Some(window, session) ->
                        if WinUserApi.GetAsyncKeyState(27) < 0s then
                            this.finishTitleBarDrag(true, "escape")
                        elif not window.hasCapture then
                            this.finishTitleBarDrag(false, "capture-lost")
                        elif not (CaptionDragInput.primaryButtonHeld()) then
                            let point = Cursor.Position
                            this.finishTitleBarDrag(false, "button-up", releasePoint = Pt(point.X, point.Y))
                        else
                            let point = Cursor.Position
                            if not (session.move (Pt(point.X, point.Y))) then
                                this.finishTitleBarDrag(false, "target-unavailable")
                with _ -> this.finishTitleBarDrag(false, "error")
            finally titleBarUpdating <- false

    member private this.beginTitleBarDrag(edge, window: Window, point, hit) =
        this.finishTitleBarDrag(false, "replaced")
        dismissPreview()
        dismissTooltip()
        capturedCell.set(None)
        monitor.titleBarDrag(edge, point, hit) |> Option.iter (fun session ->
            titleBarDrag <- Some(window, session)
            DragTrace.log (fun () -> if hit = CaptionDragPolicy.hitCaption then "[TitleBar] start move" else "[TitleBar] start resize")
            window.setCapture()
            if window.hasCapture && titleBarDrag.IsSome then titleBarTimer.Start()
            else this.finishTitleBarDrag(false, "capture-failed"))

    // Only exposed title pixels own resizing; tabs, tools and scroll controls win.
    member private this.titleBarResizeAt edge (pt: Pt) =
        if not (this.titleBarOn edge) || not monitor.titleBarResizeAllowed then None
        elif (this.addButtonAt edge pt).IsSome || (this.hitWithAddButton edge pt None).IsSome ||
             (this.isAcross edge && (this.acrossButtonAt edge pt).IsSome) then None
        else
            let logical = this.logicalSizeOf edge
            let width, height = if TabEdges.runsHorizontally edge then logical.width, logical.height else logical.height, logical.width
            TitleBarPolicy.resizeHit edge width height (Dpi.px (this.scaleOn edge) 4) (Dpi.px (this.scaleOn edge) 8) pt.x pt.y

    member private this.titleBarCursor edge (msg: Win32Message) =
        let point = Cursor.Position
        let window = this.os.windowFromHwnd(msg.hwnd)
        match this.titleBarResizeAt edge (window.ptToClient(Pt(point.X, point.Y))) with
        | Some hit ->
            let cursor =
                match hit with
                | 10 | 11 -> CursorIds.IDC_SIZEWE
                | 12 | 15 -> CursorIds.IDC_SIZENS
                | 13 | 17 -> CursorIds.IDC_SIZENWSE
                | _ -> CursorIds.IDC_SIZENESW
            WinUserApi.SetCursor(WinUserApi.LoadCursor(IntPtr.Zero, cursor)) |> ignore
            1
        | None -> msg.def()

    // The bar where it shows neither a tab, a tool button nor a scroll control.
    member private this.onBareTitleBar edge pt (addHit: AddTabButton.Slot option) (tabHit: (Tab * TabPart) option) =
        addHit.IsNone && tabHit.IsNone && this.titleBarOn edge &&
        not (this.isAcross edge && (this.acrossButtonAt edge pt).IsSome)

    member private this.processMouse(mouse) = this.processMouseOn TabEdges.Edge.Top mouse

    // The mouse in the window of `edge`. Points arrive in that window's
    // coordinates; the monitor is told them as the strip lays its tabs out
    // (logicalPt), which is the same point for the top strip.
    member private this.processMouseOn (edge: TabEdges.Edge) mouse =
        let window = defaultArg (this.windowOf edge) this.window
        let isTop = edge = TabEdges.Edge.Top
        // A leave from one strip that arrives after the mouse has gone on to
        // another must not undo the other's hover.
        let staleLeave =
            match mouse with
            | MouseLeave -> not isTop && mouseEdgeCell.value <> edge
            | _ -> false
        if not staleLeave then
            match mouse with
            | MouseLeave -> ()
            | _ -> if mouseEdgeCell.value <> edge then mouseEdgeCell.set(edge)
        match mouse with
        | MouseClick(_, MouseLeft, MouseDblClick) -> this.finishTitleBarDrag(true, "double-click")
        // The right press is not captured: leaving the strip gives it up.
        | MouseLeave -> titleBarMenuPress <- None
        | _ -> ()
        match mouse with
        | _ when titleBarDrag.IsSome ->
            match mouse with
            | MouseClick(point, MouseLeft, MouseUp) ->
                this.finishTitleBarDrag(false, "mouse-up", releasePoint = window.ptToScreen point)
            | MouseMove _ -> this.updateTitleBarDrag()
            | _ -> ()
        | _ when staleLeave -> ()
        | MouseMove(pt) ->
            let enableHoverActivate = Services.settings.getValue("enableHoverActivate").cast<bool>()
            // The tab under the previous point is hit again in the layout of
            // now: a tab that came under a resting pointer (the strip scrolled,
            // the tabs were reordered) is where the pointer already is, and
            // only leaving it for another tab activates.
            let pointerMoved, previousTab =
                if not enableHoverActivate then
                    hoverActivateLast <- None
                    false, None
                else
                    let cursor = System.Windows.Forms.Cursor.Position
                    let moved, previous =
                        match hoverActivateLast with
                        | Some(lastEdge, lastPt, last) ->
                            // On the same edge, the previous point is taken from
                            // the screen through the point of now, so a strip
                            // window that has moved since does not shift it.
                            let at =
                                if lastEdge = edge then Pt(pt.x + (last.X - cursor.X), pt.y + (last.Y - cursor.Y))
                                else lastPt
                            last <> cursor, this.hitOn lastEdge at |> Option.map fst
                        | None -> true, None
                    hoverActivateLast <- Some(edge, pt, cursor)
                    moved, previous
            this.setPt(Some(pt))
            if window.hasCapture.not then
                window.trackMouseLeave()
            let addHit = this.addButtonAt edge pt
            this.setAddTabHover (addHit |> Option.map (fun slot -> edge, slot))
            let currentHit = this.hitWithAddButton edge pt addHit
            hoverCell.set(currentHit)
            // Update tooltip using overlap-midpoint hit test (ignores tab curves and z-order)
            let tooltipTab = if this.tooltipEligible then this.tooltipWithAddButton edge pt addHit else None
            this.movePreview tooltipTab
            if AddTabButton.suppressTooltip addHit then dismissTooltip()
            match tooltipTab with
            | Some(tab) ->
                if !lastToolTipTab <> Some(tab) then
                    let wasVisible = tooltipForm.Visible
                    tooltipTimer.Stop()
                    lastToolTipTab := Some(tab)
                    pendingTooltipTab := Some(tab)
                    if wasVisible then
                        // Tooltip was showing for previous tab - update immediately
                        // The shared renderer repaints off-screen before moving into position
                        this.updateTooltipTarget(tab, tooltipTab)
                        pendingTooltipTab := None
                    else
                        // No tooltip visible - show with delay
                        tooltipTimer.Start()
            | None ->
                if !lastToolTipTab <> None then
                    lastToolTipTab := None
                    pendingTooltipTab := None
                    tooltipTimer.Stop()
                    tooltipForm.Visible <- false
            // Mouse hover to activate tab
            if enableHoverActivate && addTabPress.IsNone &&
               HoverActivateOnEnter.enter previousTab (currentHit |> Option.map fst) pointerMoved then
                currentHit.iter <| fun(hitTab, hitPart) ->
                    monitor.tabActivate(hitTab)
        | MouseClick(pt, btn, action) ->
            dismissPreview()
            this.setPt(Some(pt))
            // Hide tooltip when right-click to prevent conflict with context menu
            if btn = MouseRight then
                lastToolTipTab := None
                pendingTooltipTab := None
                tooltipTimer.Stop()
                tooltipForm.Visible <- false
            // An add-tab button takes the press and the release that follows
            // it; no tab sees either. The capture brings the release here
            // wherever the pointer has gone, and a release elsewhere is no
            // click.
            let addHit = this.addButtonAt edge pt
            this.setAddTabHover (addHit |> Option.map (fun slot -> edge, slot))
            if AddTabButton.suppressTooltip addHit then dismissTooltip()
            let addPressed = addTabPress
#if DEBUG
            let traceMenuPress phase =
                let menuPress =
                    addHit = Some AddTabButton.GroupMenu ||
                    (addPressed |> Option.exists (fun (_, slot, _) -> slot = AddTabButton.GroupMenu))
                if menuPress then
                    MenuTrace.log (fun () ->
                        sprintf "menu-button-input phase=%s strip=%X foreground=%X capture=%X x=%d y=%d down=%b up=%b left=%b right=%b"
                            phase (window.hwnd.ToInt64()) (WinUserApi.GetForegroundWindow().ToInt64()) (WinUserApi.GetCapture().ToInt64())
                            pt.x pt.y (action = MouseDown) (action = MouseUp) (btn = MouseLeft) (btn = MouseRight))
            traceMenuPress "before-capture"
#endif
            // Toggles and menus accept either button, once per double click.
            let isDown =
                (action = MouseDown || (action = MouseDblClick && AddTabButton.acceptsDoubleClick addHit)) &&
                (btn = MouseLeft || btn = MouseRight)
            let releasesPress = action = MouseUp && addPressed.IsSome
            let nextPress, clicked =
                AddTabButton.press isDown (action = MouseUp)
                    (addHit |> Option.map (fun slot -> edge, slot, btn)) addPressed
            addTabPress <- nextPress
            if isDown && addHit.IsSome then
                window.setCapture()
#if DEBUG
                traceMenuPress "captured"
#endif
            elif releasesPress then
                window.releaseCapture()
#if DEBUG
                traceMenuPress "released"
#endif
                clicked |> Option.iter (fun (e, slot, button) -> this.addTabClicked(e, slot, button, pt))
            let tabHit = if releasesPress then None else this.hitWithAddButton edge pt addHit
            let previousPressEdge = titleBarPressEdge
            if action = MouseDown || action = MouseDblClick then titleBarPressEdge <- None
            if action = MouseDown && btn = MouseLeft && addHit.IsNone && tabHit.IsNone && this.titleBarOn edge then
                titleBarPressEdge <- Some edge
                let hit = this.titleBarResizeAt edge pt |> Option.defaultValue CaptionDragPolicy.hitCaption
                this.beginTitleBarDrag(edge, window, window.ptToScreen pt, hit)
            if action = MouseDblClick && btn = MouseLeft && previousPressEdge = Some edge && addHit.IsNone && tabHit.IsNone && this.titleBarOn edge &&
               not (this.isAcross edge && (this.acrossButtonAt edge pt).IsSome) then
                let size = this.logicalSizeOf edge
                let width, height = if TabEdges.runsHorizontally edge then size.width, size.height else size.height, size.width
                let resize = TitleBarPolicy.resizeHit edge width height (Dpi.px (this.scaleOn edge) 4) (Dpi.px (this.scaleOn edge) 8) pt.x pt.y
                if resize.IsNone then monitor.titleBarDoubleClick()
            if btn = MouseRight && action <> MouseUp then
                titleBarMenuPress <- if this.onBareTitleBar edge pt addHit tabHit then Some edge else None
            elif btn = MouseRight then
                let pressed = titleBarMenuPress
                titleBarMenuPress <- None
                if pressed = Some edge && not releasesPress && this.onBareTitleBar edge pt addHit tabHit then
                    monitor.titleBarMenu(edge, window.bounds, window.ptToScreen pt)
            if action = MouseUp && tabHit.IsNone then capturedCell.set(None)
            tabHit.iter <| fun(hitTab, hitPart) ->
                match action with
                | MouseDown ->
                    if dimmedTabsCell.value.contains(hitTab) then
                        VirtualDesktopTrace.noticeSwitch()
                        VirtualDesktopTrace.handover (fun () ->
                            let (Tab target) = hitTab
                            sprintf "dimmed-click strip=%X target=%X button=%A part=%A"
                                (this.hwnd.ToInt64()) (target.ToInt64()) btn hitPart)
                    dismissTooltip()
                    capturedCell.set(Some(hitTab, hitPart))
                | MouseUp ->
                    capturedCell.value.iter <| fun(capturedTab, capturedPart) ->
                    if  btn = MouseLeft &&
                        hitTab = capturedTab &&
                        hitPart = capturedPart then
                        match hitPart with
                        | TabClose -> monitor.tabClose(hitTab)
                        | TabPin -> monitor.tabPin(hitTab)
                        | _ -> ()
                    capturedCell.set(None)
                | MouseDblClick ->
                    ()
                this.onMouse(action, this.logicalPt edge pt, btn, (hitTab, hitPart))
            hoverCell.set(this.hitWithAddButton edge pt addHit)
        | MouseLeave ->
            dismissPreview()
            // WM_MOUSELEAVE can fire while the cursor is still on a tab: a
            // tooltip/overlay pops up over a stationary cursor, or the layered
            // window repaints at a sub-pixel edge. Clearing the hover then makes
            // the highlight and Close/Pin button vanish until the next move,
            // which reads as "hovering but no hover state". Re-check the REAL
            // cursor position; only clear when it has genuinely left the strip.
            let c = System.Windows.Forms.Cursor.Position
            let loc =
                if isTop then this.location
                else
                    match this.placementOf edge with
                    | Some((bounds, _, _)) -> snd (this.edgePresentation(edge, bounds))
                    | None -> this.location
            let clientPt = Pt(c.X - loc.x, c.Y - loc.y)
            let addHit = if window.hasCapture then None else this.addButtonAt edge clientPt
            if AddTabButton.suppressTooltip addHit then dismissTooltip()
            if window.hasCapture.not && (addHit.IsSome || (this.tooltipWithAddButton edge clientPt addHit).IsSome) then
                this.setPt(Some(clientPt))
                hoverCell.set(this.hitWithAddButton edge clientPt addHit)
            else
                // A leave of one edge's window must not forget a move that
                // another edge's window has had since.
                match hoverActivateLast with
                | Some(lastEdge, _, _) when lastEdge <> edge -> ()
                | _ -> hoverActivateLast <- None
                this.setPt(None)
                capturedCell.set(None)
                hoverCell.set(None)
                // Hide tooltip when mouse leaves
                lastToolTipTab := None
                pendingTooltipTab := None
                tooltipTimer.Stop()
                tooltipForm.Visible <- false
            // The same re-check for an add-tab button; a late leave from this
            // strip does not undo another strip's.
            match addTabHoverCell.value with
            | Some(other, _) when other <> edge -> ()
            | _ ->
                this.setAddTabHover (addHit |> Option.map (fun slot -> edge, slot))

    // Tab and button presses end with the capture, however it is lost.
    member private this.captureLost (msg: Win32Message) =
        match titleBarDrag with
        | Some(window, _) when window.hwnd = msg.hwnd ->
            this.finishTitleBarDrag(false, if msg.msg = WindowMessages.WM_CANCELMODE then "cancel-mode" else "capture-changed")
        | _ -> ()
        capturedCell.set(None)
        if msg.msg = WindowMessages.WM_CANCELMODE && addTabPress.IsSome then
            addTabPress <- None
            (this.os.windowFromHwnd(msg.hwnd) : Window).releaseCapture()
        else addTabPress <- None

    member private this.wndProc(msg:Win32Message) =
#if DEBUG
        if contentHold.IsNone then paintReason <- "window-message"
#endif
        // Monitor callbacks and mouse state changes share one strip transaction.
        DragTrace.windowMessage (fun () -> "strip") msg
#if DEBUG
        if msg.msg = WindowMessages.WM_LBUTTONDOWN then
            let foreground = WinUserApi.GetForegroundWindow()
            let tracePress phase =
                DragTrace.activation (fun () -> sprintf "press.%s strip=%X" phase (msg.hwnd.ToInt64())) foreground
            tracePress "before"
            try this.batch (fun () -> this.wndProcCore(msg))
            finally tracePress "after"
        else this.batch (fun () -> this.wndProcCore(msg))
#else
        this.batch (fun () -> this.wndProcCore(msg))
#endif

    member private this.wndProcCore(msg:Win32Message) =
        // The mouse point is used as-is. The strip window is per-monitor DPI
        // aware, so the client point Windows reports is in the same device
        // pixels the sprite tree was laid out in: hit test == what is drawn, at
        // any DPI, with no coordinate conversion in between.
        let mousePt() = msg.lParam.location
        let mouseDown btn =
            this.processMouse(MouseClick(mousePt(), btn, MouseDown))
            msg.def()
        let mouseUp btn = 
            this.processMouse(MouseClick(mousePt(), btn, MouseUp))
            msg.def()
        let mouseDblClick btn =
            this.processMouse(MouseClick(mousePt(), btn, MouseDblClick))
            msg.def()

        if msg.msg = 0x0046 then TabGlassHost.changing msg.hwnd msg.lParam // WM_WINDOWPOSCHANGING
        //don't callback until the window has been created
        if layeredWindowCell.value.IsSome then
            monitor.windowMsg(msg)

        match msg.msg with
        // Strips are infrastructure, not independently closable windows.
        // Our teardown calls DestroyWindow directly, bypassing these requests.
        | WindowMessages.WM_SYSCOMMAND when
            (msg.wParam.ToInt64() &&& 0xFFF0L) = int64 SystemMenuCommandValues.SC_CLOSE -> 0
        | WindowMessages.WM_CLOSE -> 0
        | WindowMessages.WM_SETTINGCHANGE
        | WindowMessages.WM_SYSCOLORCHANGE
        | WindowMessages.WM_THEMECHANGED ->
            // A new wallpaper or transparency setting arrives as
            // WM_SETTINGCHANGE; the redraw below picks it up.
            TabGlass.invalidate()
            systemAppearanceCell.set(systemAppearanceCell.value + 1)
            msg.def()
        | 0x007E -> // WM_DISPLAYCHANGE: monitors, and so their wallpapers, moved
            TabGlass.invalidate()
            systemAppearanceCell.set(systemAppearanceCell.value + 1)
            msg.def()
        | 0x0047 -> // WM_WINDOWPOSCHANGED: the glass backdrop stays directly below
            TabGlassHost.follow msg.hwnd
            msg.def()
        | WindowMessages.WM_CAPTURECHANGED
        | WindowMessages.WM_CANCELMODE ->
            this.captureLost msg
            msg.def()
        | WheelSwitchTargets.message ->
            this.wheelSwitch(int msg.lParam) |> ignore
            0
        | WindowMessages.WM_MOUSEWHEEL when this.nativeWheelSwitch(msg) -> 0
        | WindowMessages.WM_SETCURSOR -> this.titleBarCursor TabEdges.Edge.Top msg
        | WindowMessages.WM_MOUSEACTIVATE ->
#if DEBUG
            MenuTrace.log (fun () ->
                sprintf "strip-mouseactivate strip=%X foreground=%X wparam=%X lparam=%X result=%d"
                    (msg.hwnd.ToInt64()) (WinUserApi.GetForegroundWindow().ToInt64()) (msg.wParam.ToInt64()) (msg.lParam.ToInt64()) MouseActivateReturnCodes.MA_NOACTIVATE)
#endif
            MouseActivateReturnCodes.MA_NOACTIVATE
        | WindowMessages.WM_MOUSEMOVE ->
            this.processMouse(MouseMove(mousePt()))
            msg.def()
        | WindowMessages.WM_LBUTTONDOWN -> mouseDown MouseLeft
        | WindowMessages.WM_LBUTTONUP -> mouseUp MouseLeft
        | WindowMessages.WM_LBUTTONDBLCLK -> mouseDblClick(MouseLeft)
        | WindowMessages.WM_RBUTTONDOWN -> mouseDown MouseRight
        | WindowMessages.WM_RBUTTONUP -> mouseUp MouseRight
        | WindowMessages.WM_MBUTTONDOWN -> mouseDown MouseMiddle
        | WindowMessages.WM_MBUTTONUP -> mouseUp MouseMiddle
        | WindowMessages.WM_MOUSEWHEEL
        | 0x020E
        | WindowMessages.WM_CONTEXTMENU ->
            dismissPreview()
            msg.def()
        | WindowMessages.WM_MOUSELEAVE ->
            this.processMouse(MouseLeave)
            msg.def()
        | _ ->
            msg.def()

    // The window of another edge. The mouse is handled as on the top strip.
    // Of its other messages only a change of scale goes to the monitor: the
    // rest (WINDOWPOSCHANGED above all) are read there as the top strip's,
    // which the top edge guard follows, and this is not that strip.
    member private this.edgeWndProc (edge: TabEdges.Edge) (msg: Win32Message) =
        let mousePt() = msg.lParam.location
        let mouse m =
            this.processMouseOn edge m
            msg.def()
        if msg.msg = 0x0046 then TabGlassHost.changing msg.hwnd msg.lParam // WM_WINDOWPOSCHANGING
        if msg.msg = WindowMessages.WM_DPICHANGED && layeredWindowCell.value.IsSome then
            monitor.windowMsg(msg)
        // A strip written across scrolls by the wheel and by its buttons;
        // a click on a button is not a click on a tab.
        let button() = if this.isAcross edge then this.acrossButtonAt edge (mousePt()) else None
        match msg.msg with
        // Strips are infrastructure, not independently closable windows.
        // Our teardown calls DestroyWindow directly, bypassing these requests.
        | WindowMessages.WM_SYSCOMMAND when
            (msg.wParam.ToInt64() &&& 0xFFF0L) = int64 SystemMenuCommandValues.SC_CLOSE -> 0
        | WindowMessages.WM_CLOSE -> 0
        | WheelSwitchTargets.message ->
            this.wheelSwitch(int msg.lParam) |> ignore
            0
        | WindowMessages.WM_MOUSEWHEEL when this.nativeWheelSwitch(msg) -> 0
        | WindowMessages.WM_SETCURSOR -> this.titleBarCursor edge msg
        | WindowMessages.WM_MOUSEACTIVATE ->
#if DEBUG
            MenuTrace.log (fun () ->
                sprintf "strip-mouseactivate strip=%X foreground=%X wparam=%X lparam=%X result=%d"
                    (msg.hwnd.ToInt64()) (WinUserApi.GetForegroundWindow().ToInt64()) (msg.wParam.ToInt64()) (msg.lParam.ToInt64()) MouseActivateReturnCodes.MA_NOACTIVATE)
#endif
            MouseActivateReturnCodes.MA_NOACTIVATE
        | 0x0047 -> // WM_WINDOWPOSCHANGED: the glass backdrop stays directly below
            TabGlassHost.follow msg.hwnd
            msg.def()
        | WindowMessages.WM_CAPTURECHANGED
        | WindowMessages.WM_CANCELMODE ->
            this.captureLost msg
            msg.def()
        | WindowMessages.WM_MOUSEWHEEL when this.isAcross edge ->
            let delta = int (int16 ((int64 msg.wParam >>> 16) &&& 0xFFFFL))
            this.scrollAcross(edge, Some(delta), None)
            0
        | WindowMessages.WM_LBUTTONDOWN | WindowMessages.WM_LBUTTONDBLCLK when titleBarDrag.IsNone && (button()).IsSome ->
            this.scrollAcross(edge, None, button())
            msg.def()
        | WindowMessages.WM_LBUTTONUP when titleBarDrag.IsNone && (button()).IsSome -> msg.def()
        | WindowMessages.WM_MOUSEMOVE -> mouse (MouseMove(mousePt()))
        | WindowMessages.WM_LBUTTONDOWN -> mouse (MouseClick(mousePt(), MouseLeft, MouseDown))
        | WindowMessages.WM_LBUTTONUP -> mouse (MouseClick(mousePt(), MouseLeft, MouseUp))
        | WindowMessages.WM_LBUTTONDBLCLK -> mouse (MouseClick(mousePt(), MouseLeft, MouseDblClick))
        | WindowMessages.WM_RBUTTONDOWN -> mouse (MouseClick(mousePt(), MouseRight, MouseDown))
        | WindowMessages.WM_RBUTTONUP -> mouse (MouseClick(mousePt(), MouseRight, MouseUp))
        | WindowMessages.WM_MBUTTONDOWN -> mouse (MouseClick(mousePt(), MouseMiddle, MouseDown))
        | WindowMessages.WM_MBUTTONUP -> mouse (MouseClick(mousePt(), MouseMiddle, MouseUp))
        | WindowMessages.WM_MOUSELEAVE -> mouse MouseLeave
        | _ -> msg.def()

    member private this.appearance = appearanceCell.value.Value
    member private this.top = zorderCell.value.head
    member private this.isEmpty = this.visualOrder.isEmpty
    member private this.contentOffset = this.appearance.tabHeightOffset
    member private this.location : Pt =
        locationCell.value
    
    member this.withContentSource<'a>(source: string, f: unit -> 'a) =
#if DEBUG
        let previous = contentSource
        contentSource <- source
        lastContentSource <- source
        try this.batch f
        finally contentSource <- previous
#else
        this.batch f
#endif

    member private this.desktopShared =
        Set.union heldDesktopShared (VirtualDesktopGroups.Live.snapshot()).stripShared

    member private this.dimmedTabsFor shared =
        dimmedTabsCell.value.items.list |> List.map (fun (Tab h) -> h)
        |> VirtualDesktopGroups.excludeSharedDimmed shared
        |> List.map Tab |> fun tabs -> Set2(List2(tabs))

    member private this.effectiveDimmedTabs = this.dimmedTabsFor this.desktopShared

    member private this.traceContent(kind: string) =
#if DEBUG
        let source = if contentSource = "cells" then lastContentSource else contentSource
        paintReason <- source + "/" + kind
        VirtualDesktopTrace.handover (fun () ->
            let handle (Tab h) = h.ToInt64()
            sprintf "strip-content strip=%X source=%s kind=%s front=%A foreground=%A dimmed=%s desktopShared=%s effectiveDimmed=%s"
                (this.hwnd.ToInt64()) source kind
                (zorderCell.value.tryHead |> Option.map handle)
                (foregroundCell.value |> Option.map handle)
                (dimmedTabsCell.value.items.list |> List.map handle |> List.sort |> List.map (sprintf "%X") |> String.concat ",")
                (this.desktopShared |> Set.toList |> List.filter (fun h -> this.tabs.contains(Tab h)) |> List.map (fun h -> sprintf "%X" (h.ToInt64())) |> String.concat ",")
                (this.effectiveDimmedTabs.items.list |> List.map handle |> List.sort |> List.map (sprintf "%X") |> String.concat ","))
#else
        ()
#endif

    member private this.tracePaint(kind: string) =
#if DEBUG
        paintSequence <- paintSequence + 1L
        VirtualDesktopTrace.handover (fun () ->
            let handle (Tab h) = h.ToInt64()
            sprintf "strip-paint strip=%X sequence=%d kind=%s reason=%s front=%A foreground=%A dimmed=%s desktopShared=%s keys=%s noticeTick=%A"
                (this.hwnd.ToInt64()) paintSequence kind paintReason
                (zorderCell.value.tryHead |> Option.map handle)
                (foregroundCell.value |> Option.map handle)
                (paintedDimmed |> List.map handle |> List.sort |> List.map (sprintf "%X") |> String.concat ",")
                (paintedShared |> List.map (fun h -> sprintf "%X" (h.ToInt64())) |> String.concat ",") (String.concat "," renderCache.ChangedKeys) desktopNoticeTickValue)
#else
        ()
#endif

    // The group's handle also hosts an explicitly selected empty top band.
    // Empty bands still use the existing receiver while a tab is dragged.
    member this.topShows = this.edgeShown TabEdges.Edge.Top

    member private this.update() =
        if not destroyed && this.visible && (not this.effectiveDimmedTabs.items.list.IsEmpty || TabEdges.priority |> List.exists this.titleBarOn) then
            TabGlass.refresh()
        let glassGeneration = TabGlass.generation()
        if destroyed then ()
        elif this.visible && this.topShows && not (List.contains TabEdges.Edge.Top this.receiverEdges) then
            // Read the complete sprite input on every listener pass, even on a
            // cache hit, so Cell retains all dependencies after move-only work.
            let rendered =
                try
                    let shared = this.desktopShared
                    let ts = this.tsBaseWithShared this.direction shared
#if DEBUG
                    paintedDimmed <- ts.dimmedTabs.items.list
                    paintedShared <- shared |> Set.toList |> List.filter (fun h -> this.tabs.contains(Tab h))
#endif
                    let shrunk = this.isShrunkOn TabEdges.Edge.Top && ts.direction = TabDirection.TabDown
                    // The top band's local Z-order can stay unchanged when
                    // activation moves to another edge. Read this on cache
                    // hits too so Cell keeps the dependency and invalidates it.
                    let otherEdges = this.hasOtherEdges
                    let edgeActive = if otherEdges then zorderCell.value.tryHead else None
                    let key = ts.renderKey @ [ "sliver", box shrunk; "system", box systemAppearanceCell.value;
                                              "edgeActive", box (otherEdges, edgeActive);
                                              "addTab", box (this.addButtonKey TabEdges.Edge.Top);
                                              "tabArea", box (this.buttonLayout TabEdges.Edge.Top) ]
                    let image, redrawn = renderCache.Get(key, fun () -> this.render(ts, shrunk))
                    Some(image, redrawn, ts, shrunk)
                with _ ->
                    PerfTrace.count "stripRenderFailed"
                    None
            let location, alpha = this.location, 255uy
            match rendered with
            | Some(image, redrawn, ts, shrunk) ->
                let unchanged =
                    match lastPresentation with
                    | Some(old, point, opacity) ->
                        Object.ReferenceEquals(old, image) && point.record = location.record && opacity = alpha &&
                        lastGlass = glassGeneration
                    | None -> false
                if not unchanged then
#if DEBUG
                    if not redrawn then
                        match lastPresentation with
                        | Some _ -> PerfTrace.count "stripMoveOnly"
                        | None -> PerfTrace.count "stripReuseShow"
#endif
                    this.show(this.window, image, location, alpha, fun () ->
                        let rects = this.dimmedRects ts |> List.map (this.offsetTabRect TabEdges.Edge.Top)
                        if shrunk then
                            // render keeps the bottom sliver of the strip.
                            let cut = ts.size.height - Dpi.px ts.scale 7
                            rects |> List.map (fun r -> Rectangle(r.X, r.Y - cut, r.Width, r.Height))
                        else rects)
                    lastGlass <- glassGeneration
                    this.tracePaint("pixels")
#if DEBUG
                    VirtualDesktopTrace.handover (fun () ->
                        sprintf "strip-show strip=%X owner=%X visible=%b cloak=%A noticeTick=%A"
                            (this.hwnd.ToInt64()) (this.window.parent.hwnd.ToInt64()) this.window.isVisible this.window.cloakedValue desktopNoticeTickValue)
#endif
                    lastPresentation <- Some(image, location, alpha)
            | None ->
                VirtualDesktopTrace.handover (fun () -> sprintf "strip-paint-deferred strip=%X reason=render-failed" (this.hwnd.ToInt64()))
        elif this.visible && List.contains TabEdges.Edge.Top this.receiverEdges then
            this.updateReceiver(this.window, TabEdges.Edge.Top)
            lastPresentation <- None
        else
            let wasVisible = this.window.isVisible
            if wasVisible then this.window.hide()
#if DEBUG
            if wasVisible then
                VirtualDesktopTrace.handover (fun () ->
                    sprintf "strip-hide strip=%X owner=%X cloak=%A noticeTick=%A"
                        (this.hwnd.ToInt64()) (this.window.parent.hwnd.ToInt64()) this.window.cloakedValue desktopNoticeTickValue)
#endif
            lastPresentation <- None
        if not destroyed && edgeWindows.Count > 0 then this.updateEdgeWindows()

    // Shows an image in one of the strip's windows: as it is, or, while any
    // of it is translucent, with frosted glass under the translucent tabs -
    // Windows' blur in a backdrop window below it (TabGlassHost), else the
    // blurred wallpaper mixed into the image (TabGlass). `dimmed` gives the
    // rectangles of the image that hold tabs drawn faded (another virtual
    // desktop).
    // Replay only body geometry, with the same origins, rotation and clipping as
    // the strip renderers. Source alpha cannot distinguish gaps from faded tabs.
    member private this.titleBarCoverage edge (size: Sz) =
        let mask = Img(size)
        try
            use g = mask.graphics
            let layout = this.buttonLayout edge
            let horizontal = TabEdges.runsHorizontally edge
            let logical = this.logicalSizeOf edge
            let area =
                if horizontal then Rectangle(layout.tabStart, 0, layout.tabLength, logical.height)
                else Rectangle(0, layout.tabStart, logical.height, layout.tabLength)
            g.SetClip(area)
            if this.isAcross edge then
                match this.acrossOf edge with
                | Some rows ->
                    g.TranslateTransform(0.0f, float32 layout.tabStart)
                    let state = g.Save()
                    g.SetClip(Rectangle(0, rows.viewStart, rows.stripWidth, rows.viewLength), CombineMode.Intersect)
                    for (_, x, y, sprite) in List.rev rows.placed do
                        let body = sprite.coverage
                        try g.DrawImageUnscaled(body.bitmap, x, y)
                        finally body.bitmap.Dispose()
                    g.Restore(state)
                    if rows.viewStart > 0 then
                        g.SmoothingMode <- SmoothingMode.None
                        for y in [0; rows.viewStart + rows.viewLength] do
                            g.FillRectangle(Brushes.White, Rectangle(0, y, rows.stripWidth, max 1 rows.button))
                | None -> ()
            else
                let ts = this.tsOn edge
                for (at, sprite) in List.rev (this.bandSprites ts) do
                    let body = sprite.coverage
                    try
                        if horizontal then g.DrawImageUnscaled(body.bitmap, layout.tabStart + at.x, at.y)
                        else
                            let clockwise = this.sideTextClockwise edge
                            let column = TabEdges.sideTabColumn clockwise ts.size.height at.y body.height
                            body.bitmap.RotateFlip(if clockwise then RotateFlipType.Rotate90FlipNone else RotateFlipType.Rotate270FlipNone)
                            g.DrawImageUnscaled(body.bitmap, column, layout.tabStart + at.x)
                    finally body.bitmap.Dispose()
            g.ResetTransform()
            g.ResetClip()
            g.SmoothingMode <- SmoothingMode.None
            for (_, rect) in this.addButtonsOn edge do g.FillRectangle(Brushes.White, rect)
            mask
        with _ -> mask.bitmap.Dispose(); reraise()

    member private this.show(window: Window, image: Img, location: Pt, alpha: byte, dimmed: unit -> Rectangle list) =
        let edge = TabEdges.priority |> List.tryFind (fun e -> this.hwndOf e = window.hwnd)
        match edge with
        | Some edge when this.titleBarOn edge ->
            let appearance =
                match edgePlacementCell.value.TryFind edge with
                | Some(_, a, _) when edge <> TabEdges.Edge.Top -> a
                | _ -> this.appearance
            let coverage = this.titleBarCoverage edge image.size
            try
                let alignments = (this.bandOf edge).list |> List.map this.getTabAlign |> Set.ofList
                let leading, trailing =
                    if this.isEdgeCentered edge then true, true
                    elif alignments = Set.singleton TopLeft then false, true
                    elif alignments = Set.singleton TopRight then true, false
                    elif alignments.IsEmpty then
                        let atStart = this.defaultAlignOn edge = TopLeft
                        not atStart, atStart
                    else true, true
                let glass = TabGlass.titleBar image coverage appearance.tabBarBackground
                                                   appearance.tabBarBorder edge leading trailing (this.titleBarFrameRows edge)
                try this.showGlass(window, glass, location, alpha, Some appearance.tabBarBackground, dimmed)
                finally glass.bitmap.Dispose()
            finally coverage.bitmap.Dispose()
        | _ -> this.showGlass(window, image, location, alpha, None, dimmed)

    member private this.showGlass(window: Window, image: Img, location: Pt, alpha: byte, fill: Color option, dimmed: unit -> Rectangle list) =
        let mixed (glass: Img) =
            try window.update(glass, location, 255uy)
            finally glass.bitmap.Dispose()
        match TabGlass.choose window.hwnd image location alpha fill dimmed with
        | TabGlass.Mixed glass -> mixed glass
        | TabGlass.AsIs -> window.update(image, location, alpha)
        | TabGlass.Host ->
            (try window.update(image, location, alpha)
             with _ ->
                TabGlass.abandon window.hwnd
                reraise())
            // The backdrop goes where the strip now is, in this same step;
            // where it cannot, the strip falls back at once.
            match TabGlass.commit window.hwnd image location alpha fill dimmed with
            | Some glass -> mixed glass
            | None -> ()

    // Where the faded tabs of a strip laid out along it (renderBand, the
    // top strip's sprite) are drawn: each at its place, at its sprite's size.
    member private this.dimmedRects (ts: TabStripSprite<Tab>) : Rectangle list =
        ts.visualOrder.list
        |> List.filter (fun t -> ts.dimmedTabs.contains t)
        |> List.map (fun t ->
            let at = ts.tabLocation t
            let size = (ts.tabSpriteRec t).size
            Rectangle(at.x, at.y, size.width, size.height))

    // The same for an edge other than the top, in the image its window shows
    // (presentEdge): turned for a side strip (renderSide), the rows of a strip
    // written across inside its view (renderAcross), less the crop of a
    // shrunk strip.
    member private this.dimmedRectsOn (edge: TabEdges.Edge) (bounds: Rect) : Rectangle list =
        let dimmed = this.effectiveDimmedTabs
        if dimmed.items.list.IsEmpty then []
        else
            let rects =
                if TabEdges.runsHorizontally edge then this.dimmedRects (this.tsOn edge)
                elif this.isAcross edge then
                    match this.acrossOf edge with
                    | Some(layout) ->
                        let view = Rectangle(0, layout.viewStart, layout.stripWidth, layout.viewLength)
                        layout.placed
                        |> List.filter (fun (t, _, _, _) -> dimmed.contains t)
                        |> List.map (fun (_, x, y, sprite) ->
                            Rectangle.Intersect(view, Rectangle(x, y, sprite.size.width, sprite.size.height)))
                    | None -> []
                else
                    let ts = this.tsOn edge
                    let clockwise = this.sideTextClockwise edge
                    this.dimmedRects ts |> List.map (fun r ->
                        let column = TabEdges.sideTabColumn clockwise ts.size.height r.Y r.Height
                        Rectangle(column, r.X, r.Height, r.Width))
            let crop, _ = this.edgePresentation(edge, bounds)
            rects
            |> List.map (this.offsetTabRect edge)
            |> List.map (fun r -> Rectangle(r.X - crop.location.x, r.Y - crop.location.y, r.Width, r.Height))

    member private this.updateEdgeWindows() =
        let receivers = this.receiverEdges
        for kv in edgeWindows do
            let edge = kv.Key
            let window = _os.windowFromHwnd(kv.Value.hwnd)
            match this.placementOf edge with
            | Some((bounds, appearance, _)) when this.visible && not bounds.size.isEmptyArea ->
                if this.edgeShown edge && not (List.contains edge receivers) then
                    PerfTrace.time "stripRender" (fun () ->
                        // The bar is painted after the comparison below, so its
                        // colours have to be part of what is compared.
                        let generation =
                            TabGlass.generation(),
                            (if this.titleBarOn edge then Some(appearance.tabBarBackground, appearance.tabBarBorder) else None)
                        let img, location = this.presentEdge edge bounds
                        try
                            // Edge renderers return fresh images. Compare their
                            // actual pixels so rotation, rows and cropping all
                            // share the same presentation reuse rule.
                            let bitmap = img.bitmap
                            let length = img.width * img.height * 4
                            let pixels =
                                match edgePixelBuffers.TryGetValue edge with
                                | true, buffer when buffer.Length = length -> buffer
                                | _ -> Array.zeroCreate<byte> length
                            let data = bitmap.LockBits(Rectangle(0, 0, img.width, img.height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb)
                            try
                                for y in 0 .. img.height - 1 do
                                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + nativeint (y * data.Stride), pixels, y * img.width * 4, img.width * 4)
                            finally bitmap.UnlockBits(data)
                            let rects = this.dimmedRectsOn edge bounds
                            let alpha = 255uy
                            let unchanged =
                                match edgePresentations.TryGetValue(edge) with
                                | true, (old, oldRects, point, size, opacity, glass) ->
                                    old = pixels && oldRects = rects && point.record = location.record && opacity = alpha && glass = generation &&
                                    size = img.size
                                | _ -> false
                            if not unchanged then
                                this.show(window, img, location, alpha, fun () -> rects)
                                // Swap buffers only after comparison and presentation.
                                match edgePresentations.TryGetValue edge with
                                | true, (old, _, _, _, _, _) when old.Length = length -> edgePixelBuffers.[edge] <- old
                                | _ -> edgePixelBuffers.Remove edge |> ignore
                                edgePresentations.[edge] <- pixels, rects, location, img.size, alpha, generation
                            else edgePixelBuffers.[edge] <- pixels
                        finally img.bitmap.Dispose())
                elif List.contains edge receivers then
                    edgePresentations.Remove(edge) |> ignore
                    this.updateReceiver(window, edge)
                else
                    edgePresentations.Remove(edge) |> ignore
                    window.hide()
            | _ ->
                edgePresentations.Remove(edge) |> ignore
                window.hide()

    // The thin strip to drop on (2-5): along the side of the strip's place
    // that touches the window, eight pixels at 100%.
    member private this.receiverRect (edge: TabEdges.Edge) : Rect =
        let bounds, scale =
            if edge = TabEdges.Edge.Top then Rect(locationCell.value, sizeCell.value), this.scale
            else
                match edgePlacementCell.value.TryFind(edge) with
                | Some((b, _, s)) -> b, s
                | None -> Rect(), 1.0
        let across = if TabEdges.runsHorizontally edge then bounds.size.height else bounds.size.width
        let thin = max 1 (min (Dpi.px scale 8) across)
        let x, y, w, h = bounds.location.x, bounds.location.y, bounds.size.width, bounds.size.height
        // Inside the window the side that touches it is the window's border.
        let inside = (this.edgeDraw edge).inside
        match edge with
        | TabEdges.Edge.Top ->
            if this.showInside then Rect(Pt(x, y), Sz(w, thin))
            else Rect(Pt(x, y + h - thin), Sz(w, thin))
        | TabEdges.Edge.Left ->
            if inside then Rect(Pt(x, y), Sz(thin, h)) else Rect(Pt(x + w - thin, y), Sz(thin, h))
        | TabEdges.Edge.Right ->
            if inside then Rect(Pt(x + w - thin, y), Sz(thin, h)) else Rect(Pt(x, y), Sz(thin, h))
        | TabEdges.Edge.Bottom ->
            if inside then Rect(Pt(x, y + h - thin), Sz(w, thin)) else Rect(Pt(x, y), Sz(w, thin))

    member private this.receiverGeometry edge =
        let thin = this.receiverRect edge
        let appearance =
            if edge = TabEdges.Edge.Top then this.appearance
            else
                match edgePlacementCell.value.TryFind(edge) with
                | Some(_, a, _) -> a
                | None -> this.appearance
        let x, y, w, h =
            TabEdges.receiverHitRect edge appearance.tabHeight
                (thin.location.x, thin.location.y, thin.size.width, thin.size.height)
        Rect(Pt(x, y), Sz(w, h)), thin, appearance.tabActiveTabColor

    member private this.updateReceiver(window: Window, edge) =
        // No tabs in the window now: nothing to blur under.
        TabGlass.hideHost window.hwnd
        let hit, _, _ = this.receiverGeometry edge
        let img = Img(if hit.size.isEmptyArea then Sz(1, 1) else hit.size)
        let g = img.graphics
        // Keep the expanded area hit-testable after applying window opacity.
        let alpha = 255uy
        let hitAlpha = TabEdges.receiverPixelAlpha alpha
        // Layered windows need nonzero alpha for hit testing. No visible border.
        g.Clear(Color.FromArgb(hitAlpha, 0, 0, 0))
        window.update(img, hit.location, alpha)

    /// An edge's strip as it is drawn now, of an edge other than the top
    /// (for the strip window, and for pictures made without one).
    member this.renderEdge (edge: TabEdges.Edge) : Img =
        try
            let surface = this.directTabSurface edge
            let tabs =
                if TabEdges.runsHorizontally edge then this.renderBand (this.tsOn edge, surface)
                elif this.isAcross edge then this.renderAcross (edge, surface)
                else this.renderSide (edge, surface)
            if surface.IsSome then tabs else this.withAddButtons edge tabs
        with _ ->
#if DEBUG
            DragTrace.log (fun () -> sprintf "[strip] edge render failed edge=%A" edge)
#endif
            Img(Sz(1, 1))

    // The strip of an edge other than the top as its window shows it, and
    // where: the whole strip, or, while "hide inside tabs" has shrunk the
    // group, the sliver of a strip inside the window - its far side, against
    // the window's border, as the top strip's is (render).
    member this.presentEdge (edge: TabEdges.Edge) (bounds: Rect) : Img * Pt =
        let img = this.renderEdge edge
        let crop, at = this.edgePresentation(edge, bounds)
        // A failed render returns a minimal image; never crop beyond it.
        if img.size = Sz(1, 1) || crop.size = img.size then img, at
        elif crop.size.isEmptyArea then
            img.bitmap.Dispose()
            Img(Sz(1,1)), at
        else
            try Img(img.bitmap.Clone(crop.Rectangle, PixelFormat.Format32bppArgb)), at
            finally img.bitmap.Dispose()

    // Rotate each tab independently, preserving top-to-bottom strip order.
    // The right side can read downwards or retain its original upwards text.
    // Mirror the cross-axis offset with clockwise rotation to keep the baseline.
    member private this.renderSide (edge: TabEdges.Edge, surface: (Sz * int) option) : Img =
        try
            let ts = this.tsOn edge
            let logical = ts.size
            let size, start = defaultArg surface (logical, 0)
            let img = Img(Sz(max 1 size.height, max 1 size.width))
            use g = img.graphics
            let bg = if this.transparent then Color.FromArgb(0, 0, 0, 0) else Color.FromArgb(1, 1, 1, 1)
            use brush = new SolidBrush(bg)
            g.FillRectangle(brush, Rect(Pt(), img.size).Rectangle)
            g.TranslateTransform(0.0f, float32 start)
            for (pt, sprite) in List.rev (this.bandSprites ts) do
                let tabImg = (sprite :> ISprite).render
                let clockwise = this.sideTextClockwise edge
                let column = TabEdges.sideTabColumn clockwise logical.height pt.y tabImg.height
                tabImg.bitmap.RotateFlip(if clockwise then RotateFlipType.Rotate90FlipNone else RotateFlipType.Rotate270FlipNone)
                g.DrawImageUnscaled(tabImg.bitmap, Point(column, pt.x))
            img
        with _ ->
            Img(Sz(1, 1))

    // No draw correction any more. The former applyDrawCorrection pre-compressed
    // the rendered strip horizontally to cancel the drift between the OS bitmap
    // stretch and the mouse virtualization of a DPI-UNAWARE layered window. A
    // per-monitor aware window is not stretched at all, so that compression
    // would now BE the distortion it used to remove - and it re-sampled the
    // whole strip with HighQualityBicubic on every frame, which fought the very
    // sharpness this change is about. (It would also be dead code: it derived
    // its rate from GetDeviceCaps HORZRES vs DESKTOPHORZRES, and an aware
    // process gets the same physical value from both, so the rate is always 0.)
    member private this.render(ts: TabStripSprite<Tab>, shrunk: bool) : Img =
        // Only the group's active tab is active across all edge bands.
        let surface = this.directTabSurface TabEdges.Edge.Top
        let tabs =
            if this.hasOtherEdges then this.renderBand (ts, surface)
            else
                match surface with
                | Some(size, start) -> ts.renderIn(size, start)
                | None -> ts.render
        let img = if surface.IsSome then tabs else this.withAddButtons TabEdges.Edge.Top tabs
        if shrunk then
            // The clipped image is independent; release the full-size source.
            try img.clip(Rect(Pt(0, img.height - Dpi.px ts.scale 7), Sz(img.width, Dpi.px ts.scale 7)))
            finally img.bitmap.Dispose()
        else img

    member private this.withUpdate<'a> (f: unit -> 'a) : 'a =
        this.batch f

    member this.hwnd = hwndRef.Value
    
    member this.addTabWithState(tab, alignment, pinned, after, ?restoreOrder: TabOrder.Placed list -> IntPtr list, ?edge: TabEdges.Edge, ?alignmentEdge: TabEdges.Edge,
                                ?dockAfter: Tab, ?onDockApplied: unit -> unit) =
        this.batch <| fun () ->
            // Returning through any insertion path invalidates the departed edge.
            if departedEdgeSnapshot.tryFind(tab).IsSome then
                departedEdgeSnapshot <- departedEdgeSnapshot.remove tab
            if not (visualOrderCell.value.contains((=) tab)) then
                let (Tab hwnd) = tab
                let targetEdge = TabEdges.fallback this.allowedEdges (defaultArg edge (this.edgeOf tab))
                let sourceEdge = alignmentEdge |> Option.orElseWith (fun () -> Services.program.getWindowAlignmentEdge(hwnd))
                this.setEdgeEntry tab targetEdge
                match TabEdges.alignmentOnArrival sourceEdge targetEdge (Some alignment) with
                | Some value -> tabAlignmentCell.map(fun m -> m.add tab value)
                | None ->
                    tabAlignmentCell.map(fun m -> m.remove tab)
                    Services.program.setWindowAlignment(hwnd, None)
                Services.program.setWindowAlignmentEdge(hwnd, targetEdge)
                if pinned then pinnedTabsCell.set(pinnedTabsCell.value.add(tab))
                else pinnedTabsCell.set(pinnedTabsCell.value.remove(tab))
                let peers = visualOrderCell.value.list
                let stateOf t : TabOrder.DockState<TabAlign> =
                    { alignment = this.getTabAlign t; pinned = this.isPinned t; zone = this.visualZoneOf t }
                let dock =
                    dockAfter |> Option.filter (fun anchor -> this.edgeOf anchor = targetEdge)
                    |> Option.bind (fun anchor ->
                        TabOrder.planDock (stateOf tab) anchor stateOf (fun t -> this.edgeOf t = targetEdge)
                            (fun align pin -> TabEdges.zoneWithCentered centeredEdgesCell.value targetEdge
                                                  (if align = TopLeft then TabEdges.AlignStart else TabEdges.AlignEnd) pin) peers)
                let added =
                    match dock with
                    | Some(state, index) ->
                        // Centered strips keep the stored alignment for later
                        // uncentering, just as moveTabs does.
                        if not (this.isEdgeCentered targetEdge) then
                            tabAlignmentCell.map(fun m -> m.add tab state.alignment)
                        pinnedTabsCell.set(if state.pinned then pinnedTabsCell.value.add(tab) else pinnedTabsCell.value.remove(tab))
                        TabOrder.addTabAt tab state.zone index this.visualZoneOf peers
                    | None -> TabOrder.addTab tab (this.visualZoneOf tab) after this.visualZoneOf peers
                let ordered =
                    match restoreOrder with
                    | Some order ->
                        added |> List.map (fun (Tab h as t) -> TabOrder.placed h (this.visualZoneOf t))
                        |> order |> List.map Tab
                    | None -> added
                this.setOrder("join", List2(ordered))
                this.zorder <- zorderCell.value.append(tab)
#if DEBUG
                this.withContentSource("tab-added", fun () -> this.traceContent("front-order"))
#endif
                if dock.IsSome then onDockApplied |> Option.iter (fun notify -> notify())

    member this.addTabSlide tab (slide:Option<_>) =
        this.batch <| fun () ->
            this.addTabWithState(tab, this.getTabAlign(tab), this.isPinned(tab), None)
            slide.iter <| fun slide -> this.slide <- Some(slide)

    member this.addTab tab = this.addTabSlide tab None

    member this.removeTab tab =
        if previewTab = Some tab then dismissPreview()
        if !pendingTooltipTab = Some tab || shownTooltipTab = Some tab then
            tooltipTimer.Stop()
            pendingTooltipTab := None
            lastToolTipTab := None
            shownTooltipTab <- None
            tooltipForm.Visible <- false
        // The scaled-icon cache is keyed by source HICON, and Windows recycles
        // icon handles once the window that owned them is gone. Dropping the
        // cache whenever a tab leaves a strip is the cheap, coarse way to make
        // sure a recycled handle can never resurrect the previous window's
        // picture; the cache refills with one CopyImage per visible tab.
        ScaledIcon.invalidate()
        IconBitmapCache.clear()
        // A removed window can recycle its icon handle before the next draw.
        renderCache.Clear()
        Cell.beginUpdate()
        match tabEdgeCell.value.tryFind(tab) with
        | Some(edge) ->
            departedEdgeSnapshot <- departedEdgeSnapshot.add tab edge
            tabEdgeCell.map(fun m -> m.remove tab)
        | None ->
            if departedEdgeSnapshot.tryFind(tab).IsSome then
                departedEdgeSnapshot <- departedEdgeSnapshot.remove tab
        if pinnedTabsCell.value.contains(tab) then
            pinnedTabsCell.set(pinnedTabsCell.value.remove(tab))
        tabAlignmentCell.map(fun m -> m.remove tab)
        tabFillColor.map(fun m -> m.remove tab)
        tabUnderlineColor.map(fun m -> m.remove tab)
        tabBorderColor.map(fun m -> m.remove tab)
        this.setOrder("leave", visualOrderCell.value.where((<>) tab))
        this.zorder <- zorderCell.value.where((<>) tab)
        tabInfoCell.map(fun m -> m.remove tab)
#if DEBUG
        this.withContentSource("tab-removed", fun () -> this.traceContent("front-order"))
#endif
        Cell.endUpdate()

    // Reconcile at a settled membership boundary, never during tab arrival.
    member this.retainMemberTabs(isMember: Tab -> bool) =
        let stale = visualOrderCell.value.list |> List.filter (isMember >> not)
        if not stale.IsEmpty then
            this.batch (fun () -> stale |> List.iter this.removeTab)

    member this.tabs : Set2<Tab> = Set2(visualOrderCell.value)

    member this.visualOrder
        with get() : List2<_> = visualOrderCell.value


    // Where the tab being slid would land: the answer of the strip it is
    // being slid along. The index counts that strip's tabs without the
    // dragged ones; for the top strip, which comes first in the order, that
    // is the index into the whole list as well.
    member this.movedTab =
        match this.slide with
        | Some(tab, _) when this.hasOtherEdges -> (this.tsOn (this.edgeOf tab)).movedTab
        | _ -> this.ts.movedTab

    /// Keep the last edge when the dragged tab leaves before the drop.
    member this.slideEdge = this.slide |> Option.map (fun (tab, _) -> this.edgeOfThreadSafe tab)

    /// Keep the transferred tabs in their source order before computing the
    /// destination drop. The pivot need not have been the first selected tab.
    member this.prepareEdgeDragBlock(tabs: Tab list) =
        let moving = tabs |> List.distinct |> List.filter (fun t -> this.tabs.contains t)
        let mutable pending = moving
        let order =
            this.visualOrder.list |> List.map (fun t ->
                if List.contains t moving then
                    let next = List.head pending
                    pending <- List.tail pending
                    next
                else t)
        this.setVisualOrder(order, source = "reorder")
        this.dragGroup <- moving

    static member edgeAppearance(values: TabEdgeSettings.EdgeValues, current: TabAppearanceInfo, defaults: TabAppearanceInfo, scale: float) =
        let raw =
            { current with
                tabHeight = defaultArg values.tabHeight defaults.tabHeight
                tabMaxWidth = defaultArg values.tabMaxWidth defaults.tabMaxWidth
                tabPinnedTabWidth = defaultArg values.tabPinnedTabWidth defaults.tabPinnedTabWidth
                tabPinnedTabWidthIcon = defaultArg values.tabPinnedTabWidthIcon defaults.tabPinnedTabWidthIcon
                tabOverlap = defaultArg values.tabOverlap defaults.tabOverlap
                tabShape = values.tabShape |> Option.map TabShape.normalize |> Option.defaultValue defaults.tabShape }
        Dpi.scaleAppearance scale raw

    // The group's tabs as TabEdges sees them.
    member private this.placedTabs =
        visualOrderCell.value.list |> List.map (fun t ->
            TabEdges.placed t (this.edgeOf t)
                (if this.getTabAlign(t) = TopLeft then TabEdges.AlignStart else TabEdges.AlignEnd)
                (pinnedTabsCell.value.contains(t)))

    /// A drop on the strip of an edge other than the top (2-3, 2-4): where
    /// the strip reports the dragged tab or block landing, judged by the
    /// lengths it draws them with (TabEdges.dropOnStripAt), and put there
    /// with the strip's own smart pin (TabEdges.moveIntoStrip). Returns the
    /// moved tabs and their alignment, or None when the slide is not on that
    /// edge.
    member this.dropOnEdge(edge: TabEdges.Edge) : (Tab list * TabAlign) option =
        match this.slide with
        | Some(pivot, slideAt) when edge <> TabEdges.Edge.Top && this.slideEdge = Some edge ->
            // A strip written across judges the drop by its rows, all one
            // length, along the rows' own coordinates (acrossOf).
            let lengths, at =
                match this.acrossOf edge with
                | Some(layout) ->
                    ({ stripLength = float layout.layoutLength
                       tabOverlap = float layout.rows.overlap
                       pinnedLength = float layout.rows.length
                       unpinnedLength = float layout.rows.length } : TabEdges.StripLengths),
                    slideAt - layout.viewStart + layout.scroll
                | None ->
                    let ts = this.tsOn edge
                    let pinnedLength, unpinnedLength = ts.tabLengths
                    let overlap =
                        match edgePlacementCell.value.TryFind(edge) with
                        | Some((_, a, _)) -> float a.tabOverlap
                        | None -> float this.appearance.tabOverlap
                    ({ stripLength = float ts.size.width
                       tabOverlap = overlap
                       pinnedLength = pinnedLength
                       unpinnedLength = unpinnedLength } : TabEdges.StripLengths),
                    slideAt
            let dragGroup = dragGroupCell.value |> List.filter (fun t -> this.edgeOf t = edge)
            let moving = TabOrder.dropMembers this.tabs.contains pivot dragGroup
            let before = this.placedTabs
            let index, targetAlign = TabEdges.dropPositionWithCentered (this.isEdgeCentered edge) lengths (TabEdges.stripTabsOf edge before) dragGroup pivot at
            let after = TabEdges.moveIntoStripWithCentered centeredEdgesCell.value edge moving index (Some targetAlign) before
            let align =
                match TabEdges.alignmentAfterDrop pivot moving after with
                | Some(TabEdges.AlignStart) -> TopLeft
                | _ -> TopRight
            Cell.beginUpdate()
            for p in after do
                if List.contains p.id moving then
                    tabAlignmentCell.map(fun m -> m.add p.id (if p.align = TabEdges.AlignStart then TopLeft else TopRight))
                    this.setEdgeEntry p.id p.edge
                    if p.pinned && not (pinnedTabsCell.value.contains(p.id)) then
                        pinnedTabsCell.set(pinnedTabsCell.value.add(p.id))
                    elif not p.pinned && pinnedTabsCell.value.contains(p.id) then
                        pinnedTabsCell.set(pinnedTabsCell.value.remove(p.id))
            this.setOrder("reorder", List2(after |> List.map (fun p -> p.id)))
            this.normalizeVisualOrder()
            Cell.endUpdate()
            for t in moving do
                let finalIdx = visualOrderCell.value.tryFindIndex((=) t) |> Option.defaultValue 0
                monitor.tabMoved(t, finalIdx)
                tabMovedEvent.Trigger(t, finalIdx)
            Some(moving, align)
        | _ -> None

    // Single-tab move is just a special case of moveTabs (the group is a
    // 1-element list). Sharing the implementation ensures smart-pin uses
    // the same right-neighbor / left-neighbor rule for both single and
    // multi-tab drags.
    member this.moveTab(tab, index, ?newAlignment: TabAlign) =
        match newAlignment with
        | Some a -> this.moveTabs([tab], index, a)
        | None -> this.moveTabs([tab], index)

    // Multi-tab move: splice `tabs` (in the given order) into visualOrder at
    // `targetIndex`. Smart-pin: the whole group adopts the pin state of
    // the tab immediately to the RIGHT of the spliced group in the same
    // alignment zone (matches single-tab moveTab's intuition extended to
    // a group). If there is no right neighbor in the same alignment, the
    // left neighbor decides instead. If the group has no neighbor at all
    // in its alignment, the existing pin state is preserved.
    member this.moveTabs(tabs: Tab list, targetIndex: int, ?newAlignment: TabAlign) =
        // Reordering cannot add a tab that left while its drag was in flight.
        let tabs = tabs |> List.filter this.tabs.contains
        if List.isEmpty tabs then ()
        elif tabs |> List.forall (fun t -> this.edgeOf t = this.edgeOf tabs.Head && this.isEdgeCentered (this.edgeOf t)) then
            let edge = this.edgeOf tabs.Head
            let without = visualOrderCell.value.list |> List.filter (fun t -> not (List.contains t tabs))
            let index = without |> List.truncate (max 0 targetIndex) |> List.filter (fun t -> this.edgeOf t = edge) |> List.length
            let after = TabEdges.moveIntoStripWithCentered centeredEdgesCell.value edge tabs index None this.placedTabs
            Cell.beginUpdate()
            for p in after do
                if List.contains p.id tabs then
                    pinnedTabsCell.set(if p.pinned then pinnedTabsCell.value.add(p.id) else pinnedTabsCell.value.remove(p.id))
            this.setOrder("reorder", List2(after |> List.map (fun p -> p.id)))
            Cell.endUpdate()
            for t in tabs do
                let index = visualOrderCell.value.tryFindIndex((=) t) |> Option.defaultValue 0
                monitor.tabMoved(t, index)
                tabMovedEvent.Trigger(t, index)
        else
        Cell.beginUpdate()
        match newAlignment with
        | Some(a) ->
            for t in tabs do
                tabAlignmentCell.map(fun m -> m.add t a)
        | None -> ()
        let tabSet = Set.ofList tabs
        let cur = visualOrderCell.value.list
        let withoutTabs = cur |> List.filter (fun t -> not (Set.contains t tabSet))
        let safeIndex = max 0 (min withoutTabs.Length targetIndex)
        let newOrder =
            (withoutTabs |> List.truncate safeIndex)
            @ tabs
            @ (withoutTabs |> List.skip safeIndex)
        this.setOrder("reorder", List2(newOrder))
        // Smart-pin decision: look at the immediate right neighbor of the
        // spliced group in the same alignment zone. If absent, fall back
        // to the left neighbor.
        let pivot = List.head tabs
        let pivotAlign = this.getTabAlign pivot
        // A neighbour is a tab of the same strip: a tab of another edge that
        // happens to come next in the group's order is not beside it.
        let pivotEdge = this.edgeOf pivot
        let postOrder = visualOrderCell.value.list
        let groupLastIdx =
            postOrder
            |> List.mapi (fun i t -> i, t)
            |> List.filter (fun (_, t) -> Set.contains t tabSet)
            |> List.tryLast
            |> Option.map fst
        let groupFirstIdx =
            postOrder
            |> List.mapi (fun i t -> i, t)
            |> List.tryFind (fun (_, t) -> Set.contains t tabSet)
            |> Option.map fst
        let rightNeighbor =
            match groupLastIdx with
            | Some idx ->
                postOrder
                |> List.skip (idx + 1)
                |> List.tryFind (fun t ->
                    not (Set.contains t tabSet) && this.getTabAlign(t) = pivotAlign && this.edgeOf t = pivotEdge)
            | None -> None
        let leftNeighbor =
            match groupFirstIdx with
            | Some idx when idx > 0 ->
                postOrder
                |> List.truncate idx
                |> List.filter (fun t ->
                    not (Set.contains t tabSet) && this.getTabAlign(t) = pivotAlign && this.edgeOf t = pivotEdge)
                |> List.tryLast
            | _ -> None
        // Smart-pin: only flip pin state when the group ENTERS the other
        // zone. Concretely:
        //   - All-unpinned group whose RIGHT neighbor is pinned -> pin
        //     (the group has slid into the pinned zone from the right edge
        //     of unpinned).
        //   - All-pinned group whose LEFT neighbor is unpinned -> unpin
        //     (the group has slid out of the pinned zone past its right
        //     edge).
        // Other configurations leave the pin state alone — in particular,
        // an all-pinned group whose right neighbor is unpinned (= dropped
        // at the right end of its own zone) keeps its pin state.
        let groupIsPinned = pinnedTabsCell.value.contains(pivot)
        let shouldBePinned =
            if groupIsPinned then
                match leftNeighbor with
                | Some l when not (pinnedTabsCell.value.contains(l)) -> Some false
                | _ -> None
            else
                match rightNeighbor with
                | Some r when pinnedTabsCell.value.contains(r) -> Some true
                | _ -> None
        match shouldBePinned with
        | Some pin ->
            for t in tabs do
                if pin && not (pinnedTabsCell.value.contains(t)) then
                    pinnedTabsCell.set(pinnedTabsCell.value.add(t))
                elif not pin && pinnedTabsCell.value.contains(t) then
                    pinnedTabsCell.set(pinnedTabsCell.value.remove(t))
        | None -> ()
        this.normalizeVisualOrder()
        Cell.endUpdate()
        for t in tabs do
            let finalIdx =
                visualOrderCell.value.tryFindIndex((=) t) |> Option.defaultValue 0
            monitor.tabMoved(t, finalIdx)
            tabMovedEvent.Trigger(t, finalIdx)

    /// Keep writes and notifications together, including writes inside a batch.
    /// Receivers defer reading the final order until the batch has finished.
    member private this.setOrder(source: string, order: List2<Tab>) =
        let before = visualOrderCell.value.list
        visualOrderCell.set(order)
        if TaskbarOrderPolicy.orderChanged before order.list then orderChangedEvent.Trigger(source)

    member this.orderChanged = orderChangedEvent.Publish

    member this.tabMoved = tabMovedEvent.Publish

    member private this.frontOrder(order: List2<Tab>) =
        let handles = order.list |> List.map (fun (Tab h) -> h)
        let dimmed =
            (match contentHold with Some(_, _, prepared) -> prepared | None -> this.effectiveDimmedTabs.items.list)
            |> List.map (fun (Tab h) -> h)
            |> VirtualDesktopGroups.excludeSharedDimmed this.desktopShared |> Set.ofList
        VirtualDesktopGroups.stripFrontOrder (Set.ofList handles) dimmed None handles

    member this.zorder
        with get() = zorderCell.value
        and set(zorder:List2<Tab>) =
            let before = zorderCell.value.tryHead
            let order =
                match contentHold with
                | Some(_, prepared, _) ->
                    // A tab that arrives during a hold is not in the held order; losing
                    // it here would leave it undrawn, since a strip draws its z-order.
                    let held = prepared.where(this.tabs.contains)
                    held.appendList(zorder.where(fun t -> this.tabs.contains t && not (held.any((=) t))))
                | None -> zorder.where(this.tabs.contains)
            let _, ordered = this.frontOrder(order)
            let order = List2(ordered |> List.map Tab)
            if zorderCell.value.list <> order.list then
#if DEBUG
                if before <> order.tryHead then
                    DragTrace.log (fun () ->
                        let handle = Option.map (fun (Tab h) -> h.ToInt64()) >> Option.defaultValue 0L
                        sprintf "[dockDrag] selection reason=strip-zorder strip=%X before=%X after=%X"
                            (this.hwnd.ToInt64()) (handle before) (handle order.tryHead))
#endif
                zorderCell.set(order)
                this.traceContent("front-order")
            // A tab that becomes the active one on a strip written across is
            // scrolled into sight. (No other strip scrolls.)
            if edgeWindows.Count > 0 && zorderCell.value.tryHead <> before then
                zorderCell.value.tryHead |> Option.iter this.scrollToShow

    member this.sprite = this.ts.sprite

    /// How far the top strip's layout (this.sprite) starts along its window.
    member this.topTabAreaStart : int = this.tabAreaStart TabEdges.Edge.Top
            
    member this.isShrunk
        with get() = isShrunkCell.value
        and set(newValue) = isShrunkCell.set(newValue)

    member this.isShrunkOn edge =
        if TabEdges.isTopOnly this.allowedEdges && (edge = TabEdges.Edge.Top || not (this.hasCloseAllOn edge)) then this.isShrunk
        else Set.contains edge shrunkEdgesCell.value

    member this.setShrunkOn(edge, value) =
        let current = shrunkEdgesCell.value
        let next = if value then Set.add edge current else Set.remove edge current
        if next <> current then shrunkEdgesCell.set(next)

    member this.pinnedTabs = pinnedTabsCell.value

    member this.isPinned(tab) = pinnedTabsCell.value.contains(tab)

    // ----- Multi-tab selection passthrough -----
    // WindowGroup owns the canonical selection set (per-hwnd). TabStrip
    // mirrors it in Tab form so the per-tab sprite construction can read it
    // without an extra hwnd→Tab translation per draw. WindowGroup pushes
    // updates here whenever its selectedTabsCell changes.
    member this.selectedTabs = selectedTabsCell.value
    member this.setSelectedTabs(newSet: Set2<Tab>) =
        if selectedTabsCell.value <> newSet then
            selectedTabsCell.set(newSet)
    member this.isTabSelected(tab) = selectedTabsCell.value.contains(tab)

    // Thread-safe version for cross-thread reads (reads from volatile snapshot)
    member this.isPinnedThreadSafe(tab) = pinnedTabsSnapshot.contains(tab)

    // Thread-safe visual order for cross-thread reads (reads from volatile snapshot)
    member this.visualOrderThreadSafe = visualOrderSnapshot

    // Canonical visual zone for a tab: left-pinned (0), left-unpinned (1),
    // right-pinned (2), right-unpinned (3). The stored visualOrder list is kept
    // sorted by this zone so that it exactly matches the on-screen left-to-right order.
    // Public, and deferring to TabOrder.zoneOf, because the session restore has
    // to compute an order that already agrees with the zones (see
    // setVisualOrder): a caller that guessed at them would have its list
    // quietly re-sorted by the normalize below, and a check run against a
    // second copy of the rule would not be checking this one.
    // With tabs on several edges the zones are TabEdges': the edge first,
    // then these four. A top tab's zone is the same number either way.
    member this.centeredTabEdges
        with get() = centeredEdgesSnapshot
        and set(value) =
            Cell.beginUpdate()
            try
                centeredEdgesCell.set(value)
                centeredEdgesSnapshot <- value
                this.normalizeVisualOrder()
            finally Cell.endUpdate()

    member this.isEdgeCentered edge = TabEdges.isCentered centeredEdgesCell.value edge

    member this.setEdgeCentered(edge) =
        this.centeredTabEdges <- TabEdges.setCentered centeredEdgesCell.value edge true

    member this.setEdgeAlign(edge, align) =
        Cell.beginUpdate()
        centeredEdgesCell.set(TabEdges.setCentered centeredEdgesCell.value edge false)
        centeredEdgesSnapshot <- centeredEdgesCell.value
        this.setTabsAlign((this.bandOf edge).list, align)
        Cell.endUpdate()

    member this.visualZoneOf(tab) =
        TabEdges.zoneWithCentered centeredEdgesCell.value (this.edgeOf tab)
            (if this.getTabAlign(tab) = TopLeft then TabEdges.AlignStart else TabEdges.AlignEnd)
            (pinnedTabsCell.value.contains(tab))

    // Re-sort the stored list into canonical visual order while preserving the
    // relative order within each zone (stable sort).
    member private this.normalizeVisualOrder() =
        let current = visualOrderCell.value.list
        let sorted = current |> List.sortBy this.visualZoneOf
        if sorted <> current then
            this.setOrder("reorder", List2(sorted))

    // Put the whole strip into the given left-to-right order in one step.
    //
    // moveTab cannot express this. It takes ONE tab and an index into the
    // whole list, and normalizeVisualOrder then re-sorts by zone, so an index
    // that would carry the tab across a zone boundary is silently undone -
    // which is why reordering a group a tab at a time did nothing whatever
    // when the group's tabs were not all aligned the same way. Here the caller
    // has already worked out the complete order zone by zone, so the normalize
    // only confirms it.
    //
    // Alignment and pin state are left alone: this is a reorder, not a move.
    // In particular the smart-pin rule of moveTabs must NOT run - a restore is
    // putting the saved pin state back, not deriving a new one from whichever
    // neighbours the restore happens to have produced so far.
    member this.setVisualOrder(desired: Tab list, ?source: string) =
        let before = visualOrderCell.value.list
        let present = Set.ofList before
        let kept = desired |> List.filter present.Contains |> List.distinct
        // A tab the caller left out keeps its place, at the end, rather than
        // disappearing from the strip's own list.
        let keptSet = Set.ofList kept
        let missing = before |> List.filter (fun t -> not (keptSet.Contains t))
        Cell.beginUpdate()
        this.setOrder(defaultArg source "restore", List2(kept @ missing))
        this.normalizeVisualOrder()
        Cell.endUpdate()
        let after = visualOrderCell.value.list
        if after <> before then
            // The same notification a move sends: the taskbar plugin and the
            // group's own mirror of the order both listen for it. Only the
            // positions that actually changed are announced, each with its
            // final index and in ascending order, which is what the mirror's
            // one-at-a-time move needs to arrive at the same list.
            after |> List.iteri (fun i t ->
                if (before |> List.tryItem i) <> Some(t) then
                    monitor.tabMoved(t, i)
                    tabMovedEvent.Trigger(t, i))

    member this.pinTab(tab) =
        if not (pinnedTabsCell.value.contains(tab)) then
            pinnedTabsCell.set(pinnedTabsCell.value.add(tab))
            this.normalizeVisualOrder()

    member this.unpinTab(tab) =
        if pinnedTabsCell.value.contains(tab) then
            pinnedTabsCell.set(pinnedTabsCell.value.remove(tab))
            this.normalizeVisualOrder()

    member this.pinAll(?edge: TabEdges.Edge) =
        let targets = edge |> Option.map this.bandOf |> Option.defaultValue visualOrderCell.value
        let initial = if edge.IsSome then pinnedTabsCell.value else Set2<Tab>()
        pinnedTabsCell.set(targets.fold initial (fun s t -> s.add(t)))
        this.normalizeVisualOrder()

    member this.unpinAll(?edge: TabEdges.Edge) =
        let remaining =
            match edge with
            | Some e -> (this.bandOf e).fold pinnedTabsCell.value (fun s t -> s.remove(t))
            | None -> Set2<Tab>()
        pinnedTabsCell.set(remaining)
        this.normalizeVisualOrder()

    // Get tabs in same alignment group as the given tab, in visual order.
    // Of its own strip: "to the left / right" and the alignment groups are
    // counted on one edge, never across (3-3). The whole list while the top
    // edge is the only one.
    member private this.sameAlignGroup(tab) =
        let tabAlign = this.getTabAlign(tab)
        (this.bandOf (this.edgeOf tab)).list |> List.filter (fun t -> this.getTabAlign(t) = tabAlign)

    // Tabs to the left of (and including) the given tab in visual order, regardless of alignment or pin state
    member private this.visualLeftTabs(tab) =
        let order = (this.bandOf (this.edgeOf tab)).list
        match order |> List.tryFindIndex ((=) tab) with
        | Some idx -> order |> List.take (idx + 1)
        | None -> []

    // Tabs to the right of (and including) the given tab in visual order, regardless of alignment or pin state
    member private this.visualRightTabs(tab) =
        let order = (this.bandOf (this.edgeOf tab)).list
        match order |> List.tryFindIndex ((=) tab) with
        | Some idx -> order |> List.skip idx
        | None -> []

    // Count of tabs to the left (including the tab itself) in visual order, regardless of alignment or pin state
    member this.countToLeft(tab) =
        this.visualLeftTabs(tab) |> List.length

    // Count of tabs to the right (including the tab itself) in visual order, regardless of alignment or pin state
    member this.countToRight(tab) =
        this.visualRightTabs(tab) |> List.length

    // Pin all visual-left tabs of the given tab (including the tab itself), regardless of alignment
    member this.pinLeftTabs(tab) =
        Cell.beginUpdate()
        this.visualLeftTabs(tab)
        |> List.filter (fun t -> not (pinnedTabsCell.value.contains(t)))
        |> List.iter (fun t ->
            pinnedTabsCell.set(pinnedTabsCell.value.add(t)))
        this.normalizeVisualOrder()
        Cell.endUpdate()

    // Pin all visual-right tabs of the given tab (including the tab itself), regardless of alignment
    member this.pinRightTabs(tab) =
        Cell.beginUpdate()
        this.visualRightTabs(tab)
        |> List.filter (fun t -> not (pinnedTabsCell.value.contains(t)))
        |> List.iter (fun t ->
            pinnedTabsCell.set(pinnedTabsCell.value.add(t)))
        this.normalizeVisualOrder()
        Cell.endUpdate()

    // Unpin all visual-left tabs of the given tab (including the tab itself), regardless of alignment
    member this.unpinLeftTabs(tab) =
        Cell.beginUpdate()
        this.visualLeftTabs(tab)
        |> List.filter (fun t -> pinnedTabsCell.value.contains(t))
        |> List.iter (fun t ->
            pinnedTabsCell.set(pinnedTabsCell.value.remove(t)))
        this.normalizeVisualOrder()
        Cell.endUpdate()

    // Unpin all visual-right tabs of the given tab (including the tab itself), regardless of alignment
    member this.unpinRightTabs(tab) =
        Cell.beginUpdate()
        this.visualRightTabs(tab)
        |> List.filter (fun t -> pinnedTabsCell.value.contains(t))
        |> List.iter (fun t ->
            pinnedTabsCell.set(pinnedTabsCell.value.remove(t)))
        this.normalizeVisualOrder()
        Cell.endUpdate()

    // Count of same-alignment tabs to the left (including the tab itself), regardless of pin state
    member this.alignCountToLeft(tab) =
        let group = this.sameAlignGroup(tab)
        match group |> List.tryFindIndex ((=) tab) with
        | Some idx -> idx + 1
        | None -> 0

    // Count of same-alignment tabs to the right (including the tab itself), regardless of pin state
    member this.alignCountToRight(tab) =
        let group = this.sameAlignGroup(tab)
        match group |> List.tryFindIndex ((=) tab) with
        | Some idx -> group.Length - idx
        | None -> 0

    // Change alignment of same-alignment tabs to the left (including the tab itself)
    member this.alignLeftTabs(tab, newAlignment) =
        if this.isEdgeCentered (this.edgeOf tab) then () else
        let group = this.sameAlignGroup(tab)
        match group |> List.tryFindIndex ((=) tab) with
        | Some idx ->
            let tabsToAlign = group |> List.take (idx + 1)
            tabsToAlign |> List.iter (fun t ->
                tabAlignmentCell.map(fun m -> m.add t newAlignment))
            this.normalizeVisualOrder()
        | None -> ()

    // Change alignment of same-alignment tabs to the right (including the tab itself)
    member this.alignRightTabs(tab, newAlignment) =
        if this.isEdgeCentered (this.edgeOf tab) then () else
        let group = this.sameAlignGroup(tab)
        match group |> List.tryFindIndex ((=) tab) with
        | Some idx ->
            let tabsToAlign = group |> List.skip idx
            tabsToAlign |> List.iter (fun t ->
                tabAlignmentCell.map(fun m -> m.add t newAlignment))
            this.normalizeVisualOrder()
        | None -> ()

    member this.isMouseOver = isMouseOverExport :> ICellOutput<_>

    member this.getAlignment direction = alignment.value

    member this.setAlignment((direction, newAlignment)) =
        alignment.set(newAlignment)
        defaultAlignmentCell.set(newAlignment)

    member this.clearTabsAlign(tabs: Tab list) =
        tabAlignmentCell.map(fun m ->
            tabs |> List.fold (fun (acc: Map2<Tab, TabAlign>) tab -> acc.remove tab) m)
        this.normalizeVisualOrder()

    member this.clearTabAlign(tab) = this.clearTabsAlign([tab])

    member this.setTabAlign(tab, newAlignment) =
        if TabEdges.canAlignTabs centeredEdgesCell.value ([tab] |> List.map this.edgeOf) then
            let (Tab hwnd) = tab
            Services.program.setWindowAlignmentEdge(hwnd, this.edgeOf tab)
            tabAlignmentCell.map(fun m -> m.add tab newAlignment)
            // Restore canonical visual ordering after changing alignment
            this.normalizeVisualOrder()


    // Change several tabs' alignment as ONE operation (single map update +
    // single normalize). Aligning them one at a time sends each converted tab
    // to the far end of the destination zone in turn, which reverses the
    // group's relative order on an all-left <-> all-right switch.
    member this.setTabsAlign(tabs: Tab list, newAlignment) =
        if TabEdges.canAlignTabs centeredEdgesCell.value (tabs |> List.map this.edgeOf) then
            for (Tab hwnd as tab) in tabs do
                Services.program.setWindowAlignmentEdge(hwnd, this.edgeOf tab)
            tabAlignmentCell.map(fun m ->
                tabs |> List.fold (fun (acc: Map2<Tab, TabAlign>) t -> acc.add t newAlignment) m)
            this.normalizeVisualOrder()


    member this.setEdgeDefaultAlignments(values) =
        if edgeDefaultAlignments.value <> values then
            edgeDefaultAlignments.set(values)
            if this.hasOtherEdges then this.normalizeVisualOrder()

    member private this.defaultAlignOn edge =
        TabEdges.defaultAlignment edge defaultAlignmentCell.value edgeDefaultAlignments.value

    member this.getTabAlign(tab) =
        if this.isEdgeCentered (this.edgeOf tab) then TopLeft else
        match tabAlignmentCell.value.tryFind(tab) with
        | Some(a) -> a
        | None -> this.defaultAlignOn (this.edgeOf tab)

    // The tab's own alignment, None when it simply follows the group's side:
    // the distinction the global per-window map keeps, for another group of
    // the same window to take over as it is.
    member this.explicitTabAlignThreadSafe(tab) = tabAlignmentSnapshot.tryFind(tab)
            
    member this.direction = if showInsideCell.value then TabDown else TabUp
    
    member this.tabInfo tab : TabInfo = 
        tabInfoCell.value.tryFind(tab).def({
            text = ""
            isRenamed = false
            iconSmall = System.Drawing.SystemIcons.Application
            iconBig = System.Drawing.SystemIcons.Application
            previewSize = fun() -> Sz(1,1)
            preview = fun() -> Img(Sz(1,1))
        })

    member this.setTabInfo((tab, tabInfo)) = 
        tabInfoCell.map(fun m -> m.add tab tabInfo)
            
    // Where a tab is in its own strip's layout (along the strip for a left
    // strip, see logicalPt).
    // A row written across: where it starts along the strip, then across.
    // In the strip's window: past the place the close-all button keeps at
    // the strip's start (tabAreaStart), which is nothing without one.
    member this.tabLocation (tab: Tab) =
        let edge = this.edgeOf tab
        let start = this.tabAreaStart edge
        let at : Pt =
            if this.isAcross edge then
                match this.acrossOf edge |> Option.bind (fun layout -> layout.rowOf tab) with
                | Some(x, y, _) -> Pt(y, x)
                | None -> Pt()
            else (this.tsOn edge).tabLocation tab
        if start = 0 then at else Pt(at.x + start, at.y)

    member private this.tryTabLocation (tab: Tab) =
        let edge = this.edgeOf tab
        let start = this.tabAreaStart edge
        let at =
            if this.isAcross edge then
                this.acrossOf edge
                |> Option.bind (fun layout -> layout.rowOf tab)
                |> Option.map (fun (x, y, _) -> Pt(y, x))
            else (this.tsOn edge).tryTabLocation tab
        at |> Option.map (fun p -> Pt(p.x + start, p.y))

    member this.dragTabLocation (tab:Tab, previewWidth:int) : Pt=
        // MouseDown needs only geometry. Rendering here would send PrintWindow
        // to the application even when the press never becomes a drag.

        // Create a TabStrip with scaled size and single tab, keeping the
        // dragged tab's alignment so a right-aligned tab stays at the right
        // end of the preview
        let baseTabStrip = this.tsBase(TabUp)
        let singleTabAligns = Map2<Tab, TabAlign>().add tab (this.getTabAlign(tab))
        let scaledTabStrip = {
            baseTabStrip with
                size = Sz(previewWidth, baseTabStrip.size.height)
                centered = false
                tabAlignments = singleTabAligns
                visualOrder = List2([tab])  // Only the dragged tab
                zorder = List2([tab])
        }

        // Return the tab location in the scaled strip
        scaledTabStrip.tabLocation(tab)

    // Share the source sprite and physical geometry between the pointer anchor
    // and painting. Constructing the sprite does not capture the window.
    member private this.dragEdgeSprite(tab: Tab) =
        let edge = this.edgeOf tab
        match this.acrossOf edge |> Option.bind (fun layout -> layout.rowOf tab) with
        | Some(_, _, sprite) -> sprite.size, (fun () -> sprite.render)
        | None ->
            let sprite = (this.tsOn edge).tabSpriteRec(tab)
            let sideways = not (TabEdges.runsHorizontally edge)
            let size = if sideways then Sz(sprite.size.height, sprite.size.width) else sprite.size
            size, (fun () ->
                let img = (sprite :> ISprite).render
                if sideways then
                    let clockwise = this.sideTextClockwise edge
                    img.bitmap.RotateFlip(if clockwise then RotateFlipType.Rotate90FlipNone else RotateFlipType.Rotate270FlipNone)
                img)

    member private this.dragEdgePlacement(tab: Tab, previewSize: Sz, tabSize: Sz) =
        let align = if this.getTabAlign(tab) = TopLeft then TabEdges.AlignStart else TabEdges.AlignEnd
        let (w,h), (tx,ty), (wx,wy) =
            TabEdges.dragPreviewPlacement (this.edgeOf tab) align
                (previewSize.width, previewSize.height) (tabSize.width, tabSize.height)
        Sz(w,h), Pt(tx,ty), Pt(wx,wy)

    member this.dragImageOffset(tab: Tab, previewSize: Sz, clickOffset: Pt) =
        if this.edgeOf tab = TabEdges.Edge.Top then
            let at = this.dragTabLocation(tab, previewSize.width)
            let ratio = float previewSize.width / float (this.bounds: Rect).width
            at.add(Pt(int(float clickOffset.x * ratio), clickOffset.y))
        else
            let size, _ = this.dragEdgeSprite(tab)
            let _, at, _ = this.dragEdgePlacement(tab, previewSize, size)
            at.add(this.logicalPt (this.edgeOf tab) clickOffset)

    member this.dragPreviewWindowOffset(tab: Tab, previewSize: Sz) =
        if this.edgeOf tab = TabEdges.Edge.Top then None
        else
            let size, _ = this.dragEdgeSprite(tab)
            let _, _, windowAt = this.dragEdgePlacement(tab, previewSize, size)
            Some windowAt

    member this.dragImage (tab:Tab) : Img=
        if this.edgeOf tab = TabEdges.Edge.Top then this.dragTopImage(tab)
        else
            let preview: Img = this.tabInfo(tab).preview()
            try
                let tabSize, render = this.dragEdgeSprite(tab)
                let size, tabAt, windowAt = this.dragEdgePlacement(tab, preview.size, tabSize)
                let tabImg = render()
                try
                    let img = Img(size)
                    use g = img.graphics
                    g.DrawImageUnscaled(preview.bitmap, windowAt.Point)
                    g.DrawImageUnscaled(tabImg.bitmap, tabAt.Point)
                    img
                finally tabImg.bitmap.Dispose()
            finally preview.bitmap.Dispose()

    member private this.dragTopImage (tab:Tab) : Img=
        // Get the window preview to determine the target size
        let bmpHwnd : Img = this.tabInfo(tab).preview()
        let previewWidth = bmpHwnd.width

        // Calculate the scale ratio
        let scaleRatio = float(previewWidth) / float(this.size.width)

        // Create a TabStrip with scaled size and single tab, keeping the
        // dragged tab's alignment (see dragTabLocation)
        let baseTabStrip = this.tsBase(TabUp)
        let singleTabAligns = Map2<Tab, TabAlign>().add tab (this.getTabAlign(tab))
        let scaledTabStrip = {
            baseTabStrip with
                size = Sz(previewWidth, baseTabStrip.size.height)
                centered = false
                tabAlignments = singleTabAligns
                visualOrder = List2([tab])  // Only the dragged tab
                zorder = List2([tab])
        }

        // Render the scaled tab strip
        let fullStripImg = scaledTabStrip.render

        // Combine the tab strip with the window preview
        let bmpOverlay = Img(Sz(previewWidth, bmpHwnd.height + fullStripImg.height - this.contentOffset))
        let gCapture = bmpOverlay.graphics
        gCapture.DrawImage(fullStripImg.bitmap, Point.Empty)
        gCapture.DrawImage(bmpHwnd.bitmap, new Point(0, this.size.height - this.contentOffset))
        gCapture.Dispose()
        bmpOverlay

    member this.setTabBgColor((tab, color)) =
        match color with
        | Some(color) ->
            tabBgColor.map(fun m -> m.add tab color)
        | None ->
            tabBgColor.map(fun m -> m.remove tab)

    member this.setTabFillColor(tab, color : Color option) =
        match color with
        | Some(c) ->
            tabFillColor.map(fun m -> m.add tab c)
            // Mutually exclusive: clear underline and border when setting fill
            tabUnderlineColor.map(fun m -> m.remove tab)
            tabBorderColor.map(fun m -> m.remove tab)
        | None -> tabFillColor.map(fun m -> m.remove tab)

    member this.getTabFillColor(tab) = tabFillColor.value.tryFind(tab)

    // Thread-safe versions for cross-thread reads
    member this.getTabFillColorThreadSafe(tab) = tabFillColorSnapshot.tryFind(tab)

    member this.setTabUnderlineColor(tab, color : Color option) =
        match color with
        | Some(c) ->
            tabUnderlineColor.map(fun m -> m.add tab c)
            // Mutually exclusive: clear fill and border when setting underline
            tabFillColor.map(fun m -> m.remove tab)
            tabBorderColor.map(fun m -> m.remove tab)
        | None -> tabUnderlineColor.map(fun m -> m.remove tab)

    member this.getTabUnderlineColor(tab) = tabUnderlineColor.value.tryFind(tab)

    member this.getTabUnderlineColorThreadSafe(tab) = tabUnderlineColorSnapshot.tryFind(tab)

    member this.setTabBorderColor(tab, color : Color option) =
        match color with
        | Some(c) ->
            tabBorderColor.map(fun m -> m.add tab c)
            // Mutually exclusive: clear fill and underline when setting border
            tabFillColor.map(fun m -> m.remove tab)
            tabUnderlineColor.map(fun m -> m.remove tab)
        | None -> tabBorderColor.map(fun m -> m.remove tab)

    member this.getTabBorderColor(tab) = tabBorderColor.value.tryFind(tab)

    member this.getTabBorderColorThreadSafe(tab) = tabBorderColorSnapshot.tryFind(tab)

    member this.setButtonModes(closeMode, pinMode) =
        let modes = TabButtonPolicy.normalize closeMode, TabButtonPolicy.normalize pinMode
        if buttonModesCell.value <> modes then buttonModesCell.set modes

    // The appearance and the monitor scale it was computed at are ONE value:
    // the appearance carries the already-scaled heights and indents, `scale`
    // covers the constants the sprite tree writes itself. Taking them as a
    // pair means no caller can push a 150% appearance while the sprites still
    // draw at 100%, which is the state a window crossing a monitor boundary
    // would otherwise be in for a frame. setPlacement pushes the same scale
    // again, with the bounds it produced.
    member this.setTabAppearance(appearance, scale: float) =
        Cell.beginUpdate()
        if appearanceCell.value <> Some(appearance) then appearanceCell.set(Some(appearance))
        if scaleCell.value <> scale then scaleCell.set(scale)
        Cell.endUpdate()

    // Runs f with this strip's cell listeners held back, so the strip renders
    // once for everything f changes. The strip has its own cell scope, so a
    // WindowGroup update does not batch it: one foreground change in the
    // system rendered every group's strip about eight times in a row (zorder,
    // foreground, appearance, four placement cells, visibility).
    member this.batch<'a> (f: unit -> 'a) : 'a =
        Cell.beginUpdate()
        try f()
        finally Cell.endUpdate()
            
    member this.contentBounds 
        with get() = contentBoundsCell.value
        and set(value) = contentBoundsCell.set(value)
            
    member this.foreground 
        with get() = foregroundCell.value
        and set(value) =
            let value = match contentHold with Some(tab, _, _) -> tab | None -> value
            let value = value |> Option.bind (fun tab ->
                let preferred = zorderCell.value.moveToEnd((=) tab)
                this.frontOrder(preferred) |> fst |> Option.map Tab)
            // Pushed on every foreground change in the system; setting the
            // same tab again would only render the strip again.
            if value <> this.foreground then
#if DEBUG
                DragTrace.log (fun () ->
                    let handle = Option.map (fun (Tab h) -> h.ToInt64()) >> Option.defaultValue 0L
                    sprintf "[dockDrag] selection reason=strip-foreground strip=%X before=%X after=%X"
                        (this.hwnd.ToInt64()) (handle this.foreground) (handle value))
#endif
                prevForegroundCell.set(this.foreground)
                foregroundCell.set(value)
                this.traceContent("foreground")
            
    member this.bounds = this.window.bounds

    member this.setPlacement(placement) =
        // The placement is pushed again on every foreground change, mostly
        // unchanged: set only what differs, and render once for all of it.
        this.batch <| fun () ->
            if showInsideCell.value <> placement.showInside then showInsideCell.set(placement.showInside)
            if sizeCell.value.record <> placement.bounds.size.record then sizeCell.set(placement.bounds.size)
            if locationCell.value.record <> placement.bounds.location.record then locationCell.set(placement.bounds.location)
            // The scale that produced these bounds. It travels with the placement
            // instead of being re-derived here so the decorator and the strip can
            // never disagree about which monitor the strip is on.
            if scaleCell.value <> placement.scale then scaleCell.set(placement.scale)

    member this.setDimmedTabs(tabs: Tab list) = this.batch (fun () ->
        let requested =
            (match contentHold with Some(_, _, prepared) -> prepared | None -> tabs)
            |> List.filter this.tabs.contains |> List.map (fun (Tab h) -> h)
        let shared = this.desktopShared
        let accepted = VirtualDesktopGroups.excludeSharedDimmed shared requested
#if DEBUG
        if accepted <> requested then
            VirtualDesktopTrace.handover (fun () ->
                let handles xs = xs |> List.sort |> List.map (fun (h: IntPtr) -> sprintf "%X" (h.ToInt64())) |> String.concat ","
                sprintf "strip-dimmed-filter strip=%X source=%s requested=%s excluded=%s held=%b"
                    (this.hwnd.ToInt64()) lastContentSource (handles requested)
                    (requested |> List.filter shared.Contains |> handles) contentHold.IsSome)
#endif
        let tabs = accepted |> List.map Tab |> List.sort
        if dimmedTabsCell.value.items.list <> (Set2(List2(tabs))).items.list then
            dimmedTabsCell.set(Set2(List2(tabs)))
            this.traceContent("dimmed")
        // The order and dimming must settle in the same transaction.
        this.zorder <- zorderCell.value
        this.foreground <- foregroundCell.value)

    // Directly submit the prepared pixels even inside the outer mouse batch.
    // Its eventual listener pass will see the same image and skip submission.
    member this.prepareDesktopSwitch(tab, order, dimmed, ?source: string) =
        heldDesktopShared <- (VirtualDesktopGroups.Live.snapshot()).stripShared
        contentHold <- Some(Some tab, order, dimmed)
        this.withContentSource(defaultArg source "click-preparation", fun () ->
            this.zorder <- order
            this.foreground <- Some tab
            this.setDimmedTabs(dimmed))

    // Submit all edge strips without waiting for the outer Cell batch.
    member this.presentSnapAnimation() = this.update()

    // The title bar is painted into the same strip image. Backdrops precede
    // their strips so DWM registers them in back-to-front order.
    // Reuse rendered alpha only when it describes the pixels still on screen.
    // The caller owns the returned bitmap; no persistent snapshot cache is added.
    member this.snapAnimationMask(hwnd: IntPtr) =
        match this.edgeOfHwnd hwnd with
        | None -> None
        | Some edge ->
            let cached =
                if edge = TabEdges.Edge.Top then
                    lastPresentation |> Option.map (fun (image,_,_) -> image.bitmap.Clone() :?> Bitmap)
                else
                    match edgePresentations.TryGetValue edge with
                    | true, (pixels,_,_,size,_,_) ->
                        let bitmap = new Bitmap(size.width, size.height, PixelFormat.Format32bppArgb)
                        try
                            let data = bitmap.LockBits(Rectangle(0,0,size.width,size.height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb)
                            try
                                for y in 0..size.height-1 do
                                    System.Runtime.InteropServices.Marshal.Copy(pixels, y*size.width*4, data.Scan0 + nativeint (y*data.Stride), size.width*4)
                            finally bitmap.UnlockBits(data)
                            Some bitmap
                        with _ -> bitmap.Dispose(); reraise()
                    | _ -> None
            cached |> Option.map (fun bitmap ->
                if not (this.titleBarOn edge) then bitmap
                else
                    use original = bitmap
                    let image = Img(bitmap)
                    let coverage = this.titleBarCoverage edge image.size
                    try
                        let appearance =
                            match edgePlacementCell.value.TryFind edge with
                            | Some(_,a,_) when edge <> TabEdges.Edge.Top -> a
                            | _ -> this.appearance
                        let alignments = (this.bandOf edge).list |> List.map this.getTabAlign |> Set.ofList
                        let leading,trailing =
                            if this.isEdgeCentered edge then true,true
                            elif alignments = Set.singleton TopLeft then false,true
                            elif alignments = Set.singleton TopRight then true,false
                            elif alignments.IsEmpty then
                                let atStart = this.defaultAlignOn edge = TopLeft
                                not atStart,atStart
                            else true,true
                        let glass = TabGlass.titleBar image coverage appearance.tabBarBackground appearance.tabBarBorder
                                                       edge leading trailing (this.titleBarFrameRows edge)
                        glass.bitmap
                    finally coverage.bitmap.Dispose())

    member this.snapAnimationBands =
        TabEdges.priority |> List.collect (fun edge ->
            let hwnd = this.hwndOf edge
            let window = _os.windowFromHwnd(hwnd)
            if hwnd = IntPtr.Zero || not window.isVisible || window.bounds.size.isEmptyArea then []
            else
                let horizontal = TabEdges.runsHorizontally edge
                let alignments = (this.bandOf edge).list |> List.map this.getTabAlign |> Set.ofList
                let anchor =
                    if this.isEdgeCentered edge then 0.5
                    elif alignments = Set.singleton TopRight ||
                         (alignments.IsEmpty && this.defaultAlignOn edge = TopRight) then 1.0
                    else 0.0
                let handles = (TabGlassHost.snapBackdrop hwnd |> Option.toList) @ [hwnd]
                handles |> List.map (fun h -> h, horizontal, anchor, (_os.windowFromHwnd(h)).bounds))

    member this.presentDesktopSwitch() =
#if DEBUG
        paintReason <- "click-preparation"
#endif
        this.update()
#if DEBUG
        let clock = System.Diagnostics.Stopwatch.StartNew()
#endif
        let result = StripComposition.DwmFlush()
#if DEBUG
        VirtualDesktopTrace.handover (fun () ->
            sprintf "strip-flush strip=%X result=%d elapsedMs=%.3f sequence=%d"
                (this.hwnd.ToInt64()) result clock.Elapsed.TotalMilliseconds paintSequence)
#endif
        ()

    member this.holdDesktopContent() =
        heldDesktopShared <- (VirtualDesktopGroups.Live.snapshot()).stripShared
        match zorderCell.value.tryHead with
        | Some tab -> contentHold <- Some(foregroundCell.value, zorderCell.value, dimmedTabsCell.value.items.list)
        | None -> ()

    member this.releaseDesktopSwitch() =
        contentHold <- None
        heldDesktopShared <- Set.empty

    member this.desktopNoticeTick with set(value: uint32 option) =
        if layeredWindowCell.value.IsSome then
            for strip in this.hwnd :: this.edgeHwnds do
                TabGlassHost.cloakChanged strip
#if DEBUG
        desktopNoticeTickValue <- value
#else
        ()
#endif

    member this.visible 
        with get() = visibleCell.value
        and set(value) =
            if not value then dismissPreview()
            if visibleCell.value <> value then visibleCell.set(value)
            
    member this.transparent 
        with get() = transparentCell.value
        and set(value) = transparentCell.set(value)

    member this.slide
        with get() : (Tab * int) option = slideCell.value
        and set(value) =
            if value.IsSome then dismissTooltip()
            slideCell.set(value)

    // Drag capture belongs to another window, so this strip may miss MouseUp.
    member this.endDragCapture() =
        tooltipDragActive <- false
        capturedCell.set(None)

    member this.tooltipDragging
        with get() = tooltipDragActive
        and set(value) =
            tooltipDragActive <- value
            if value then dismissTooltip()

    member this.dragGroup
        with get() : Tab list = dragGroupCell.value
        and set(value: Tab list) = dragGroupCell.set(value)

    /// Match the top strip's owner (currently none). Visibility is controlled
    /// explicitly for every strip by the group's desktop state.
    member this.setEdgeOwners(owner: Window) =
        for w in edgeWindows.Values do
            _os.windowFromHwnd(w.hwnd).setParent(owner)

    /// Keep the other edges' windows in the top strip's layer, below it and
    /// above the window in front (`front`). Only a window out of that range
    /// is moved - directly below the top strip - so that whatever the top
    /// edge guard keeps directly below the top strip stays where it is.
    member this.followTopStrip(front: IntPtr) =
        if edgeWindows.Count > 0 then
            let top = this.hwnd
            let topIsTopMost = this.window.isTopMost
            for w in edgeWindows.Values do
                try
                    let window = _os.windowFromHwnd(w.hwnd)
                    if topIsTopMost && not window.isTopMost then window.makeTopMost()
                    elif not topIsTopMost && window.isTopMost then window.makeNotTopMost()
                    let inPlace =
                        TopEdgeGuardPlacement.isAbove top w.hwnd &&
                        (front = IntPtr.Zero || TopEdgeGuardPlacement.isAbove w.hwnd front)
                    if not inPlace then window.insertAfter(top)
                with _ -> ()

    /// Raised by destroy while the other edges' windows still exist, for
    /// whoever registered them somewhere (as places to drop on) to take them
    /// off again: once they are gone, edgeHwnds is empty.
    member this.destroying = destroyingEvent.Publish

    member this.destroy() = 
        this.finishTitleBarDrag(false, "destroy")
        titleBarTimer.Dispose()
        IconBitmapCache.clear()
        ScaledIcon.invalidate()
        destroyed <- true
        glassSubscription |> Option.iter (fun subscription -> subscription.Dispose())
        glassSubscription <- None
        hostStripSubscription |> Option.iter (fun subscription -> subscription.Dispose())
        hostStripSubscription <- None
        edgePresentations.Clear()
        edgePixelBuffers.Clear()
        renderCache.Clear()
        lastPresentation <- None
        (try destroyingEvent.Trigger() with _ -> ())
        eventHandlersCell.value.items.iter(fun d -> d.Dispose())
        // Each window's glass backdrop goes with it.
        for hwnd in this.hwnd :: [ for w in edgeWindows.Values -> w.hwnd ] do
            WheelSwitchTargets.remove hwnd
            try TabGlass.forget hwnd with _ -> ()
        // Every edge's window, whatever happens to any one of them.
        for w in List.ofSeq edgeWindows.Values do
            try (w :?> IDisposable).Dispose() with _ -> ()
        edgeWindows.Clear()
        edgeHwndsSnapshot.publish([])
        layeredWindowCell.value.iter <| fun w -> (w :?> IDisposable).Dispose()
        dragScrollTimer.Dispose()
        dismissPreview()
        previewTimer.Dispose()
        preview.Dispose()
        tooltipTimer.Dispose()
        tooltipHideTimer.Dispose()
        tooltipForm.Dispose()
        this.window.destroy()
            
    // (A point of the top strip's window: taken into the layout where the
    // close-all button keeps a place at the strip's start.)
    member this.tryHit(pt: Pt) : Option<_> =
        this.hitOn TabEdges.Edge.Top pt

namespace Bemo

open System
open System.Drawing
open System.Windows.Forms
open System.Runtime.InteropServices

// Base constructors and finalizers can call overrides before the panel is initialized.
type SnapPanelWindow() =
    inherit Form()
    [<DefaultValue>]
    val mutable private cleanup: Action

    member this.EnableBuffering() = this.DoubleBuffered <- true

    member this.SetCleanup(callback: unit -> unit) =
        this.cleanup <- Action(callback)

    override this.ShowWithoutActivation = true
    override this.CreateParams =
        let cp = base.CreateParams
        cp.ExStyle <- cp.ExStyle ||| 0x08000000 ||| 0x00000080 ||| 0x00000008
        cp
    override this.WndProc(m: Message byref) =
        if m.Msg = 0x21 then m.Result <- IntPtr(3) // MA_NOACTIVATE
        else base.WndProc(&m)
    override this.Dispose(disposing) =
        try
            if disposing && not (isNull this.cleanup) then
                let callback = this.cleanup
                this.cleanup <- null
                callback.Invoke()
        finally
            base.Dispose(disposing)

// Event handlers are attached after construction; no derived constructor self reference.
module SnapPanel =
    // Keep a passed-through press with its original recipient until release.
    // A press already consumed by this panel still owns its repeats and release.
    let escapeInput held passed blocked code message key =
        let down = message = 0x100 || message = 0x104
        let up = message = 0x101 || message = 0x105
        if code < 0 || key <> 0x1B || not (down || up) then false, passed
        else
            let pass = not held && (passed || blocked)
            not pass, (down && pass)

    let hasEscapeModifier isDown =
        [0x10; 0x11; 0x12; 0x5B; 0x5C] |> List.exists isDown

    let private gate = obj()
    let mutable private active: SnapPanelWindow option = None
    let mutable private pending: SnapPanelWindow list = []

    // Cancel queued shows as well as the visible panel, on each owning UI thread.
    let closeAll () =
        let panels = lock gate (fun () ->
            active <- None
            pending)
        for panel in panels do
            let close () = if not panel.IsDisposed then panel.Close()
            if not panel.IsDisposed then
                try
                    if panel.InvokeRequired then panel.BeginInvoke(Action(close)) |> ignore
                    else close()
                with :? InvalidOperationException -> ()

    // Subscribe once before any panel is registered, including pending shows.
    let private menuSubscription = lazy (Win32Menu.beforeShow.Add(fun () -> closeAll()))

    // Either mouse button keeps its panel alive until the toggle is handled.
    let keepOpenForButton (_rightButton: bool) (bounds: Rectangle) (point: Point) =
        bounds.Contains(point)

    // Close on the previous group's UI thread before showing on the new one.
    // Pending requests also participate, so rapid switches cannot leave two panels.
    let showExclusive (form: SnapPanelWindow) =
        menuSubscription.Force()
        let handle = form.Handle
        let previous = lock gate (fun () ->
            let previous = pending
            pending <- form :: pending
            active <- Some form
            previous)
        form.Disposed.Add(fun _ -> lock gate (fun () ->
            pending <- pending |> List.filter (fun p -> not (obj.ReferenceEquals(p,form)))
            if active |> Option.exists (fun p -> obj.ReferenceEquals(p,form)) then active <- None))
        let show () =
            if not form.IsDisposed then
                let selected = lock gate (fun () -> active |> Option.exists (fun p -> obj.ReferenceEquals(p,form)))
                if selected then
                    try form.Show() with _ -> form.Dispose()
                else form.Dispose()
        let queueShow () =
            if not form.IsDisposed then
                try form.BeginInvoke(Action(show)) |> ignore
                with :? InvalidOperationException -> ()
        let mutable remaining = previous.Length
        let closed () =
            if System.Threading.Interlocked.Decrement(&remaining) = 0 then queueShow()
        if previous.IsEmpty then show()
        else
            for old in previous do
                let mutable completed = 0
                let complete () =
                    if System.Threading.Interlocked.Exchange(&completed, 1) = 0 then closed()
                // Disposal can discard a previously queued BeginInvoke callback.
                old.Disposed.Add(fun _ -> complete())
                if old.IsDisposed then complete()
                else
                    try old.BeginInvoke(Action(fun () ->
                        try if not old.IsDisposed then old.Close()
                        finally complete())) |> ignore
                    with :? InvalidOperationException -> complete()

    let private drawIcon (g: Graphics) (r: Rectangle) scale color mode region =
        let region = if mode = SnapPanelLayout.Move && region = 4 then 9 else region
        if r.Width > 0 && r.Height > 0 then
            let state = g.Save()
            try
                let cx, cy = float32 r.X + float32 (r.Width-1)/2.0f, float32 r.Y + float32 (r.Height-1)/2.0f
                let rotate angle =
                    g.TranslateTransform(cx,cy)
                    g.RotateTransform(angle)
                    g.TranslateTransform(-cx,-cy)
                match region with
                | 0 | 2 | 6 | 8 ->
                    let slot =
                        match region with
                        | 0 -> AddTabButton.SnapTopLeft
                        | 2 -> AddTabButton.SnapTopRight
                        | 6 -> AddTabButton.SnapBottomLeft
                        | _ -> AddTabButton.SnapBottomRight
                    AddTabButton.drawGlyph g r scale color slot
                | 1 | 3 | 5 | 7 ->
                    let angle = match region with 0 -> -135.0f | 1 -> -90.0f | 2 -> -45.0f | 3 -> 180.0f | 6 -> 135.0f | 7 -> 90.0f | 8 -> 45.0f | _ -> 0.0f
                    rotate angle
                    AddTabButton.drawGlyph g r scale color AddTabButton.SnapRight
                | _ ->
                    g.SmoothingMode <- Drawing2D.SmoothingMode.AntiAlias
                    let half = float32 r.Width * 0.275f
                    use pen = new Pen(color,max 1.0f (float32 r.Width * 0.065f))
                    if region=4 then
                        g.DrawRectangle(pen,cx-half,cy-half,2.0f*half,2.0f*half)
                        g.DrawLine(pen,cx-half,cy-half*0.55f,cx+half,cy-half*0.55f)
                    elif region=9 then
                        g.DrawRectangle(pen,cx-half*0.65f,cy-half*0.65f,1.3f*half,1.3f*half)
                        for sign in [-1.0f;1.0f] do
                            g.DrawLine(pen,cx+sign*half,cy,cx+sign*half*1.35f,cy)
                            g.DrawLine(pen,cx,cy+sign*half,cx,cy+sign*half*1.35f)
                    else
                        if region=11 then rotate 90.0f
                        g.DrawLine(pen,cx,cy-half,cx,cy+half)
                        for sign in [-1.0f;1.0f] do
                            let x offset = cx+sign*half*offset
                            g.DrawLine(pen,x 1.35f,cy,x 0.35f,cy)
                            g.DrawLine(pen,x 0.85f,cy-half*0.5f,x 0.35f,cy)
                            g.DrawLine(pen,x 0.85f,cy+half*0.5f,x 0.35f,cy)
            finally g.Restore(state)

    type TargetState = {
        Window: IntPtr
        Display: int
        Bounds: Rectangle
        Restored: Rectangle
        Minimized: bool
        Maximized: bool
    }

    let textFlags = TextFormatFlags.HorizontalCenter ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.EndEllipsis

    let createTextFont scale =
        use menuFont = SystemFonts.MenuFont
        new Font(menuFont.FontFamily, float32 (max 1 (int (12.0 * scale))), FontStyle.Regular, GraphicsUnit.Pixel)

    let measureModeLabels label scale =
        use font = createTextFont scale
        let widths = SnapPanelLayout.modes |> Array.map (fun mode ->
            TextRenderer.MeasureText(SnapPanelLayout.modeLabel label mode, font,
                                     Size(Int32.MaxValue,Int32.MaxValue), textFlags).Width)
        widths |> Array.max

    // Both previews resolve the same action and destination as the click route.
    let previewForHover calculate mode hover =
        hover |> Option.bind (fun (display, region) ->
            let direction, percent = SnapPanelLayout.actionForMode mode region
            let bounds: Rectangle = calculate display direction percent
            if bounds.Width > 0 && bounds.Height > 0 then Some bounds else None)

    let create (target: unit -> TargetState option) (displays: (IntPtr * Rectangle) array)
               (anchor: SnapPanelLayout.Anchor) (keepOpen: bool -> Point -> bool) (work: Rectangle) scale dark (label: string -> string)
               (preview: int -> string -> int option -> Rectangle) (previewSource: unit -> Rect option)
               (snap: int -> string -> int option -> unit) =
        let form = new SnapPanelWindow()
        let layout = SnapPanelLayout.panelWithLabelWidth (measureModeLabels label) scale work.Size (displays |> Array.map snd)
        let px n = max 1 (int (float n * layout.Scale))
        let width, height = layout.Size.Width, layout.Size.Height
        let rects, buttons = layout.Displays, layout.Buttons
        let modes = SnapPanelLayout.modes
        let mutable current = 0
        let mutable lastTarget = None
        let cache = System.Collections.Generic.Dictionary<int * string * int option, Rectangle>()
        let mutable mode = SnapPanelLayout.Snap None
        let mutable hover = None
        let mutable cancelHover = false
        let mutable closing = false
        let mutable mouseHook = IntPtr.Zero
        let mutable keyHook = IntPtr.Zero
        let timer = new Timer(Interval = 100)
        let placementPreview = new SnapPreview()
        let font = createTextFont layout.Scale
        let bg = if dark then DarkMode.darkSurface else SystemColors.Window
        let fg = if dark then DarkMode.darkText else SystemColors.WindowText
        let surface = if dark then DarkMode.darkPanel else SystemColors.Control
        let accent = if dark then DarkMode.darkAccent else SystemColors.Highlight
        let keys = [|"SnapTopLeftPercent"; "SnapTopPercent"; "SnapTopRightPercent"; "SnapLeftPercent"; "SnapMaximizeDisplay";
                      "SnapRightPercent"; "SnapBottomLeftPercent"; "SnapBottomPercent"; "SnapBottomRightPercent";
                      "SnapCenter"; "SnapCenterHorizontal"; "SnapCenterVertical"|]
        let mutable escapeHeld = false
        let mutable escapePassed = false
        let mutable releasedTicks = 0
        let close () =
            if not closing && not form.IsDisposed then
                closing <- true
                placementPreview.HideImmediately()
                try form.BeginInvoke(Action(fun () ->
                    if escapeHeld then form.Hide() else form.Close())) |> ignore
                with :? InvalidOperationException -> ()
        let refreshTarget () =
            let now = try target() with _ -> None
            if now <> lastTarget then
                lastTarget <- now
                cache.Clear()
                form.Invalidate()
            match now with
            | Some state -> current <- state.Display; true
            | None -> close(); false
        let cachedPreview i direction pct =
            let key = i, direction, pct
            match cache.TryGetValue(key) with
            | true, bounds -> bounds
            | _ ->
                let bounds = preview i direction pct
                cache.[key] <- bounds
                bounds
        let hoverDestination () =
            try previewForHover cachedPreview mode hover with _ -> None
        let updatePlacementPreview () =
            if closing || escapeHeld || not form.Visible || not (refreshTarget()) then
                placementPreview.HideImmediately()
            else
                match hoverDestination() with
                | Some bounds ->
                    let destination = Rect(Pt(bounds.X, bounds.Y), Sz(bounds.Width, bounds.Height))
                    let source = try previewSource() with _ -> None
                    // SnapPreview keeps its click-through, non-activating window below this HWND.
                    placementPreview.UpdateBounds(Some destination, dark, [form.Handle], ?startBounds = source)
                | None -> placementPreview.HideImmediately()
        let mouseProc = HOOKPROC(fun code wp lp ->
            if code >= 0 then
                let msg = wp.ToInt32()
                if msg = 0x201 || msg = 0x204 || msg = 0x207 || msg = 0x20B then
                    let point = POINT(Marshal.ReadInt32(lp, 0), Marshal.ReadInt32(lp, 4))
                    if WinUserApi.WindowFromPoint(point) <> form.Handle && not (keepOpen (msg = 0x204) (Point(point.X,point.Y))) then close()
            WinUserApi.CallNextHookEx(IntPtr.Zero, code, wp, lp))
        let keyProc = HOOKPROC(fun code wp lp ->
            let msg = wp.ToInt32()
            let consume =
                if code < 0 then false
                else
                    let modified = hasEscapeModifier (fun vk ->
                        (WinUserApi.GetAsyncKeyState(vk) &&& 0x8000s) <> 0s)
                    let consume, passed = escapeInput escapeHeld escapePassed modified code msg (Marshal.ReadInt32(lp))
                    escapePassed <- passed
                    consume
            if consume then
                if msg = 0x100 || msg = 0x104 then
                    // Keep the hook alive until the matching release has been swallowed.
                    escapeHeld <- true
                    placementPreview.HideImmediately()
                    releasedTicks <- 0
                    try form.BeginInvoke(Action(fun () -> form.Hide())) |> ignore
                    with :? InvalidOperationException -> ()
                else
                    escapeHeld <- false
                    closing <- false
                    close()
                1
            else WinUserApi.CallNextHookEx(IntPtr.Zero, code, wp, lp))
        form.SetCleanup(fun () ->
            timer.Dispose()
            placementPreview.Dispose()
            if mouseHook <> IntPtr.Zero then WinUserApi.UnhookWindowsHookEx(mouseHook) |> ignore
            if keyHook <> IntPtr.Zero then WinUserApi.UnhookWindowsHookEx(keyHook) |> ignore
            GC.KeepAlive(mouseProc)
            GC.KeepAlive(keyProc)
            cache.Clear()
            font.Dispose())
        form.FormBorderStyle <- FormBorderStyle.None
        form.ShowInTaskbar <- false
        form.StartPosition <- FormStartPosition.Manual
        form.AutoScaleMode <- AutoScaleMode.None
        form.ClientSize <- Size(width,height)
        form.Location <- SnapPanelLayout.placement work form.Size anchor
        form.EnableBuffering()
        form.BackColor <- bg
        form.Font <- font
        let updateHover next nextCancel =
            if hover <> next || cancelHover <> nextCancel then
                hover <- next
                cancelHover <- nextCancel
                form.Invalidate()
            updatePlacementPreview()
        form.VisibleChanged.Add(fun _ -> if not form.Visible then placementPreview.HideImmediately())
        form.FormClosing.Add(fun _ -> placementPreview.HideImmediately())
        form.MouseMove.Add(fun e ->
            if Control.MouseButtons = MouseButtons.None then
                updateHover (SnapPanelLayout.hitForMode rects mode e.Location) (layout.Cancel.Contains(e.Location))
            else updateHover None false)
        form.MouseDown.Add(fun _ -> updateHover None false)
        form.MouseLeave.Add(fun _ -> updateHover None false)
        form.MouseUp.Add(fun e ->
            updateHover None false
            if e.Button = MouseButtons.Left && not escapeHeld then
                if layout.Cancel.Contains(e.Location) then close()
                elif refreshTarget() then
                    match buttons |> Array.tryFindIndex (fun r -> r.Contains(e.Location)) with
                    | Some i -> mode <- modes.[i]; hover <- None; form.Invalidate()
                    | None ->
                        let command =
                            SnapPanelLayout.hitForMode rects mode e.Location |> Option.map (fun (i,r) ->
                                let direction, pct = SnapPanelLayout.actionForMode mode r
                                i, direction, pct)
                        command |> Option.iter (fun (i,d,p) ->
                            form.Close()
                            snap i d p))
        form.Shown.Add(fun _ ->
            WinUserApi.SetWindowPos(form.Handle, IntPtr(-1), 0, 0, 0, 0,
                SetWindowPosFlags.SWP_NOACTIVATE ||| SetWindowPosFlags.SWP_NOMOVE ||| SetWindowPosFlags.SWP_NOSIZE) |> ignore
            mouseHook <- WinUserApi.SetWindowsHookEx(WindowHookTypes.WH_MOUSE_LL, mouseProc, WinBaseApi.GetModuleHandle(IntPtr.Zero), 0)
            keyHook <- WinUserApi.SetWindowsHookEx(WindowHookTypes.WH_KEYBOARD_LL, keyProc, WinBaseApi.GetModuleHandle(IntPtr.Zero), 0)
            if mouseHook = IntPtr.Zero || keyHook = IntPtr.Zero then close()
            timer.Start())
        timer.Tick.Add(fun _ ->
            let now = Mon.all.list |> Seq.map (fun m -> m.hMonitor, m.displayRect.Rectangle) |> Seq.toArray
            if not (refreshTarget()) || Array.sortBy fst now <> Array.sortBy fst displays then close()
            updatePlacementPreview()
            let pressed vk = (WinUserApi.GetAsyncKeyState(vk) &&& 0x8000s) <> 0s
            if escapeHeld then
                // Allow queued hook notifications to consume key-up before fallback cleanup.
                releasedTicks <- if pressed 0x1B then 0 else releasedTicks + 1
                if releasedTicks >= 2 then
                    escapeHeld <- false
                    closing <- false
                    close()
            elif pressed 0x1B then close()
            elif [1;2;4;5;6] |> List.exists pressed then
                let p = Cursor.Position
                if WinUserApi.WindowFromPoint(POINT(p.X,p.Y)) <> form.Handle && not (keepOpen (pressed 2) p) then close())
        form.Paint.Add(fun e ->
            let validTarget = refreshTarget()
            let g = e.Graphics
            use brush = new SolidBrush(surface)
            use tint = new SolidBrush(Color.FromArgb(65, accent))
            use line = new Pen(SystemColors.ControlDark)
            use selected = new Pen(accent, float32 (px 3))
            let text (value: string) (rect: Rectangle) =
                if rect.Width > 0 && rect.Height > 0 then TextRenderer.DrawText(g, value, font, rect, fg,
                                    textFlags)
            for i in 0 .. buttons.Length-1 do
                g.FillRectangle(brush, buttons.[i])
                if mode = modes.[i] then g.DrawRectangle(selected, buttons.[i])
                text (SnapPanelLayout.modeLabel label modes.[i]) buttons.[i]
            g.FillRectangle(brush, layout.Cancel)
            if cancelHover then g.FillRectangle(tint, layout.Cancel)
            text (label "Cancel") layout.Cancel
            let destination = if validTarget then hoverDestination() else None
            for i in 0 .. rects.Length-1 do
                let r = rects.[i]
                g.FillRectangle(brush, r)
                if hover |> Option.exists (fun (monitor,_) -> monitor=i) then
                    destination |> Option.iter (fun bounds ->
                        let projected = SnapPanelLayout.project (snd displays.[i]) r bounds
                        let clipped = Rectangle.Intersect(r,projected)
                        if clipped.Width > 0 && clipped.Height > 0 then g.FillRectangle(tint, clipped))
                for region,cell in SnapPanelLayout.cellsForMode r mode do
                    let iconSize = min (px 28) (min cell.Width cell.Height)
                    let icon = Rectangle(cell.X+(cell.Width-iconSize)/2,cell.Y+(cell.Height-iconSize)/2,iconSize,iconSize)
                    let color = if hover = Some(i,region) then accent else fg
                    drawIcon g icon layout.Scale color mode region
                g.DrawRectangle((if i=current then selected else line), r)
            let caption =
                match hover with
                | Some (_,r) ->
                    let key =
                        if mode = SnapPanelLayout.Move then
                            match r with
                            | 0 -> "MoveEdgeTopLeft" | 1 -> "MoveEdgeTop" | 2 -> "MoveEdgeTopRight"
                            | 3 -> "MoveEdgeLeft" | 4 -> "SnapCenter" | 5 -> "MoveEdgeRight"
                            | 6 -> "MoveEdgeBottomLeft" | 7 -> "MoveEdgeBottom" | _ -> "MoveEdgeBottomRight"
                        elif mode = SnapPanelLayout.Snap None then
                            match r with
                            | 1 -> "SnapTop" | 3 -> "SnapLeft" | 5 -> "SnapRight" | 7 -> "SnapBottom"
                            | _ -> keys.[r]
                        else keys.[r]
                    let prefix = if mode = SnapPanelLayout.Move then label "MoveEdgeMenu" + " · " else ""
                    prefix + label key + (if r=4 then "" else match mode with SnapPanelLayout.Snap(Some p) -> sprintf " · %d%%" p | _ -> "")
                | None -> label "SnapPanelTitle"
            text caption layout.Caption
            text (label "SnapPanelHint") layout.Hint
            g.DrawRectangle(line,0,0,width-1,height-1))
        form

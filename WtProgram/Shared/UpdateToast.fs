namespace Bemo
open System
open System.Drawing
open System.Drawing.Drawing2D
open System.Windows.Forms
open System.Runtime.InteropServices

module private UpdateToastNative =
    [<DllImport("user32.dll")>]
    extern bool ShowWindow(nativeint hwnd, int command)
    [<DllImport("user32.dll")>]
    extern bool SetWindowPos(nativeint hwnd, nativeint after, int x, int y, int width, int height, uint32 flags)

// No constructor self reference: WinForms calls virtual members during construction.
type UpdateToastForm() =
    inherit Form()
    let resources = ResizeArray<IDisposable>()
    let presented = Event<unit>()
    let themeChanged = Event<bool>()
    let mutable animationTimer: Timer option = None
    let mutable animationArea: Rectangle option = None
    let mutable animationShape: Region option = None
    let mutable dismissing = false
    let mutable stackTimer: Timer option = None
    let stopAnimation () =
        let timer = animationTimer
        animationTimer <- None
        timer |> Option.iter (fun value -> value.Stop(); value.Dispose())
    // Resolve captions on demand so a progress/result replacement is copied as shown.
    member val ClipboardText = (fun () -> "") with get, set
    member this.CopyText() =
        if not dismissing && not this.IsDisposed then
            try Clipboard.SetText(this.ClipboardText()) with _ -> ()
    member _.IsDismissing = dismissing
    member _.Presented = presented.Publish
    member _.ThemeChanged = themeChanged.Publish
    member _.SetTheme dark = themeChanged.Trigger dark
    member _.NotifyPresented() = presented.Trigger()
    member private this.MoveClipped(x: int, y: int) =
        match animationArea, animationShape with
        | Some area, Some shape ->
            let clipAt left top = Rectangle(area.Left - left, area.Top - top, area.Width, area.Height)
            // Clip for both positions before moving, so no intermediate frame leaks.
            let transition = shape.Clone()
            transition.Intersect(clipAt this.Left this.Top)
            transition.Intersect(clipAt x y)
            this.Region <- transition
            this.Location <- Point(x, y)
            let visible = shape.Clone()
            visible.Intersect(clipAt x y)
            this.Region <- visible
        | _ -> this.Location <- Point(x, y)
    member private this.AnimateTo(target: int, duration: float, entering: bool) =
        stopAnimation()
        let start = this.Left
        let elapsed = System.Diagnostics.Stopwatch.StartNew()
        let timer = new Timer(Interval = 15)
        animationTimer <- Some timer
        timer.Tick.Add(fun _ ->
            if not this.IsDisposed && not this.Disposing &&
               (animationTimer |> Option.exists (fun current -> Object.ReferenceEquals(current, timer))) then
                let progress = min 1.0 (elapsed.Elapsed.TotalMilliseconds / duration)
                let eased = if entering then 1.0 - Math.Pow(1.0 - progress, 3.0) else progress * progress * progress
                this.MoveClipped(start + int (Math.Round(float (target - start) * eased)), this.Top)
                if progress >= 1.0 then
                    stopAnimation()
                    if not entering then
                        this.Close()
                        this.Dispose())
        timer.Start()
    member this.PrepareSlide(workArea: Rectangle, destination: Point) =
        stopAnimation()
        animationShape |> Option.iter (fun shape -> shape.Dispose())
        animationShape <- Some (if isNull this.Region then new Region(this.ClientRectangle) else this.Region.Clone())
        animationArea <- Some workArea
        // Start with an empty region before creating or showing the native window.
        let hidden = new Region()
        hidden.MakeEmpty()
        this.Region <- hidden
        this.Location <- Point(workArea.Right, destination.Y)
    member this.RefreshShape(shape: Region) =
        animationShape |> Option.iter (fun old -> old.Dispose())
        animationShape <- Some (shape.Clone())
        if animationArea.IsSome then this.MoveClipped(this.Left, this.Top)
        else this.Region <- shape.Clone()
    member this.SlideIn(target: int) =
        if not dismissing && not this.IsDisposed && not this.Disposing then
            this.AnimateTo(target, 300.0, true)
    member this.MoveStack(target: int) =
        stackTimer |> Option.iter (fun timer -> timer.Stop(); timer.Dispose())
        let start = this.Top
        let elapsed = System.Diagnostics.Stopwatch.StartNew()
        let timer = new Timer(Interval = 15)
        stackTimer <- Some timer
        timer.Tick.Add(fun _ ->
            if not this.IsDisposed then
                let progress = min 1.0 (elapsed.Elapsed.TotalMilliseconds / 300.0)
                let y = start + int (Math.Round(float (target - start) * (1.0 - Math.Pow(1.0 - progress, 3.0))))
                this.MoveClipped(this.Left, y)
                if progress >= 1.0 then
                    timer.Stop()
                    timer.Dispose()
                    stackTimer <- None)
        timer.Start()
    member this.Dismiss() =
        if dismissing || this.IsDisposed || this.Disposing then false
        else
            dismissing <- true
            this.Enabled <- false
            match animationArea with
            | Some area -> this.AnimateTo(area.Right, 200.0, false)
            | None -> this.Close(); this.Dispose()
            true
    member _.Own(resource: #IDisposable) =
        resources.Add(resource :> IDisposable)
        resource
    override this.Dispose(disposing: bool) =
        try
            if disposing then
                stopAnimation()
                stackTimer |> Option.iter (fun timer -> timer.Stop(); timer.Dispose())
                stackTimer <- None
                // Hide before the regions are cleared: an unclipped frame would flash
                // the full toast, possibly on the neighbouring monitor.
                if this.IsHandleCreated then UpdateToastNative.ShowWindow(this.Handle, 0) |> ignore // SW_HIDE
                let shape = animationShape
                animationShape <- None
                shape |> Option.iter (fun value -> value.Dispose())
                let rec clearRegions (control: Control) =
                    // The setter disposes the previous Region; base disposal sees null.
                    control.Region <- null
                    for child in control.Controls do clearRegions child
                clearRegions this
        finally
            try base.Dispose(disposing)
            finally
                if disposing then
                    let owned = resources.ToArray()
                    resources.Clear()
                    for resource in Array.rev owned do resource.Dispose()
    override this.ProcessCmdKey(message: Message byref, keyData: Keys) =
        if keyData = (Keys.Control ||| Keys.C) && not dismissing && not this.IsDisposed then
            this.CopyText()
            true
        else base.ProcessCmdKey(&message, keyData)
    override _.ShowWithoutActivation = true
    override this.CreateParams =
        let cp = base.CreateParams
        cp.ExStyle <- cp.ExStyle ||| 0x08000000 ||| 0x80 ||| 0x8
        cp
    override this.WndProc(message: Message byref) =
        if message.Msg = 0x21 then message.Result <- nativeint 3
        else base.WndProc(&message)

module UpdateToast =
    // Keep the entire menu on the toast's monitor instead of relying on monitor selection
    // from an overflowing popup. The menu opens to the left of the button, tops aligned;
    // without room below, it grows upward with the bottoms aligned.
    let menuPlacement (workArea: Rectangle) (button: Rectangle) (menuSize: Size) =
        let right = max (workArea.Left + menuSize.Width) (min workArea.Right button.Left)
        if button.Top >= workArea.Top && button.Top + menuSize.Height <= workArea.Bottom then
            Point(right, button.Top), ToolStripDropDownDirection.BelowLeft
        else
            let bottom = max (workArea.Top + menuSize.Height) (min workArea.Bottom button.Bottom)
            Point(right, bottom), ToolStripDropDownDirection.AboveLeft

    let private roundedPath width height diameter =
        let path = new GraphicsPath()
        try
            let w, h = width - 1, height - 1
            path.AddArc(0, 0, diameter, diameter, 180.0f, 90.0f)
            path.AddArc(w - diameter, 0, diameter, diameter, 270.0f, 90.0f)
            path.AddArc(w - diameter, h - diameter, diameter, diameter, 0.0f, 90.0f)
            path.AddArc(0, h - diameter, diameter, diameter, 90.0f, 90.0f)
            path.CloseFigure()
            path
        with _ -> path.Dispose(); reraise()

    // Explicit resources keep construction independent of settings and localization I/O.
    let build scale dark (icon: Icon) (title: string) (message: string)
              (updateText: string) (deferText: string) (settingsText: string) (settingsName: string) (copyText: string) (moreOptions: string) canOpenSettings onSettings canUpdate onUpdate onDefer =
        let form = new UpdateToastForm()
        let mutable dark = dark
        try
            let attach (control: #Control) =
                try form.Controls.Add(control); control
                with _ -> control.Dispose(); reraise()
            let setRegion (control: Control) (path: GraphicsPath) =
                let region = new Region(path)
                try control.Region <- region
                with _ ->
                    if not (Object.ReferenceEquals(control.Region, region)) then region.Dispose()
                    reraise()
            form.AutoScaleMode <- AutoScaleMode.None
            form.FormBorderStyle <- FormBorderStyle.None
            form.ControlBox <- false
            form.ShowInTaskbar <- false
            form.StartPosition <- FormStartPosition.Manual
            let px n = Dpi.px scale n
            let font = form.Own(new Font("Segoe UI", float32 (14.0 * scale), FontStyle.Regular, GraphicsUnit.Pixel))
            let bold = form.Own(new Font(font, FontStyle.Bold))
            form.Font <- font
            form.BackColor <- if dark then DarkMode.darkPanel else Color.FromArgb(243, 243, 243)
            form.ForeColor <- if dark then DarkMode.darkText else Color.FromArgb(26, 26, 26)
            let mutable border = if dark then DarkMode.darkBorder else Color.FromArgb(210, 210, 210)
            form.ThemeChanged.Add(fun value ->
                dark <- value
                form.BackColor <- if dark then DarkMode.darkPanel else Color.FromArgb(243, 243, 243)
                form.ForeColor <- if dark then DarkMode.darkText else Color.FromArgb(26, 26, 26)
                border <- if dark then DarkMode.darkBorder else Color.FromArgb(210, 210, 210)
                form.Invalidate(true))
            let margin, gap = px 16, px 8
            let textWidth text = (TextRenderer.MeasureText(text, font, Size(Int32.MaxValue, Int32.MaxValue), TextFormatFlags.SingleLine ||| TextFormatFlags.NoPrefix)).Width
            let buttonWidth = max ((px 364 - 2 * margin - gap) / 2) (max (textWidth updateText) (textWidth deferText) + px 24)
            let width = 2 * margin + gap + 2 * buttonWidth
            let image = form.Own(icon.ToBitmap())
            let picture = attach (new PictureBox())
            picture.Name <- "AppIcon"
            picture.Image <- image
            picture.SizeMode <- PictureBoxSizeMode.Zoom
            picture.SetBounds(margin, margin + px 6, px 16, px 16)
            let app = attach (new Label())
            app.Name <- "AppName"
            app.Text <- "WindowTabs"
            app.TextAlign <- ContentAlignment.MiddleLeft
            app.SetBounds(picture.Right + gap, margin, width - 2 * margin - px 64, px 28)
            let button name text primary closeOnClick bounds action =
                let b = attach (new Button())
                b.Name <- name
                b.Text <- text
                b.FlatStyle <- FlatStyle.Flat
                b.UseVisualStyleBackColor <- false
                b.UseMnemonic <- false
                b.Bounds <- bounds
                let mutable background = if primary then DarkMode.darkAccent elif dark then Color.FromArgb(60, 60, 60) else Color.FromArgb(250, 250, 250)
                let mutable hover = if primary then Color.FromArgb(25, 135, 220) elif dark then Color.FromArgb(76, 76, 76) else Color.FromArgb(228, 228, 228)
                b.BackColor <- background
                b.ForeColor <- if primary then Color.White else form.ForeColor
                b.FlatAppearance.BorderSize <- 0
                b.FlatAppearance.MouseOverBackColor <- hover
                b.FlatAppearance.MouseDownBackColor <- if dark then Color.FromArgb(90, 90, 90) else Color.FromArgb(205, 205, 205)
                form.ThemeChanged.Add(fun _ ->
                    background <- if primary then DarkMode.darkAccent elif dark then Color.FromArgb(60, 60, 60) else Color.FromArgb(250, 250, 250)
                    hover <- if primary then Color.FromArgb(25, 135, 220) elif dark then Color.FromArgb(76, 76, 76) else Color.FromArgb(228, 228, 228)
                    b.BackColor <- background
                    b.ForeColor <- if primary then Color.White else form.ForeColor
                    b.FlatAppearance.MouseOverBackColor <- hover
                    b.FlatAppearance.MouseDownBackColor <- if dark then Color.FromArgb(90, 90, 90) else Color.FromArgb(205, 205, 205))
                b.MouseEnter.Add(fun _ -> b.BackColor <- hover)
                b.MouseLeave.Add(fun _ -> b.BackColor <- background)
                let outline = form.Own(roundedPath b.Width b.Height (px 8))
                setRegion b outline
                b.Paint.Add(fun e ->
                    e.Graphics.SmoothingMode <- SmoothingMode.AntiAlias
                    use pen = new Pen((if primary then DarkMode.darkAccent else border), 1.0f)
                    e.Graphics.DrawPath(pen, outline))
                b.Click.Add(fun _ ->
                    if not form.IsDismissing && (name = "Close" || not (DialogState.isSwitching())) && (not primary || canUpdate()) then
                        if not closeOnClick || form.Dismiss() then action())
                b
            let close = button "Close" "×" false true (Rectangle(width - margin - px 28, margin, px 28, px 28)) ignore
            close.AccessibleName <- "Close"
            close.TabIndex <- 1
            let menu = form.Own(new ContextMenuStrip())
            menu.Font <- font
            menu.ShowImageMargin <- false
            let copy = new ToolStripMenuItem(copyText)
            copy.Name <- "CopyText"
            copy.Click.Add(fun _ -> form.CopyText())
            menu.Items.Add(copy) |> ignore
            if not (String.IsNullOrEmpty settingsText) then
                menu.Items.Add(new ToolStripSeparator()) |> ignore
                let item = new ToolStripMenuItem(settingsText)
                item.Name <- "OpenAutoUpdateSetting"
                item.Click.Add(fun _ -> if not (DialogState.isSwitching()) && canOpenSettings() then onSettings())
                menu.Items.Add(item) |> ignore
                menu.Opening.Add(fun _ -> item.Enabled <- not (DialogState.isSwitching()) && canOpenSettings())
            let lightRenderer = menu.Renderer
            let applyMenuTheme() =
                if dark then DarkMode.attachDarkContextMenuStripTheme menu
                else
                    menu.Renderer <- lightRenderer
                    menu.BackColor <- SystemColors.Control
                    menu.ForeColor <- SystemColors.ControlText
                    for item in menu.Items do
                        item.BackColor <- SystemColors.Control
                        item.ForeColor <- SystemColors.ControlText
            applyMenuTheme()
            form.ThemeChanged.Add(fun _ -> applyMenuTheme())
            let options = button "MoreOptions" "" false false (Rectangle(close.Left - gap - px 28, margin, px 28, px 28)) ignore
            options.AccessibleName <- moreOptions
            options.AccessibleRole <- AccessibleRole.ButtonMenu
            options.TabIndex <- 0
            options.Paint.Add(fun e ->
                e.Graphics.SmoothingMode <- SmoothingMode.AntiAlias
                use brush = new SolidBrush(options.ForeColor)
                let diameter = float32 (px 3)
                let centerX = float32 options.ClientSize.Width / 2.0f
                let centerY = float32 options.ClientSize.Height / 2.0f
                for offset in [-6; 0; 6] do
                    e.Graphics.FillEllipse(brush, centerX + float32 (px offset) - diameter / 2.0f, centerY - diameter / 2.0f, diameter, diameter))
            // The menu closes on the press by itself, so the click would reopen it.
            // Keep it open while the button is pressed and let the click toggle it.
            menu.Closing.Add(fun e ->
                if e.CloseReason = ToolStripDropDownCloseReason.AppClicked
                   && Control.MouseButtons = MouseButtons.Left
                   && not form.IsDismissing && options.IsHandleCreated
                   && options.RectangleToScreen(options.ClientRectangle).Contains(Cursor.Position) then
                    e.Cancel <- true)
            options.Click.Add(fun _ ->
                if form.IsDismissing then ()
                elif menu.Visible then menu.Close()
                else
                let workArea = Screen.FromControl(form).WorkingArea
                // ToolStrip constrains exceptionally large menus to the same work area.
                menu.MaximumSize <- workArea.Size
                let menuSize = menu.GetPreferredSize(Size.Empty)
                let buttonBounds = options.RectangleToScreen(options.ClientRectangle)
                let anchor, direction = menuPlacement workArea buttonBounds menuSize
                // Foreground ownership lets outside clicks and Escape dismiss the menu.
                WinUserApi.SetForegroundWindow(form.Handle) |> ignore
                menu.Show(options, options.PointToClient(anchor), direction))
            app.Width <- options.Left - gap - app.Left
            let label name text labelFont top =
                let control = attach (new Label())
                control.Name <- name
                control.Text <- text
                control.Font <- labelFont
                control.UseMnemonic <- false
                let measured = TextRenderer.MeasureText(text, labelFont, Size(width - 2 * margin, Int32.MaxValue), TextFormatFlags.WordBreak ||| TextFormatFlags.NoPrefix)
                control.SetBounds(margin, top, width - 2 * margin, measured.Height + px 4)
                control
            let heading = label "Title" title bold (close.Bottom + px 12)
            let body = label "Message" message font (heading.Bottom + px 4)
            let top = body.Bottom + px 16
            let update = button "Update" updateText true true (Rectangle(margin, top, buttonWidth, px 34)) onUpdate
            update.TabIndex <- 2
            let defer = button "Defer" deferText false true (Rectangle(update.Right + gap, top, buttonWidth, px 34)) onDefer
            defer.TabIndex <- 3
            form.ClipboardText <- fun () ->
                let title = [app.Text; heading.Text] |> List.filter (String.IsNullOrEmpty >> not) |> String.concat "\r\n"
                DialogClipboard.format title body.Text [update.Text; defer.Text; settingsName]
            // Only an explicit text click opts into keyboard input. Keep the native
            // no-activate styles and button/close behavior unchanged.
            for label in [app; heading; body] do
                label.MouseDown.Add(fun e ->
                    if e.Button = MouseButtons.Left && not form.IsDismissing then
                        WinUserApi.SetForegroundWindow(form.Handle) |> ignore)
            form.ClientSize <- Size(width, update.Bottom + margin)
            use outline = roundedPath form.Width form.Height (px 16)
            setRegion form outline
            form.Paint.Add(fun e ->
                e.Graphics.SmoothingMode <- SmoothingMode.AntiAlias
                use outline = roundedPath form.Width form.Height (px 16)
                use pen = new Pen(border, 1.0f)
                e.Graphics.DrawPath(pen, outline))
            form
        with _ -> form.Dispose(); reraise()

    let updateStatus scale (form: UpdateToastForm) text =
        let body = form.Controls.["Message"]
        body.Text <- text
        body.Top <- form.Controls.["Close"].Bottom + Dpi.px scale 12
        let measured = TextRenderer.MeasureText(text, body.Font, Size(body.Width, Int32.MaxValue), TextFormatFlags.WordBreak ||| TextFormatFlags.NoPrefix)
        body.Height <- measured.Height + Dpi.px scale 4
        form.ClientSize <- Size(form.ClientSize.Width, body.Bottom + Dpi.px scale 16)
        use outline = roundedPath form.Width form.Height (Dpi.px scale 16)
        use shape = new Region(outline)
        form.RefreshShape shape
        form.Invalidate()

    let buildStatus scale dark icon text copyText moreOptions =
        let form = build scale dark icon "" text "" "" "" "" copyText moreOptions (fun () -> false) ignore (fun () -> false) ignore ignore
        for name in ["Update"; "Defer"; "Title"] do form.Controls.[name].Visible <- false
        form.ClipboardText <- fun () ->
            DialogClipboard.format form.Controls.["AppName"].Text form.Controls.["Message"].Text []
        try
            updateStatus scale form text
            form
        with _ -> form.Dispose(); reraise()

    let show (form: UpdateToastForm) (workArea: Rectangle) scale =
        let margin = int (16.0 * scale)
        let destination = Point(workArea.Right - form.Width - margin, workArea.Bottom - form.Height - margin)
        form.PrepareSlide(workArea, destination)
        let hwnd = form.Handle
        UpdateToastNative.ShowWindow(hwnd, 4) |> ignore // SW_SHOWNOACTIVATE
        UpdateToastNative.SetWindowPos(hwnd, nativeint -1, form.Left, form.Top, form.Width, form.Height, 0x10u) |> ignore
        form.SlideIn(destination.X)
        form.NotifyPresented()

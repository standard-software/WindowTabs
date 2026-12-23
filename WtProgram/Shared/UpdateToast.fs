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
    let mutable animationTimer: Timer option = None
    let mutable animationArea: Rectangle option = None
    let mutable animationShape: Region option = None
    let mutable dismissing = false
    let stopAnimation () =
        let timer = animationTimer
        animationTimer <- None
        timer |> Option.iter (fun value -> value.Stop(); value.Dispose())
    member _.IsDismissing = dismissing
    member private this.MoveClipped(x: int) =
        match animationArea, animationShape with
        | Some area, Some shape ->
            let clipAt left = Rectangle(area.Left - left, area.Top - this.Top, area.Width, area.Height)
            // Clip for both positions before moving, so no intermediate frame leaks.
            let transition = shape.Clone()
            transition.Intersect(clipAt this.Left)
            transition.Intersect(clipAt x)
            this.Region <- transition
            this.Left <- x
            let visible = shape.Clone()
            visible.Intersect(clipAt x)
            this.Region <- visible
        | _ -> this.Left <- x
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
                this.MoveClipped(start + int (Math.Round(float (target - start) * eased)))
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
    member this.SlideIn(target: int) =
        if not dismissing && not this.IsDisposed && not this.Disposing then
            this.AnimateTo(target, 300.0, true)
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
    // from an overflowing popup. Prefer matching the button's bottom-right corner.
    let menuPlacement (workArea: Rectangle) (button: Rectangle) (menuSize: Size) =
        let right = max (workArea.Left + menuSize.Width) (min workArea.Right button.Right)
        if button.Bottom >= workArea.Top && button.Bottom + menuSize.Height <= workArea.Bottom then
            Point(right, button.Bottom), ToolStripDropDownDirection.BelowLeft
        else
            let bottom = max (workArea.Top + menuSize.Height) (min workArea.Bottom button.Top)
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
              (updateText: string) (deferText: string) (settingsText: string) (settingsName: string) canOpenSettings onSettings canUpdate onUpdate onDefer =
        let form = new UpdateToastForm()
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
            let border = if dark then DarkMode.darkBorder else Color.FromArgb(210, 210, 210)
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
                let background = if primary then DarkMode.darkAccent elif dark then Color.FromArgb(60, 60, 60) else Color.FromArgb(250, 250, 250)
                let hover = if primary then Color.FromArgb(25, 135, 220) elif dark then Color.FromArgb(76, 76, 76) else Color.FromArgb(228, 228, 228)
                b.BackColor <- background
                b.ForeColor <- if primary then Color.White else form.ForeColor
                b.FlatAppearance.BorderSize <- 0
                b.FlatAppearance.MouseOverBackColor <- hover
                b.FlatAppearance.MouseDownBackColor <- if dark then Color.FromArgb(90, 90, 90) else Color.FromArgb(205, 205, 205)
                b.MouseEnter.Add(fun _ -> b.BackColor <- hover)
                b.MouseLeave.Add(fun _ -> b.BackColor <- background)
                let outline = form.Own(roundedPath b.Width b.Height (px 8))
                setRegion b outline
                b.Paint.Add(fun e ->
                    e.Graphics.SmoothingMode <- SmoothingMode.AntiAlias
                    use pen = new Pen((if primary then DarkMode.darkAccent else border), 1.0f)
                    e.Graphics.DrawPath(pen, outline))
                b.Click.Add(fun _ ->
                    if not form.IsDismissing && (not primary || canUpdate()) then
                        if not closeOnClick || form.Dismiss() then action())
                b
            let close = button "Close" "×" false true (Rectangle(width - margin - px 28, margin, px 28, px 28)) ignore
            close.AccessibleName <- "Close"
            close.TabIndex <- 1
            let menu = form.Own(new ContextMenuStrip())
            menu.Font <- font
            menu.ShowImageMargin <- false
            let item = new ToolStripMenuItem(settingsText)
            item.Name <- "OpenAutoUpdateSetting"
            item.Click.Add(fun _ -> onSettings())
            menu.Items.Add(item) |> ignore
            menu.Opening.Add(fun _ -> item.Enabled <- canOpenSettings())
            if dark then DarkMode.attachDarkContextMenuStripTheme menu
            let settings = button "Settings" "" false false (Rectangle(close.Left - gap - px 28, margin, px 28, px 28)) ignore
            settings.AccessibleName <- settingsName
            settings.AccessibleRole <- AccessibleRole.ButtonMenu
            settings.TabIndex <- 0
            settings.Paint.Add(fun e ->
                AddTabButton.drawGlyph e.Graphics settings.ClientRectangle scale settings.ForeColor AddTabButton.Settings)
            settings.Click.Add(fun _ ->
                let workArea = Screen.FromControl(form).WorkingArea
                // ToolStrip constrains exceptionally large menus to the same work area.
                menu.MaximumSize <- workArea.Size
                let menuSize = menu.GetPreferredSize(Size.Empty)
                let buttonBounds = settings.RectangleToScreen(settings.ClientRectangle)
                let anchor, direction = menuPlacement workArea buttonBounds menuSize
                // Foreground ownership lets outside clicks and Escape dismiss the menu.
                WinUserApi.SetForegroundWindow(form.Handle) |> ignore
                menu.Show(settings, settings.PointToClient(anchor), direction))
            app.Width <- settings.Left - gap - app.Left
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
            form.ClientSize <- Size(width, update.Bottom + margin)
            let outline = form.Own(roundedPath form.Width form.Height (px 16))
            setRegion form outline
            form.Paint.Add(fun e ->
                e.Graphics.SmoothingMode <- SmoothingMode.AntiAlias
                use pen = new Pen(border, 1.0f)
                e.Graphics.DrawPath(pen, outline))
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

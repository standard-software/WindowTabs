namespace Bemo
open System
open System.Drawing
open System.Windows.Forms
open System.Runtime.InteropServices

module CloseTabsPanel =
    type EscapeAction = Pass | Hide | Swallow | Cancel

    let escapeAction held available code message key =
        if code < 0 || key <> 0x1B || not (held || available) then Pass
        elif message = 0x100 || message = 0x104 then
            if held then Swallow else Hide
        elif message = 0x101 || message = 0x105 then Cancel
        else Pass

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

    // Allow the initial repeat delay plus a full second for slow repeats and delivery jitter.
    let escapeQuietPeriod keyboardDelay =
        int64 (250 * (1 + max 0 (min 3 keyboardDelay)) + 1000)

    let escapeFallbackDue held keyboardDelay lastDownMs nowMs =
        held && nowMs - lastDownMs > escapeQuietPeriod keyboardDelay

    let placement (work: Rectangle) (size: Size) (bounds: Rectangle) anchor edge =
        let x, y =
            match anchor with
            | Some (button: Rectangle) ->
                let left = if button.Left + size.Width > work.Right then button.Right - size.Width else button.Left
                let top =
                    if defaultArg edge TabEdges.Edge.Top = TabEdges.Edge.Bottom then
                        if button.Top - size.Height < work.Top then button.Bottom else button.Top - size.Height
                    else
                        if button.Bottom + size.Height > work.Bottom then button.Top - size.Height else button.Bottom
                left, top
            | None -> bounds.Left + (bounds.Width - size.Width) / 2,
                      bounds.Top + (bounds.Height - size.Height) / 2
        Point(max work.Left (min x (work.Right - size.Width)),
              max work.Top (min y (work.Bottom - size.Height)))

    // Decide before activation, after MouseUp; no physical button state is needed.
    let activateBeforeClick closeAll leftButton panelOpen =
        not (closeAll && leftButton && panelOpen)

    let useActivationWorker closeAll leftButton confirm =
        not (closeAll && leftButton && confirm)

    let cancelThenActivate cancel activate =
        cancel()
        activate()

    // GetParent follows child parents and owned popups, but not ComboLBox.
    let belongsToPanel parent panel window =
        let rec walk seen current =
            if current = panel then true
            elif current = IntPtr.Zero || Set.contains current seen then false
            else walk (Set.add current seen) (parent current)
        walk Set.empty window

    let outsidePress droppedDown belongs leftButton onButton =
        not droppedDown && not belongs && not (leftButton && onButton)

module CloseTabsSelection =
    let allChecked (checkedItems: bool list) = checkedItems |> List.forall id

    let messageState (checkedItems: bool list) =
        let count = checkedItems |> List.filter id |> List.length
        (if count = checkedItems.Length then "CloseAllButtonQuestion" else "CloseSelectedButtonStatement"), count, count > 0

    let targets snapshot checkedItems current =
        List.zip snapshot checkedItems
        |> List.choose (fun (item, selected) -> if selected && Set.contains item current then Some item else None)

module CloseTabsFilter =
    let occupied edges = TabEdges.priority |> List.filter (fun edge -> List.contains edge edges)
    let visible filter edges = edges |> List.map (fun edge -> filter |> Option.forall ((=) edge))
    let targets visible checkedItems = List.map2 (&&) visible checkedItems
    let selectedOnly visible selected checkedItems =
        List.zip3 visible selected checkedItems |> List.forall (fun (shown, selected, checkedItem) -> not shown || selected = checkedItem)
    let toggle selectedOnly selected = selected |> List.map (fun value -> if selectedOnly then not value else value)

module CloseTabsTooltip =
    let captionArea (row: CheckBox) dpi =
        if row.FlatStyle = FlatStyle.Flat then SettingsCheckBoxLayout.darkCaptionArea row
        else
            let left = row.Padding.Left + int (Math.Round(17.0 * float dpi / 96.0))
            Rectangle(left, 0, max 1 (row.ClientSize.Width - left - row.Padding.Right), row.ClientSize.Height)

    let captionFlags = TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter |||
                       TextFormatFlags.SingleLine ||| TextFormatFlags.NoPrefix

    let textFor (row: CheckBox) =
        use graphics = row.CreateGraphics()
        let width = (captionArea row graphics.DpiX).Width
        let measured = TextRenderer.MeasureText(graphics, row.Text, row.Font,
                           Size(Int32.MaxValue, Int32.MaxValue), captionFlags)
        if measured.Width > width then row.Text else ""

    let padding = ThemedTooltip.padding
    let measure = ThemedTooltip.measure
    let draw graphics font text dark scale bounds =
        ThemedTooltip.draw graphics font text (TooltipColors.forTheme dark) scale bounds

type private CloseTabCheckBox() =
    inherit CheckBox()
    override this.IsInputKey(keyData: Keys) =
        match keyData &&& Keys.KeyCode with
        | Keys.Up | Keys.Down -> true
        | _ -> base.IsInputKey(keyData)

    override this.OnPaint(e: PaintEventArgs) =
        base.OnPaint(e)
        let caption = CloseTabsTooltip.captionArea this e.Graphics.DpiX
        use brush = new SolidBrush(this.BackColor)
        e.Graphics.FillRectangle(brush, caption)
        TextRenderer.DrawText(e.Graphics, this.Text, this.Font, caption, this.ForeColor,
            CloseTabsTooltip.captionFlags ||| TextFormatFlags.EndEllipsis)
        if this.Focused && this.ShowFocusCues then
            ControlPaint.DrawFocusRectangle(e.Graphics, caption, this.ForeColor, this.BackColor)

// Construction and layout do not depend on settings or a live group.
type CloseTabsDialog(names: string list, bounds: Rectangle, workArea: Rectangle,
                     scale: float, dark: bool, text: string -> string,
                     edges: TabEdges.Edge list, selected: bool list, ?initialChecks: bool list,
                     ?anchor: Rectangle, ?anchorEdge: TabEdges.Edge, ?onCloseAllButton: Point -> bool) as this =
    inherit DpiAwareDialog(usesSettingsScale = false)
    let mutable closing = false
    let mutable closedByButton = false
    let escapeHiding = Event<unit>()
    let mutable escapeHeld = false
    let mutable escapePassed = false
    let direction = new ComboBox(DropDownStyle = ComboBoxStyle.DropDownList)
    let escapeClock = System.Diagnostics.Stopwatch.StartNew()
    let mutable lastEscapeDownMs = 0L
    let escapeTimer = new Timer(Interval = 100)
    let mutable keyHook = IntPtr.Zero
    let removeKeyHook() =
        if keyHook <> IntPtr.Zero then
            WinUserApi.UnhookWindowsHookEx(keyHook) |> ignore
            keyHook <- IntPtr.Zero
    let keyProc = HOOKPROC(fun code wp lp ->
        let consumed =
            try
                let action =
                    if code < 0 then CloseTabsPanel.Pass
                    else
                        let message, key = wp.ToInt32(), Marshal.ReadInt32(lp)
                        let modified = CloseTabsPanel.hasEscapeModifier (fun vk ->
                            (WinUserApi.GetAsyncKeyState(vk) &&& 0x8000s) <> 0s)
                        let consume, passed = CloseTabsPanel.escapeInput escapeHeld escapePassed
                                                  (modified || direction.DroppedDown) code message key
                        escapePassed <- passed
                        if consume then CloseTabsPanel.escapeAction escapeHeld (this.Visible && not closing) code message key
                        else CloseTabsPanel.Pass
                match action with
                | CloseTabsPanel.Pass -> false
                | CloseTabsPanel.Swallow ->
                    lastEscapeDownMs <- escapeClock.ElapsedMilliseconds
                    true
                | CloseTabsPanel.Hide ->
                    // Retain the hook until release, even after the panel is hidden.
                    escapeHeld <- true
                    lastEscapeDownMs <- escapeClock.ElapsedMilliseconds
                    escapeTimer.Start()
                    closing <- true
                    closedByButton <- true
                    this.BeginInvoke(Action(fun () ->
                        if not this.IsDisposed then
                            escapeHiding.Trigger()
                            this.Hide())) |> ignore
                    true
                | CloseTabsPanel.Cancel ->
                    if not escapeHeld then closedByButton <- true
                    escapeHeld <- false
                    closing <- true
                    this.BeginInvoke(Action(fun () ->
                        if not this.IsDisposed then
                            this.DialogResult <- DialogResult.Cancel
                            this.Close())) |> ignore
                    true
            with _ -> false
        if consumed then 1 else WinUserApi.CallNextHookEx(IntPtr.Zero, code, wp, lp))
    let mutable mouseHook = IntPtr.Zero
    let removeMouseHook() =
        if mouseHook <> IntPtr.Zero then
            WinUserApi.UnhookWindowsHookEx(mouseHook) |> ignore
            mouseHook <- IntPtr.Zero
    let mouseProc = HOOKPROC(fun code wp lp ->
        try
            if code >= 0 && this.Visible && not closing then
                let msg = wp.ToInt32()
                if msg = 0x201 || msg = 0x204 || msg = 0x207 || msg = 0x20B then
                    let point = POINT(Marshal.ReadInt32(lp, 0), Marshal.ReadInt32(lp, 4))
                    let window = WinUserApi.WindowFromPoint(point)
                    let belongs = CloseTabsPanel.belongsToPanel WinUserApi.GetParent this.Handle window
                    let onButton = defaultArg onCloseAllButton (fun _ -> false) (Point(point.X, point.Y))
                    if CloseTabsPanel.outsidePress direction.DroppedDown belongs (msg = 0x201) onButton then
                        // Defer destruction until the hook has returned; do not consume the click.
                        closing <- true
                        this.BeginInvoke(Action(fun () ->
                            if not this.IsDisposed then this.CancelWithoutFocus())) |> ignore
        with _ -> ()
        WinUserApi.CallNextHookEx(IntPtr.Zero, code, wp, lp))
    let message = new Label(AutoSize = false)
    let panel = new Panel(AutoScroll = true, BorderStyle = BorderStyle.FixedSingle)
    let selectAll = new CheckBox(Text = text "SelectAll", Checked = true, AutoSize = false,
                                 UseMnemonic = false, AutoEllipsis = true, Padding = Padding(6, 0, 6, 0))
    let selectionButton = new Button(UseMnemonic = false, AutoEllipsis = true)
    let occupied = CloseTabsFilter.occupied edges
    let mutable filter = None
    let visibility() = CloseTabsFilter.visible filter edges
    let tooltip = ThemedTooltip.create (fun () -> TooltipColors.forTheme dark) (fun _ -> SettingsDpi.forControl this)
    let mutable updating = false
    let ok = new Button(Text = text "OK", DialogResult = DialogResult.OK)
    let cancel = new Button(Text = text "Cancel", DialogResult = DialogResult.Cancel)
    let checks = defaultArg initialChecks (names |> List.map (fun _ -> true))
    let rows = List.zip names checks |> List.map (fun (name, checkedItem) ->
        new CloseTabCheckBox(Text = name, Checked = checkedItem, AutoEllipsis = false, UseMnemonic = false,
                     AutoSize = false, Padding = Padding(6, 0, 6, 0))) |> List.toArray
    let update() =
        if not updating then
            updating <- true
            try
                let checkedItems = rows |> Array.map (fun row -> row.Checked) |> Array.toList
                let shown = visibility()
                let visibleChecks = List.zip shown checkedItems |> List.choose (fun (visible, value) -> if visible then Some value else None)
                let _, count, enabled = CloseTabsSelection.messageState visibleChecks
                let key = if count = names.Length then "CloseAllButtonQuestion" else "CloseSelectedButtonStatement"
                selectionButton.Text <- text (if CloseTabsFilter.selectedOnly shown selected checkedItems then "CloseUnselectedOnlyOn" else "CloseSelectedOnlyOn")
                message.Text <- String.Format(text key, count)
                ok.Enabled <- enabled
                selectAll.Checked <- CloseTabsSelection.allChecked visibleChecks
            finally
                updating <- false
    do
        escapeTimer.Tick.Add(fun _ ->
            if escapeHeld && not this.IsDisposed then
                // Consumed key-downs need not update GetAsyncKeyState; silence is only a fallback.
                if CloseTabsPanel.escapeFallbackDue escapeHeld SystemInformation.KeyboardDelay
                       lastEscapeDownMs escapeClock.ElapsedMilliseconds then
                    escapeHeld <- false
                    this.DialogResult <- DialogResult.Cancel
                    this.Close())
        this.FormClosing.Add(fun _ -> closing <- true; escapeTimer.Stop())
        this.FormClosed.Add(fun _ -> removeMouseHook(); removeKeyHook(); tooltip.Dispose())
        this.Shown.Add(fun _ ->
            if this.Visible && mouseHook = IntPtr.Zero then
                mouseHook <- WinUserApi.SetWindowsHookEx(WindowHookTypes.WH_MOUSE_LL, mouseProc, WinBaseApi.GetModuleHandle(IntPtr.Zero), 0)
                keyHook <- WinUserApi.SetWindowsHookEx(WindowHookTypes.WH_KEYBOARD_LL, keyProc, WinBaseApi.GetModuleHandle(IntPtr.Zero), 0)
                if mouseHook = IntPtr.Zero || keyHook = IntPtr.Zero then this.CancelWithoutFocus())
        this.Text <- "WindowTabs"
        this.FormBorderStyle <- FormBorderStyle.None
        this.Paint.Add(fun e ->
            use border = new Pen(if dark then DarkMode.darkBorder else SystemColors.ControlDark)
            e.Graphics.DrawRectangle(border, 0, 0, this.ClientSize.Width - 1, this.ClientSize.Height - 1))
        this.Deactivate.Add(fun _ ->
            if this.Visible && not closing && not closedByButton && not this.IsDisposed then
                this.CancelWithoutFocus())
        this.MaximizeBox <- false
        this.MinimizeBox <- false
        this.ShowInTaskbar <- false
        this.TopMost <- true
        this.StartPosition <- FormStartPosition.Manual
        this.Location <- bounds.Location
        this.Controls.AddRange [| message; selectAll; selectionButton; direction; panel; ok; cancel |]
        // Modeless forms do not close automatically when DialogResult changes.
        ok.Click.Add(fun _ -> if not closing then closedByButton <- true; this.Close())
        cancel.Click.Add(fun _ -> if not closing then closedByButton <- true; this.Close())
        this.AcceptButton <- cancel
        this.CancelButton <- cancel
        selectAll.TabIndex <- 0
        selectionButton.TabIndex <- 1
        direction.TabIndex <- 2
        panel.TabIndex <- 3
        ok.TabIndex <- 4
        cancel.TabIndex <- 5
        direction.Visible <- occupied.Length > 1
        direction.Items.Add(text "CloseAllDirections") |> ignore
        for edge in occupied do direction.Items.Add(text ("Close" + string edge + "Only")) |> ignore
        direction.SelectedIndex <- 0
        selectionButton.Click.Add(fun _ ->
            let checks = rows |> Array.map (fun row -> row.Checked) |> Array.toList
            let next = CloseTabsFilter.toggle (CloseTabsFilter.selectedOnly (visibility()) selected checks) selected
            updating <- true
            try List.iteri (fun i value -> rows.[i].Checked <- value) next
            finally updating <- false
            update())
        selectAll.CheckedChanged.Add(fun _ ->
            if not updating then
                updating <- true
                try
                    visibility() |> List.iteri (fun i shown -> if shown then rows.[i].Checked <- selectAll.Checked)
                finally
                    updating <- false
                update())
        rows |> Array.iteri (fun i row ->
            row.TabIndex <- i
            row.CheckedChanged.Add(fun _ -> update())
            row.KeyDown.Add(fun e ->
                let offset = if e.KeyCode = Keys.Up then -1 elif e.KeyCode = Keys.Down then 1 else 0
                if offset <> 0 then
                    let indices = visibility() |> List.mapi (fun index shown -> index, shown) |> List.choose (fun (index, shown) -> if shown then Some index else None) |> List.toArray
                    indices |> Array.tryFindIndex ((=) i) |> Option.iter (fun position ->
                        let next = indices.[max 0 (min (indices.Length - 1) (position + offset))]
                        rows.[next].Focus() |> ignore
                        panel.ScrollControlIntoView(rows.[next])
                        e.Handled <- true
                        e.SuppressKeyPress <- true))
            panel.Controls.Add(row)
            let refreshTooltip() = tooltip.SetToolTip(row, CloseTabsTooltip.textFor row)
            row.SizeChanged.Add(fun _ -> refreshTooltip())
            row.FontChanged.Add(fun _ -> refreshTooltip())
            row.TextChanged.Add(fun _ -> refreshTooltip())
            row.MouseEnter.Add(fun _ -> refreshTooltip()))
        this.InitializeDpi(scale)
        let px n = max 1 (int (Math.Round(float n * scale)))
        let margin = px 20
        let gap = px 10
        let frame = this.Size - this.ClientSize
        let measure value = TextRenderer.MeasureText(value, this.Font).Width
        let selectWidth = measure selectAll.Text + px 36
        let selectionWidth = max (measure (text "CloseSelectedOnlyOn")) (measure (text "CloseUnselectedOnlyOn")) + px 24
        let directionWidth = ["CloseAllDirections"; "CloseTopOnly"; "CloseLeftOnly"; "CloseRightOnly"; "CloseBottomOnly"] |> List.map (text >> measure) |> List.max |> fun width -> width + px 36
        let requiredWidth = 2 * margin + selectWidth + gap + selectionWidth + (if occupied.Length > 1 then gap + directionWidth else 0)
        let width = max 1 (min (max (px 480) requiredWidth) (workArea.Width - frame.Width))
        let margin = min margin (width / 10)
        let inner = max 1 (width - 2 * margin)
        let messageHeight = ["CloseAllButtonQuestion"; "CloseSelectedButtonStatement"]
                            |> List.map (fun key -> TextRenderer.MeasureText(String.Format(text key, names.Length), this.Font,
                                                       Size(inner, Int32.MaxValue), TextFormatFlags.WordBreak).Height)
                            |> List.max
        let rowHeight = max (px 28) (this.Font.Height + px 10)
        let buttonHeight = max (px 30) (this.Font.Height + px 12)
        let headerHeight = max rowHeight buttonHeight
        let clientHeight = max 1 (workArea.Height - frame.Height)
        let messageHeight = min messageHeight (max 0 (clientHeight - headerHeight - buttonHeight - 1))
        let spareHeight = max 0 (clientHeight - messageHeight - headerHeight - buttonHeight - 1)
        let verticalGap = min gap (spareHeight / 3)
        let verticalMargin = min margin ((spareHeight - 3 * verticalGap) / 2)
        message.SetBounds(margin, verticalMargin, inner, messageHeight)
        // Share the available width proportionally on narrow work areas.
        // The button/checkbox elide text; the combo clips its closed caption,
        // while the dropdown retains enough width for the complete choices.
        let headerGap = min gap (inner / 10)
        let hasDirection = occupied.Length > 1
        let availableHeader = max 1 (inner - 1 - headerGap * (if hasDirection then 2 else 1))
        let desiredHeader = selectWidth + selectionWidth + (if hasDirection then directionWidth else 0)
        let ratio = min 1.0 (float availableHeader / float desiredHeader)
        let fittedSelect = max 1 (int (float selectWidth * ratio))
        let fittedButton = max 1 (int (float selectionWidth * ratio))
        let fittedDirection = max 1 (min directionWidth (availableHeader - fittedSelect - fittedButton))
        selectAll.SetBounds(margin + 1, message.Bottom + verticalGap, fittedSelect, headerHeight)
        selectionButton.SetBounds(selectAll.Right + headerGap, selectAll.Top, fittedButton, headerHeight)
        direction.SetBounds(width - margin - fittedDirection, selectAll.Top + (headerHeight - direction.PreferredHeight) / 2, fittedDirection, direction.PreferredHeight)
        direction.DropDownWidth <- directionWidth
        let listTop = selectAll.Bottom + verticalGap
        let available = clientHeight - listTop - verticalGap - buttonHeight - verticalMargin
        let listHeight = max 1 (min (rowHeight * max 1 (min 8 rows.Length) + 2) available)
        panel.SetBounds(margin, listTop, inner, listHeight)
        let rowWidth = max 1 (panel.ClientSize.Width - (if rows.Length * rowHeight > panel.ClientSize.Height then SystemInformation.VerticalScrollBarWidth else 0))
        rows |> Array.iteri (fun i row -> row.SetBounds(0, i * rowHeight, rowWidth, rowHeight))
        let mutable layingOutRows = false
        let currentRowHeight() = rows |> Array.tryHead |> Option.map (fun row -> row.Height) |> Option.defaultValue rowHeight
        let mutable laidOutRowHeight = currentRowHeight()
        let fitRowWidths() =
            let fitted = max 1 panel.ClientSize.Width
            rows |> Array.iter (fun row -> if row.Width <> fitted then row.Width <- fitted)
        let layoutRows() =
            if not layingOutRows then
                layingOutRows <- true
                try
                    panel.SuspendLayout()
                    try
                        panel.AutoScrollPosition <- Point.Empty
                        let shown = visibility()
                        // ApplyDpi scales the controls before resuming the form layout.
                        let currentHeight = currentRowHeight()
                        laidOutRowHeight <- currentHeight
                        let mutable position = 0
                        shown |> List.iteri (fun i visible ->
                            rows.[i].Visible <- visible
                            // Clear stale horizontal extent before measuring the actual client.
                            rows.[i].Width <- 1
                            if visible then
                                rows.[i].SetBounds(0, position * currentHeight, 1, currentHeight)
                                position <- position + 1)
                        panel.AutoScrollMinSize <- Size(0, position * currentHeight)
                    finally panel.ResumeLayout(true)
                    fitRowWidths()
                finally layingOutRows <- false
        panel.ClientSizeChanged.Add(fun _ -> if not layingOutRows then fitRowWidths())
        direction.SelectedIndexChanged.Add(fun _ ->
            filter <- if direction.SelectedIndex <= 0 then None else Some occupied.[direction.SelectedIndex - 1]
            layoutRows()
            update())
        let buttonWidth = max (px 80) (max (TextRenderer.MeasureText(ok.Text, this.Font).Width) (TextRenderer.MeasureText(cancel.Text, this.Font).Width) + px 24)
        let left = width - margin - 2 * buttonWidth - gap
        ok.SetBounds(left, panel.Bottom + verticalGap, buttonWidth, buttonHeight)
        cancel.SetBounds(ok.Right + gap, ok.Top, buttonWidth, buttonHeight)
        this.ClientSize <- Size(width, min clientHeight (cancel.Bottom + verticalMargin))
        this.Location <- CloseTabsPanel.placement workArea this.Size bounds anchor anchorEdge
        update()
        this.Load.Add(fun _ -> cancel.Select())
        // The scroll bar width follows the monitor, so fit the rows to the real client width.
        this.Shown.Add(fun _ -> layoutRows())
        this.Layout.Add(fun _ ->
            if currentRowHeight() <> laidOutRowHeight then layoutRows())
        layoutRows()
        if dark then
            DarkMode.applyDarkColorsBeforeShow this
            let applyTheme() =
                try DarkMode.applyDarkThemeBranch15ToForm this true
                with _ -> ()
            this.HandleCreated.Add(fun _ -> applyTheme())
            // Layout/tooltip measurement may already have created the handle.
            if this.IsHandleCreated then applyTheme()
        rows |> Array.iter (fun row -> tooltip.SetToolTip(row, CloseTabsTooltip.textFor row))

    override this.Dispose(disposing) =
        if disposing then
            escapeTimer.Dispose()
            removeMouseHook()
            removeKeyHook()
            tooltip.Dispose()
            GC.KeepAlive(mouseProc)
            GC.KeepAlive(keyProc)
        base.Dispose(disposing)

    member this.CheckedItems = CloseTabsFilter.targets (visibility()) (rows |> Array.map (fun row -> row.Checked) |> Array.toList)

    member this.ClosedByButton = closedByButton

    member this.EscapeHiding = escapeHiding.Publish

    member this.CancelWithoutFocus() =
        closedByButton <- false
        if not escapeHeld then
            this.DialogResult <- DialogResult.Cancel
            this.Close()

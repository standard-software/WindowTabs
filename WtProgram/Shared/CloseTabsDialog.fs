namespace Bemo
open System
open System.Drawing
open System.Windows.Forms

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

    let padding scale = max 1 (int (Math.Round(8.0 * scale)))

    let measure (graphics: Graphics) (font: Font) (text: string) scale (area: Size) =
        let pad = padding scale
        let width = max 1 (min (int (Math.Round(500.0 * scale))) (area.Width - 2 * pad))
        use format = new StringFormat()
        let measured = graphics.MeasureString(text, font, width, format)
        Size(max 1 (min area.Width (int (Math.Ceiling(float measured.Width)) + 2 * pad)),
             max 1 (min area.Height (int (Math.Ceiling(float measured.Height)) + 2 * pad)))

    let draw (graphics: Graphics) (font: Font) text dark scale (bounds: Rectangle) =
        let background, foreground, border = TooltipColors.forTheme dark
        use fill = new SolidBrush(background)
        use ink = new SolidBrush(foreground)
        use pen = new Pen(border)
        graphics.FillRectangle(fill, bounds)
        graphics.DrawRectangle(pen, bounds.X, bounds.Y, max 0 (bounds.Width - 1), max 0 (bounds.Height - 1))
        let pad = padding scale
        let content = RectangleF(float32 (bounds.X + pad), float32 (bounds.Y + pad),
                                 float32 (max 1 (bounds.Width - 2 * pad)), float32 (max 1 (bounds.Height - 2 * pad)))
        use format = new StringFormat()
        graphics.DrawString(text, font, ink, content, format)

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
                     edges: TabEdges.Edge list, selected: bool list, ?initialChecks: bool list) as this =
    inherit DpiAwareDialog()
    let message = new Label(AutoSize = false)
    let panel = new Panel(AutoScroll = true, BorderStyle = BorderStyle.FixedSingle)
    let selectAll = new CheckBox(Text = text "SelectAll", Checked = true, AutoSize = false,
                                 UseMnemonic = false, AutoEllipsis = true, Padding = Padding(6, 0, 6, 0))
    let selectionButton = new Button(UseMnemonic = false, AutoEllipsis = true)
    let direction = new ComboBox(DropDownStyle = ComboBoxStyle.DropDownList)
    let occupied = CloseTabsFilter.occupied edges
    let mutable filter = None
    let visibility() = CloseTabsFilter.visible filter edges
    let tooltip = new ToolTip(OwnerDraw = true, UseAnimation = false, UseFading = false)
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
        this.FormClosed.Add(fun _ -> tooltip.Dispose())
        tooltip.Popup.Add(fun e ->
            let row = e.AssociatedControl :?> CheckBox
            use graphics = row.CreateGraphics()
            let area = Screen.FromControl(row).WorkingArea.Size
            e.ToolTipSize <- CloseTabsTooltip.measure graphics row.Font row.Text scale area)
        tooltip.Draw.Add(fun e ->
            CloseTabsTooltip.draw e.Graphics e.AssociatedControl.Font e.ToolTipText dark scale e.Bounds)
        this.Text <- "WindowTabs"
        this.FormBorderStyle <- FormBorderStyle.FixedDialog
        this.MaximizeBox <- false
        this.MinimizeBox <- false
        this.ShowInTaskbar <- false
        this.TopMost <- true
        this.StartPosition <- FormStartPosition.Manual
        this.Location <- bounds.Location
        this.Controls.AddRange [| message; selectAll; selectionButton; direction; panel; ok; cancel |]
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
        let left = (width - 2 * buttonWidth - gap) / 2
        ok.SetBounds(left, panel.Bottom + verticalGap, buttonWidth, buttonHeight)
        cancel.SetBounds(ok.Right + gap, ok.Top, buttonWidth, buttonHeight)
        this.ClientSize <- Size(width, min clientHeight (cancel.Bottom + verticalMargin))
        this.Location <- Point(max workArea.Left (min (bounds.Left + (bounds.Width - this.Width) / 2) (workArea.Right - this.Width)),
                               max workArea.Top (min (bounds.Top + (bounds.Height - this.Height) / 2) (workArea.Bottom - this.Height)))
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
        if disposing then tooltip.Dispose()
        base.Dispose(disposing)

    member this.CheckedItems = CloseTabsFilter.targets (visibility()) (rows |> Array.map (fun row -> row.Checked) |> Array.toList)

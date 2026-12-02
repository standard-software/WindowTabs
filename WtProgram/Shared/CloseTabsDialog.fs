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

type private CloseTabCheckBox() =
    inherit CheckBox()
    override this.IsInputKey(keyData: Keys) =
        match keyData &&& Keys.KeyCode with
        | Keys.Up | Keys.Down -> true
        | _ -> base.IsInputKey(keyData)

    override this.OnPaint(e: PaintEventArgs) =
        base.OnPaint(e)
        let caption =
            if this.FlatStyle = FlatStyle.Flat then SettingsCheckBoxLayout.darkCaptionArea this
            else
                let left = this.Padding.Left + int (Math.Round(17.0 * float e.Graphics.DpiX / 96.0))
                Rectangle(left, 0, max 1 (this.ClientSize.Width - left - this.Padding.Right), this.ClientSize.Height)
        use brush = new SolidBrush(this.BackColor)
        e.Graphics.FillRectangle(brush, caption)
        TextRenderer.DrawText(e.Graphics, this.Text, this.Font, caption, this.ForeColor,
            TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.SingleLine |||
            TextFormatFlags.EndEllipsis ||| TextFormatFlags.NoPrefix)
        if this.Focused && this.ShowFocusCues then
            ControlPaint.DrawFocusRectangle(e.Graphics, caption, this.ForeColor, this.BackColor)

// Construction and layout do not depend on settings or a live group.
type CloseTabsDialog(names: string list, bounds: Rectangle, workArea: Rectangle,
                     scale: float, dark: bool, text: string -> string) as this =
    inherit DpiAwareDialog()
    let message = new Label(AutoSize = false)
    let panel = new Panel(AutoScroll = true, BorderStyle = BorderStyle.FixedSingle)
    let selectAll = new CheckBox(Text = text "SelectAll", Checked = true, AutoSize = false,
                                 UseMnemonic = false, Padding = Padding(6, 0, 6, 0))
    let mutable updating = false
    let ok = new Button(Text = text "OK", DialogResult = DialogResult.OK)
    let cancel = new Button(Text = text "Cancel", DialogResult = DialogResult.Cancel)
    let rows = names |> List.map (fun name ->
        new CloseTabCheckBox(Text = name, Checked = true, AutoEllipsis = true, UseMnemonic = false,
                     AutoSize = false, Padding = Padding(6, 0, 6, 0))) |> List.toArray
    let update() =
        if not updating then
            updating <- true
            try
                let checkedItems = rows |> Array.map (fun row -> row.Checked) |> Array.toList
                let key, count, enabled = CloseTabsSelection.messageState checkedItems
                message.Text <- String.Format(text key, count)
                ok.Enabled <- enabled
                selectAll.Checked <- CloseTabsSelection.allChecked checkedItems
            finally
                updating <- false
    do
        this.Text <- "WindowTabs"
        this.FormBorderStyle <- FormBorderStyle.FixedDialog
        this.MaximizeBox <- false
        this.MinimizeBox <- false
        this.ShowInTaskbar <- false
        this.TopMost <- true
        this.StartPosition <- FormStartPosition.Manual
        this.Location <- bounds.Location
        this.Controls.AddRange [| message; selectAll; panel; ok; cancel |]
        this.AcceptButton <- cancel
        this.CancelButton <- cancel
        selectAll.TabIndex <- 0
        panel.TabIndex <- 1
        ok.TabIndex <- 2
        cancel.TabIndex <- 3
        selectAll.CheckedChanged.Add(fun _ ->
            if not updating then
                updating <- true
                try
                    rows |> Array.iter (fun row -> row.Checked <- selectAll.Checked)
                finally
                    updating <- false
                update())
        rows |> Array.iteri (fun i row ->
            row.TabIndex <- i
            row.CheckedChanged.Add(fun _ -> update())
            row.KeyDown.Add(fun e ->
                let offset = if e.KeyCode = Keys.Up then -1 elif e.KeyCode = Keys.Down then 1 else 0
                if offset <> 0 then
                    let next = max 0 (min (rows.Length - 1) (i + offset))
                    rows.[next].Focus() |> ignore
                    panel.ScrollControlIntoView(rows.[next])
                    e.Handled <- true
                    e.SuppressKeyPress <- true)
            panel.Controls.Add(row))
        this.InitializeDpi(scale)
        let px n = max 1 (int (Math.Round(float n * scale)))
        let margin = px 20
        let gap = px 10
        let frame = this.Size - this.ClientSize
        let width = max 1 (min (px 480) (workArea.Width - frame.Width))
        let inner = max 1 (width - 2 * margin)
        let messageHeight = ["CloseAllButtonQuestion"; "CloseSelectedButtonStatement"]
                            |> List.map (fun key -> TextRenderer.MeasureText(String.Format(text key, names.Length), this.Font,
                                                       Size(inner, Int32.MaxValue), TextFormatFlags.WordBreak).Height)
                            |> List.max
        let rowHeight = max (px 28) (this.Font.Height + px 10)
        let buttonHeight = max (px 30) (this.Font.Height + px 12)
        let verticalMargin = max 1 (min margin ((workArea.Height - frame.Height - messageHeight - rowHeight - 2 * gap - buttonHeight - 1) / 2))
        message.SetBounds(margin, verticalMargin, inner, messageHeight)
        selectAll.SetBounds(margin + 1, message.Bottom + gap, max 1 (inner - 2), rowHeight)
        let listTop = selectAll.Bottom
        let available = workArea.Height - frame.Height - listTop - gap - buttonHeight - verticalMargin
        let listHeight = max 1 (min (rowHeight * max 1 (min 8 rows.Length) + 2) available)
        panel.SetBounds(margin, listTop, inner, listHeight)
        let rowWidth = max 1 (panel.ClientSize.Width - (if rows.Length * rowHeight > panel.ClientSize.Height then SystemInformation.VerticalScrollBarWidth else 0))
        rows |> Array.iteri (fun i row -> row.SetBounds(0, i * rowHeight, rowWidth, rowHeight))
        let buttonWidth = max (px 80) (max (TextRenderer.MeasureText(ok.Text, this.Font).Width) (TextRenderer.MeasureText(cancel.Text, this.Font).Width) + px 24)
        let left = (width - 2 * buttonWidth - gap) / 2
        ok.SetBounds(left, panel.Bottom + gap, buttonWidth, buttonHeight)
        cancel.SetBounds(ok.Right + gap, ok.Top, buttonWidth, buttonHeight)
        this.ClientSize <- Size(width, cancel.Bottom + verticalMargin)
        this.Location <- Point(max workArea.Left (min (bounds.Left + (bounds.Width - this.Width) / 2) (workArea.Right - this.Width)),
                               max workArea.Top (min (bounds.Top + (bounds.Height - this.Height) / 2) (workArea.Bottom - this.Height)))
        update()
        this.Load.Add(fun _ -> cancel.Select())
        // The scroll bar width follows the monitor, so fit the rows to the real client width.
        this.Shown.Add(fun _ ->
            let fitted = max 1 panel.ClientSize.Width
            rows |> Array.iter (fun row -> if row.Width <> fitted then row.Width <- fitted))
        if dark then
            DarkMode.applyDarkColorsBeforeShow this
            this.HandleCreated.Add(fun _ ->
                try DarkMode.applyDarkThemeBranch15ToForm this true
                with _ -> ())

    member this.CheckedItems = rows |> Array.map (fun row -> row.Checked) |> Array.toList

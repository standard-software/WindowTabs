namespace Bemo
open System
open System.Drawing
open System.Windows.Forms
open Newtonsoft.Json.Linq

/// What the edge panels of the Appearance tab are built from. The top
/// edge's panel (AppearanceView) and the other edges' (EdgeSettingsPanel)
/// lay their rows out as the rest of the dialog does: a 250-px caption
/// column and the input, on the same row grid.
module EdgeRows =
    let marginPx = UIHelper.settingsRowMarginPx

    /// Reserve the closed field height even in rows without a drop-down.
    /// DPI scaling rounds this and the margins separately, as for the fields.
    let captionHeightPx = SettingsField.heightPx

    /// The unified "Dark Mode" toggle, which the owner-drawn drop-downs
    /// paint by.
    let isDarkModeEnabled () = DarkMode.darkModeEnabled

    let caption (text: string) =
        let label = Label()
        label.AutoSize <- true
        label.Text <- text
        label.TextAlign <- ContentAlignment.MiddleLeft
        label.Anchor <- AnchorStyles.Left
        label.Margin <- Padding(0, marginPx, 0, marginPx)
        label.MinimumSize <- Size(0, captionHeightPx)
        label

    /// Keep edge rows large enough for the closed drop-down, including at DPI
    /// rounding boundaries. Compound inputs already carry their own margins.
    let alignRowCaptions (table: TableLayoutPanel) =
        for control in table.Controls do
            match control with
            | :? Label as label ->
                label.MinimumSize <- Size(label.MinimumSize.Width, captionHeightPx)
                label.Anchor <- AnchorStyles.Left
            | _ when control.Dock = DockStyle.None ->
                control.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
            | _ -> ()

    /// Caption and input columns, one AutoSize row each: a caption
    /// that wraps makes its row taller instead of being cut off.
    let rowTable (rows: int) =
        let p = SettingsTableLayoutPanel()
        p.Dock <- DockStyle.Top
        p.AutoSize <- true
        p.Margin <- Padding(0)
        p.GrowStyle <- TableLayoutPanelGrowStyle.FixedSize
        p.RowCount <- rows
        p.ColumnCount <- 2
        for _ in 1 .. rows do p.RowStyles.Add(RowStyle(SizeType.AutoSize)) |> ignore
        p.ColumnStyles.Add(ColumnStyle(SizeType.Absolute, float32 UIHelper.settingsLabelWidthPx)) |> ignore  // Caption
        p.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 100.0f)) |> ignore   // Input
        p

    let place (table: TableLayoutPanel) (control: Control) (column: int) (row: int) =
        table.Controls.Add(control)
        table.SetRow(control, row)
        table.SetColumn(control, column)

    /// A content-sized action at the upper right of an edge page.
    let copyButton key onClick =
        let button = Button()
        button.Text <- Localization.getString key
        button.AutoSize <- true
        button.AutoSizeMode <- AutoSizeMode.GrowAndShrink
        button.MinimumSize <- Size(0, SettingsField.heightPx)
        button.Anchor <- AnchorStyles.Right
        button.Margin <- Padding(0, marginPx, 0, marginPx)
        button.Click.Add(fun _ -> onClick ())
        button

    let addTabButton edge write =
        // The same control as the other yes/no rows of the dialog (BoolEditor).
        let check = new SettingsCheckBox(Anchor = AnchorStyles.Left)
        check.MinimumSize <- check.Size
        check.Margin <- Padding(0, SettingsField.heightPx / 2, 0, marginPx)
        let refresh () =
            check.Checked <- TabEdgeSettings.addTabButton Services.settings.root edge
        refresh()
        check.CheckedChanged.Add(fun _ ->
            write (fun root -> TabEdgeSettings.writeBool root edge TabEdgeSettings.addTabButtonKey check.Checked))
        let row = rowTable 1
        let label = caption (Localization.getString "AddTabButton")
        label.Margin <- check.Margin
        place row label 0 0
        place row check 1 0
        check, refresh, row

    let pageHeader (check: CheckBox) key onClick =
        let header = rowTable 1
        header.ColumnCount <- 3
        header.ColumnStyles.Add(ColumnStyle(SizeType.AutoSize)) |> ignore
        let label = caption check.Text
        check.Text <- ""
        place header label 0 0
        place header check 1 0
        let copy = copyButton key onClick
        place header copy 2 0
        header, copy

    /// Two numeric fields on the same row grid.
    let pairTable () =
        let pair = new SettingsTableLayoutPanel(AutoSize = true, Dock = DockStyle.Fill,
                                       Margin = Padding(0), ColumnCount = 4, RowCount = 1)
        pair.GrowStyle <- TableLayoutPanelGrowStyle.FixedSize
        pair.RowStyles.Add(RowStyle(SizeType.AutoSize)) |> ignore
        for _ in 1..2 do
            pair.ColumnStyles.Add(ColumnStyle(SizeType.AutoSize)) |> ignore
            pair.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 50.0f)) |> ignore
        pair

    let preparePair (pair: TableLayoutPanel) =
        for column in [0; 2] do
            let label = pair.GetControlFromPosition(column, 0)
            label.Margin <- Padding((if column = 0 then 0 else 30), marginPx, 5, marginPx)
            pair.GetControlFromPosition(column + 1, 0).MinimumSize <- Size(50, SettingsField.heightPx)

    let alignPairs (pairs: seq<TableLayoutPanel>) =
        // Share caption widths across all paired rows, including after DPI changes.
        let mutable syncingCaptionWidths = false
        let syncCaptionWidths () =
            if not syncingCaptionWidths then
                syncingCaptionWidths <- true
                try
                    for column in [0; 2] do
                        let width =
                            pairs |> Seq.map (fun pair ->
                                let caption = pair.GetControlFromPosition(column, 0)
                                caption.GetPreferredSize(Size.Empty).Width + caption.Margin.Horizontal)
                            |> Seq.max |> float32
                        for pair in pairs do
                            let style = pair.ColumnStyles.[column]
                            style.SizeType <- SizeType.Absolute
                            if style.Width <> width then style.Width <- width
                finally
                    syncingCaptionWidths <- false
        for pair in pairs do pair.Layout.Add(fun _ -> syncCaptionWidths ())
        syncCaptionWidths ()

    // ComboBox ignores MinimumSize.Height, and its preferred size can lag
    // behind the native owner-drawn box after scaling. Report the closed
    // box's actual height so an AutoSize row centers it without overlap.
    type private ChoiceComboBox() =
        inherit ComboBox()
        override this.GetPreferredSize(proposedSize: Size) =
            let preferred = base.GetPreferredSize(proposedSize)
            Size(preferred.Width, max preferred.Height this.Height)

    /// Owner-drawn fields also need their native closed height for centering.
    type ShapeComboBox() as this =
        inherit DarkMode.PreviewComboBox()
        do this.AutoSize <- true
        override this.GetPreferredSize(proposedSize: Size) =
            let preferred = base.GetPreferredSize(proposedSize)
            Size(preferred.Width, max preferred.Height this.Height)

    /// A plain drop-down list, as the Behavior tab's.
    let choice (captions: string list) =
        let combo = new ChoiceComboBox() :> ComboBox
        combo.AutoSize <- true
        combo.DropDownStyle <- ComboBoxStyle.DropDownList
        SettingsField.apply combo
        for c in captions do combo.Items.Add(c) |> ignore
        combo.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        combo.Margin <- Padding(0, marginPx, 0, marginPx)
        combo

    /// Use the writing-mode row's text measurement and arrow allowance.
    let fitChoiceWidth (combo: ComboBox) =
        let textWidth = combo.Items |> Seq.cast<obj>
                        |> Seq.map (fun item -> TextRenderer.MeasureText(string item, combo.Font).Width)
                        |> Seq.fold max 0
        let width = textWidth + SettingsDpi.px 28
        combo.MinimumSize <- Size(width, 0)
        combo.DropDownWidth <- max combo.Width width

    /// The same choice and wait field on every edge page: 3/5 and 2/5.
    let hideTabsControls (read: unit -> string * int) (save: string -> int -> unit) =
        let modes = ["never", "HideTabsNever"; "down", "HideTabsWhenDown"; "doubleclick", "HideTabsOnClick"]
        let combo = choice (modes |> List.map (snd >> Localization.getString))
        fitChoiceWidth combo
        combo.DropDown.Add(fun _ -> fitChoiceWidth combo)
        let delay = SettingsNumericUpDown.Create()
        delay.Minimum <- 0m
        delay.Maximum <- 10000m
        delay.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        delay.Margin <- Padding(0, marginPx, 0, marginPx)
        let label = caption (Localization.getString "HideTabsDelayMilliseconds")
        label.Margin <- Padding(10, marginPx, 5, marginPx)
        let cell = new SettingsTableLayoutPanel(ColumnCount = 2, RowCount = 1, Dock = DockStyle.Fill, Margin = Padding(0),
                                        AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink)
        cell.ColumnStyles.Add(ColumnStyle(SizeType.AutoSize)) |> ignore
        cell.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 100.0f)) |> ignore
        cell.RowStyles.Add(RowStyle(SizeType.AutoSize)) |> ignore
        cell.Controls.Add(label, 0, 0)
        cell.Controls.Add(delay, 1, 0)
        let table = new SettingsTableLayoutPanel(ColumnCount = 2, RowCount = 1, Margin = Padding(0),
                                         AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink)
        table.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        table.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 60.0f)) |> ignore
        table.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 40.0f)) |> ignore
        table.RowStyles.Add(RowStyle(SizeType.AutoSize)) |> ignore
        table.Controls.Add(combo, 0, 0)
        table.Controls.Add(cell, 1, 0)
        let mutable refreshing = false
        let refresh () =
            refreshing <- true
            try
                let mode, milliseconds = read ()
                let mode = TabEdgeSettings.normalizeHideMode mode
                combo.SelectedIndex <- modes |> List.tryFindIndex (fun (value, _) -> value = mode) |> Option.defaultValue 0
                delay.Value <- decimal (max 0 (min 10000 milliseconds))
                // The wait is used only by "hide after the given time".
                cell.Enabled <- (mode = "down")
            finally refreshing <- false
        refresh ()
        combo.SelectedIndexChanged.Add(fun _ ->
            if not refreshing && combo.SelectedIndex >= 0 then
                let mode = fst modes.[combo.SelectedIndex]
                let current, milliseconds = read ()
                if mode <> current then save mode milliseconds
                cell.Enabled <- (mode = "down"))
        delay.ValueChanged.Add(fun _ ->
            if not refreshing then
                let mode, previous = read ()
                if int delay.Value <> previous then save mode (int delay.Value))
        let defaultDelay = snd (TabEdgeSettings.hideSettings (JObject()) TabEdges.Edge.Top)
        delay.SetNumericMenu(Some(string defaultDelay, fun () -> delay.Value <- decimal defaultDelay))
        table, refresh

    /// A number field with IntEditor's range.
    let number () =
        let n = SettingsNumericUpDown.Create()
        n.Minimum <- 1m
        n.Maximum <- 1000m
        n.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        n.Margin <- Padding(0, marginPx, 0, marginPx)
        n

    /// Show a value the field cannot hold as the nearest one it can.
    let setNumber (n: NumericUpDown) (value: int) =
        n.Value <- decimal (max (int n.Minimum) (min (int n.Maximum) value))

    /// Caption key of each tab shape, independent of text orientation.
    let shapeCaption (shape: string) =
        match TabShape.normalize shape with
        | TabShape.strong -> "TabShapeStrong"
        | TabShape.slant -> "TabShapeSlant"
        | TabShape.rounded -> "TabShapeRounded"
        | TabShape.angular -> "TabShapeAngular"
        | TabShape.cutLeft -> "TabShapeCutLeft"
        | TabShape.cutRight -> "TabShapeCutRight"
        | TabShape.rectangle -> "TabShapeRectangle"
        | TabShape.roundedRectangle -> "TabShapeRoundedRectangle"
        | TabShape.strongRoundedRectangle -> "TabShapeStrongRoundedRectangle"
        | TabShape.angularRectangle -> "TabShapeAngularRectangle"
        | _ -> "TabShapeSCurve"

    /// The production outline in physical edge coordinates. Auto placement is
    /// represented outside; this settings page has no target window or monitor.
    let previewOutline edge orientation inside shape width height band =
        let sideways = not (TabEdges.runsHorizontally edge)
        if sideways && orientation = Some TabEdges.SideText.Horizontal then
            TabShape.sideOutline shape width height ((edge = TabEdges.Edge.Left) <> inside) band
        else
            let pointsDown = if edge = TabEdges.Edge.Top then inside else not inside
            let inset = if TabShape.isRectangle shape then 1.0f else 0.0f
            let bottom, top = if pointsDown then -1.0f + inset, height - 1.0f else height - inset, 0.0f
            TabShape.outline shape width bottom top band

    let private previewGeometry edge orientation height count overlap =
        let unit = float32 height / 24.0f
        let band = float32 TabShape.edgeBand * unit
        let h = float32 height
        let w = h * 2.5f
        let sideways = not (TabEdges.runsHorizontally edge)
        let across = sideways && orientation = Some TabEdges.SideText.Horizontal
        let before, after = TabShape.sideMargins (int w) (int band)
        let rowLength = h + float32 (before + after)
        let physicalWidth, physicalHeight =
            if across then w, rowLength
            else w,h
        let along = if sideways then physicalHeight else physicalWidth
        let effectiveOverlap =
            if across then min (rowLength - unit) (float32 overlap * unit)
            else max (-along / 2.0f) (min (along / 2.0f) (float32 overlap * unit))
        let step = along - effectiveOverlap
        let total = float32 (count - 1) * step + along
        let fit = if sideways then h / total else 1.0f
        w, h, band, sideways, across, physicalWidth, total, fit, step

    let tabShapePreviewWidth edge orientation height count overlap =
        let _, _, _, sideways, _, physicalWidth, total, fit, _ = previewGeometry edge orientation height count overlap
        int (ceil ((if sideways then physicalWidth else total) * fit)) + 2

    /// Uniformly fit the physical strip into the item height. Do not stretch
    /// its corners or reuse a rotated top outline for horizontal side tabs.
    let drawTabShapePreview edge orientation inside (g: Graphics) (shape: string) (x: int) (y: int) (height: int) (count: int) (overlap: int) (color: Color) (background: Color) =
        let w, h, band, sideways, across, physicalWidth, total, fit, step = previewGeometry edge orientation height count overlap
        let before, after = TabShape.sideMargins (int w) (int band)
        let rowLength = h + float32 (before + after)
        let state = g.Save()
        g.SmoothingMode <- Drawing2D.SmoothingMode.AntiAlias
        g.TranslateTransform(float32 x, float32 y)
        g.ScaleTransform(fit, fit)
        use pen = new Pen(color, 1.0f / fit)
        // A row written across reaches two screen pixels past each end of the
        // baseline's row, so its body is not drawn smaller than it reads, and
        // one more past the lower end, so it does not look raised.
        let reach = if across then 2.0f / fit else 0.0f
        let lowerReach = if across then 3.0f / fit else 0.0f
        for i in 0 .. count - 1 do
            use path = new Drawing2D.GraphicsPath()
            previewOutline edge orientation inside shape w (if across then rowLength + reach + lowerReach else h) band |> TabShape.addToPath path
            if TabShape.isRectangle shape then path.CloseFigure()
            use m = new Drawing2D.Matrix()
            m.Translate((if sideways then 0.0f else float32 i * step), (if sideways then float32 i * step - reach else 0.0f))
            path.Transform(m)
            use cover = new SolidBrush(Color.FromArgb(255, background))
            use tint = new SolidBrush(Color.FromArgb((if i = count - 1 then 90 else 40), color))
            g.FillPath(cover, path)
            g.FillPath(tint, path)
            g.DrawPath(pen, path)
        if sideways then
            let baseline = if (edge = TabEdges.Edge.Left) <> inside then physicalWidth else -1.0f
            g.DrawLine(pen, baseline, -2.0f, baseline, total + 2.0f)
        else
            let pointsDown = if edge = TabEdges.Edge.Top then inside else not inside
            let baseline = if pointsDown then -1.0f else h
            g.DrawLine(pen, -2.0f, baseline, total + 2.0f, baseline)
        g.Restore(state)
        int (ceil ((if sideways then physicalWidth else total) * fit)) + 2

    /// Side pages written across show one tab in both the closed field and
    /// the open list. Vertical side tabs are previewed as top tabs, and every
    /// other list retains two neighbours to illustrate overlap.
    /// Every preview uses the production outline and current editor values.
    let shapeCombo edge (shapes: unit -> (TabEdges.SideText option * string) list) (overlap: unit -> int) =
        let combo = new ShapeComboBox()
        let sideways = not (TabEdges.runsHorizontally edge)
        combo.DropDownStyle <- ComboBoxStyle.DropDownList
        // Variable owner-draw, as the color theme combo: the closed box keeps
        // the height of a plain drop-down, the open list gets items tall
        // enough for a picture that tells the shapes apart at 100%.
        // ItemHeight (the closed box) is a 96-dpi design number, so
        // SettingsDpi scales it from that; left to the font it is re-derived
        // from the already scaled font and then scaled again. 14 is a plain
        // drop-down list's own item height at the dialog font, so the box is
        // as tall as the Behavior tab's.
        combo.DrawMode <- DrawMode.OwnerDrawVariable
        combo.ItemHeight <- SettingsField.comboItemHeightPx
        // Outside Bounds, so Control.Scale never sees it (see the color
        // theme combo's MeasureItem).
        let listItemHeight () = SettingsDpi.px 30
        combo.MeasureItem.Add <| fun e -> e.ItemHeight <- listItemHeight ()
        combo.IntegralHeight <- false
        let mutable nameColumnWidth = 0
        let previewLayout orientation height isEdit =
            let pad = max 2 (height / 6)
            let across = sideways && orientation = Some TabEdges.SideText.Horizontal
            let previewEdge = if sideways && not across then TabEdges.Edge.Top else edge
            let grow = if across then 1 else 0
            previewEdge, pad, grow, max 4 (height - 2 * pad - 1) + 2 * grow, (if isEdit || across then 1 else 2)
        let fitDropDown() =
            // Recalculate on every opening, including after a monitor DPI change.
            combo.MaxDropDownItems <- max 1 combo.Items.Count
            let rowsHeight =
                [0 .. combo.Items.Count - 1]
                |> List.sumBy (fun index -> max (listItemHeight ()) (combo.GetItemHeight(index)))
            combo.DropDownHeight <- rowsHeight + SettingsDpi.px 4
            use graphics = combo.CreateGraphics()
            nameColumnWidth <-
                combo.Items |> Seq.cast<obj>
                |> Seq.map (fun item -> SettingsField.measurePreviewName graphics combo.Font (string item))
                |> Seq.fold max 0
            let previewWidth =
                shapes () |> List.map (fun (orientation, _) ->
                    let previewEdge, _, _, height, count = previewLayout orientation (listItemHeight ()) false
                    tabShapePreviewWidth previewEdge orientation height count (overlap ()))
                |> List.fold max 0
            combo.DropDownWidth <- max combo.Width (nameColumnWidth + previewWidth + SettingsDpi.px 16 + SystemInformation.VerticalScrollBarWidth)
        combo.DropDown.Add(fun _ -> fitDropDown())
        combo.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        combo.Margin <- Padding(0, marginPx, 0, marginPx)
        // Colors as in the color theme combo's DrawItem: DarkMode leaves the
        // drawing of an owner-drawn combo to its owner.
        combo.DrawItem.Add <| fun e ->
            let darkOn = isDarkModeEnabled()
            let isSelected = (e.State &&& DrawItemState.Selected) <> DrawItemState.None
            let background =
                if darkOn then (if isSelected then DarkMode.darkAccent else DarkMode.darkPanel)
                else e.BackColor
            if darkOn then
                use bg = new SolidBrush(background)
                e.Graphics.FillRectangle(bg, e.Bounds)
            else
                e.DrawBackground()
            let listed = shapes ()
            if e.Index >= 0 && e.Index < listed.Length && e.Index < combo.Items.Count then
                let textColor = if darkOn then DarkMode.comboBoxTextColor combo else e.ForeColor
                let isEdit = (e.State &&& DrawItemState.ComboBoxEdit) <> DrawItemState.None
                let orientation, shape = listed.[e.Index]
                let previewEdge, pad, grow, height, count = previewLayout orientation e.Bounds.Height isEdit
                let previewWidth = tabShapePreviewWidth previewEdge orientation height count (overlap ())
                let padding = SettingsDpi.px 4
                let gap = SettingsField.previewNameGap ()
                let text = combo.Items.[e.Index].ToString()
                let measuredWidth = SettingsField.measurePreviewName e.Graphics e.Font text
                let nameWidth =
                    if isEdit then min measuredWidth (max 0 (e.Bounds.Width - previewWidth - gap - 2 * padding))
                    else nameColumnWidth
                drawTabShapePreview previewEdge orientation false e.Graphics shape
                    (e.Bounds.Left + padding + nameWidth + gap) (e.Bounds.Top + pad - grow) height
                    count (overlap ()) textColor background |> ignore
                let textBounds = Rectangle(e.Bounds.Left + padding, e.Bounds.Top, min nameWidth measuredWidth, e.Bounds.Height)
                TextRenderer.DrawText(
                    e.Graphics, text, e.Font, textBounds, textColor,
                    SettingsField.previewNameFlags ||| TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.EndEllipsis)
            e.DrawFocusRectangle()
        combo, fitDropDown

    /// "Icon only" / "Specify width" and the width, in one cell.
    type PinnedWidth = {
        panel: TableLayoutPanel
        iconOnly: RadioButton
        specify: RadioButton
        width: SettingsNumericUpDown
    }

    let pinnedWidth () =
        let iconOnly = RadioButton()
        let specify = RadioButton()
        let width = SettingsNumericUpDown.Create()
        let tbl = SettingsTableLayoutPanel()
        tbl.ColumnCount <- 3
        tbl.RowCount <- 1
        tbl.Dock <- DockStyle.Fill
        tbl.Margin <- Padding(0, marginPx, 0, marginPx)
        // A nested container in an AutoSize row must be AutoSize itself, or
        // the row takes its 200 x 100 default (see AppearanceView).
        tbl.AutoSize <- true
        tbl.AutoSizeMode <- AutoSizeMode.GrowAndShrink
        tbl.ColumnStyles.Add(ColumnStyle(SizeType.AutoSize)) |> ignore   // Icon-only radio
        tbl.ColumnStyles.Add(ColumnStyle(SizeType.AutoSize)) |> ignore   // Specify radio
        tbl.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 100.0f)) |> ignore  // NumericUpDown (fill)
        tbl.RowStyles.Add(RowStyle(SizeType.AutoSize)) |> ignore
        iconOnly.Text <- Localization.getString("PinnedWidthIconOnly")
        iconOnly.AutoSize <- true
        iconOnly.Margin <- Padding(0, 0, 10, 3)
        iconOnly.Anchor <- AnchorStyles.Left
        specify.Text <- Localization.getString("PinnedWidthSpecify")
        specify.AutoSize <- true
        specify.Margin <- Padding(0, 0, 5, 3)
        specify.Anchor <- AnchorStyles.Left
        width.Minimum <- 50m
        width.Maximum <- 500m
        width.Value <- 90m
        width.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        width.Margin <- Padding(0)
        tbl.Controls.Add(iconOnly, 0, 0)
        tbl.Controls.Add(specify, 1, 0)
        tbl.Controls.Add(width, 2, 0)
        ({ panel = tbl; iconOnly = iconOnly; specify = specify; width = width } : PinnedWidth)

    /// Two distance fields with independent reset actions.
    type DistancePair = {
        panel: TableLayoutPanel
        first: SettingsNumericUpDown
        second: SettingsNumericUpDown
    }

    let distancePair (firstCaption: string) (secondCaption: string) (resetValue: int) =
        let tbl = pairTable ()
        let side text column =
            let n = number ()
            n.Minimum <- 0m
            n.SetNumericMenu(Some(string resetValue, fun () -> n.Value <- decimal resetValue))
            tbl.Controls.Add(caption text, column, 0)
            tbl.Controls.Add(n, column + 1, 0)
            n
        let first = side firstCaption 0
        let second = side secondCaption 2
        { panel = tbl; first = first; second = second }

/// The panel of an edge other than the top on the Appearance tab (8): its
/// own tab appearance and layout, kept under "TabEdge<name>" of the
/// settings file (TabEdgeSettings). Where the file has no value the panel
/// shows the edge's default appearance and offered text orientation,
/// and writes nothing until
/// the person changes it. The top edge's panel is AppearanceView's own.
type EdgeSettingsPanel(edge: TabEdges.Edge, check: CheckBox, copied: unit -> unit) as this =
    // Left and right edges have a separate writing-mode picker.
    let sideways = not (TabEdges.runsHorizontally edge)
    let mutable refreshing = false
    let defaults () = Services.program.defaultTabAppearanceInfo
    let values () =
        try TabEdgeSettings.valuesOf Services.settings.root edge
        with _ -> TabEdgeSettings.noValues
    let write (f: JObject -> unit) =
        if not refreshing then
            let root = Services.settings.root
            f root
            Services.settings.root <- root
            TabEdgeSettings.changed.Trigger(Services.settings.root)
    let text key = Localization.getString key

    let rowCount = if sideways then 7 else 6
    let table = EdgeRows.rowTable rowCount
    let header, copyButton =
        let key =
            match edge with
            | TabEdges.Edge.Left -> "ApplySameSettingsToRightEdge"
            | TabEdges.Edge.Right -> "ApplySameSettingsToLeftEdge"
            | _ -> "ApplySameSettingsToTopEdge"
        EdgeRows.pageHeader check key (fun () -> this.copyToOpposite())
    let panel = new SettingsTableLayoutPanel(AutoSize = true, Dock = DockStyle.Top,
                                    Margin = Padding(0), ColumnCount = 1, RowCount = 4)
    do
        panel.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 100.0f)) |> ignore
        for _ in 1..4 do panel.RowStyles.Add(RowStyle(SizeType.AutoSize)) |> ignore
        panel.Controls.Add(header, 0, 0)
        panel.Controls.Add(table, 0, 1)
    let mutable nextRow = 0
    let row (captionKey: string) (input: Control) =
        let r = nextRow
        nextRow <- nextRow + 1
        EdgeRows.place table (EdgeRows.caption (text captionKey)) 0 r
        EdgeRows.place table input 1 r
        r

    let mutable listedShapes = []
    let mutable pinnedRow = -1

    let heightInput = EdgeRows.number ()
    let widthInput = EdgeRows.number ()
    let overlapInput = EdgeRows.number ()
    let pinned = EdgeRows.pinnedWidth ()
    let textBottomCombo = EdgeRows.choice [ text "SideTextBottomInside"; text "SideTextBottomOutside" ]
    let textCombo = EdgeRows.choice [ text "SideTextVertical"; text "SideTextHorizontal" ]
    // Keep the writing mode and baseline direction on the same row.
    let textOptions = new SettingsTableLayoutPanel(AutoSize = true, Dock = DockStyle.Fill,
                                           Margin = Padding(0), ColumnCount = 2, RowCount = 1)
    do
        let textWidth =
            [textCombo; textBottomCombo]
            |> Seq.collect (fun combo ->
                combo.Items |> Seq.cast<obj>
                |> Seq.map (fun item -> TextRenderer.MeasureText(string item, combo.Font).Width))
            |> Seq.max
        let width = textWidth + SettingsDpi.px 28
        let gap = SettingsDpi.px 8
        for combo in [textCombo; textBottomCombo] do
            combo.MinimumSize <- Size(width, 0)
            combo.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        textOptions.ColumnStyles.Add(ColumnStyle(SizeType.Absolute, float32(width + gap))) |> ignore
        textOptions.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 100.0f)) |> ignore
        textCombo.Margin <- Padding(0, EdgeRows.marginPx, gap, EdgeRows.marginPx)
        textOptions.RowStyles.Add(RowStyle(SizeType.AutoSize)) |> ignore
        textOptions.Controls.Add(textCombo, 0, 0)
        textOptions.Controls.Add(textBottomCombo, 1, 0)
    let alignCombo =
        EdgeRows.choice (if sideways then [ text "AlignTop"; text "AlignMiddle"; text "AlignBottom" ] else [ text "AlignTopLeft"; text "AlignCenter"; text "AlignTopRight" ])
    let directionCombo = EdgeRows.choice [ text "TabVerticalAuto"; text "TabVerticalAlwaysDown" ]
    let shapeCombo, fitShapes =
        EdgeRows.shapeCombo edge
            (fun () -> listedShapes) (fun () -> int overlapInput.Value)
    let hideTabsRadio, refreshHideTabs =
        EdgeRows.hideTabsControls
            (fun () -> TabEdgeSettings.hideSettings Services.settings.root edge)
            (fun mode delay -> write (fun root ->
                let currentMode, currentDelay = TabEdgeSettings.hideSettings root edge
                // Preserve inheritance for the field the user did not change.
                if mode <> currentMode then
                    TabEdgeSettings.writeString root edge "hideTabsWhenDownByDefault" mode
                if delay <> currentDelay then
                    TabEdgeSettings.writeInt root edge "hideTabsDelayMilliseconds" delay))
    let placementPanel =
        let grid = UIHelper.form (List2([
            "TabPositionByDefault", alignCombo :> Control
            "TabVerticalDirection", directionCombo :> Control
            "HideTabsWhenDownByDefault", hideTabsRadio :> Control ]))
        grid.Dock <- DockStyle.Top
        grid.Margin <- Padding(0, UIHelper.settingsRowHeightPx / 2, 0, 0)
        grid.AutoScroll <- false
        hideTabsRadio.Margin <- Padding(0)
        EdgeRows.alignRowCaptions grid
        for combo in [alignCombo; directionCombo] do
            combo.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        grid
    let addButton, refreshAddButton, addButtonRow = EdgeRows.addTabButton edge write
    do
        panel.Controls.Add(placementPanel, 0, 2)
        panel.Controls.Add(addButtonRow, 0, 3)
    let firstEnd, secondEnd = if sideways then "EdgeTop", "EdgeBottom" else "EdgeLeft", "EdgeRight"
    let outside = EdgeRows.distancePair (text firstEnd) (text secondEnd) TabEdges.defaultOutsideDistance
    let inside = EdgeRows.distancePair (text firstEnd) (text secondEnd) TabEdges.defaultInsideDistance

    let defaultText = (TabEdges.newEdgeLayout edge).text
    let defaultShape () = TabEdgeSettings.edgeShape edge TabEdgeSettings.noValues (defaults ()).tabShape
    let selectedStyle () =
        let i = shapeCombo.SelectedIndex
        if i >= 0 && i < listedShapes.Length then listedShapes.[i]
        else defaultText, defaultShape ()
    let sideText () = fst (selectedStyle ())
    let shownShape () = snd (selectedStyle ())
    let saveShape () =
        write (fun root ->
            sideText () |> Option.iter (fun t -> TabEdgeSettings.writeString root edge "tabText" (TabEdgeSettings.textName t))
            TabEdgeSettings.writeString root edge "tabShape" (shownShape ()))

    let showShapes orientation (shape: string) =
        let previous = refreshing
        refreshing <- true
        try
            if sideways then textCombo.SelectedIndex <- if orientation = Some TabEdges.SideText.Horizontal then 1 else 0
            listedShapes <- TabEdgeSettings.shapesFor orientation |> List.map (fun s -> orientation, s)
            shapeCombo.Items.Clear()
            for _, s in listedShapes do
                shapeCombo.Items.Add(text (EdgeRows.shapeCaption s)) |> ignore
            let horizontal = sideways && orientation = Some TabEdges.SideText.Horizontal
            textBottomCombo.Visible <- not horizontal
            if pinnedRow >= 0 then
                table.SuspendLayout()
                for column in 0 .. 1 do
                    table.GetControlFromPosition(column, pinnedRow).Visible <- not horizontal
                table.RowStyles.[pinnedRow].SizeType <- if horizontal then SizeType.Absolute else SizeType.AutoSize
                table.RowStyles.[pinnedRow].Height <- 0.0f
                table.ResumeLayout(true)
            let shown = orientation, TabEdgeSettings.shapeFor orientation shape
            shapeCombo.SelectedIndex <- List.findIndex ((=) shown) listedShapes
            fitShapes ()
        finally refreshing <- previous

    do
        let d = defaults ()
        if sideways then
            row "Tab Shape" textOptions |> ignore

            EdgeRows.place table (EdgeRows.caption "") 0 nextRow
            EdgeRows.place table shapeCombo 1 nextRow
            nextRow <- nextRow + 1
        else
            row "Tab Shape" shapeCombo |> ignore

        let numberRow captionKey (input: SettingsNumericUpDown) (defaultValue: int) =
            input.SetNumericMenu(Some(string defaultValue, fun () -> input.Value <- decimal defaultValue))
            row captionKey input |> ignore
        let sizePair = EdgeRows.pairTable ()
        for column, caption, input, value in
            [0, "Height", heightInput, d.tabHeight; 2, "Width (max)", widthInput, d.tabMaxWidth] do
            input.SetNumericMenu(Some(string value, fun () -> input.Value <- decimal value))
            EdgeRows.place sizePair (EdgeRows.caption (text caption)) column 0
            EdgeRows.place sizePair input (column + 1) 0
        EdgeRows.preparePair sizePair
        row "Tab size" sizePair |> ignore

        pinned.width.SetNumericMenu(Some(string d.tabPinnedTabWidth, fun () ->
            pinned.width.Value <- decimal d.tabPinnedTabWidth))
        pinnedRow <- row "Pinned Tab Width" pinned.panel
        numberRow "Tab Overlap" overlapInput d.tabOverlap
        // Distance rows share the input column.
        row "Indent Normal" outside.panel |> ignore
        row "Indent Flipped" inside.panel |> ignore
        EdgeRows.preparePair outside.panel
        EdgeRows.preparePair inside.panel
        EdgeRows.alignPairs [sizePair; outside.panel; inside.panel]
        if sideways then
            // Split the pickers where the distance rows split: the writing mode
            // ends with the first field, the text side starts at the second end.
            outside.panel.Layout.Add(fun _ ->
                let secondCaption = outside.panel.GetControlFromPosition(2, 0)
                let gap = secondCaption.Margin.Left
                if textCombo.Margin.Right <> gap then
                    textCombo.Margin <- Padding(0, EdgeRows.marginPx, gap, EdgeRows.marginPx)
                let x = max (textCombo.MinimumSize.Width + gap) secondCaption.Left
                if int textOptions.ColumnStyles.[0].Width <> x then
                    textOptions.ColumnStyles.[0].Width <- float32 x)

        // Every change is written at once, as the rest of the dialog does.
        shapeCombo.SelectedIndexChanged.Add(fun _ -> saveShape ())
        textCombo.SelectedIndexChanged.Add(fun _ ->
            if not refreshing then
                let orientation = Some(if textCombo.SelectedIndex = 1 then TabEdges.SideText.Horizontal else TabEdges.SideText.Vertical)
                showShapes orientation (shownShape ())
                saveShape ())
        textBottomCombo.SelectedIndexChanged.Add(fun _ ->
            write (fun root -> TabEdgeSettings.writeBool root edge "tabTextBottomInside" (textBottomCombo.SelectedIndex <> 1)))
        let numberKey (input: NumericUpDown) (key: string) =
            input.ValueChanged.Add(fun _ -> write (fun root -> TabEdgeSettings.writeInt root edge key (int input.Value)))
        numberKey heightInput "tabHeight"
        numberKey widthInput "tabMaxWidth"
        numberKey overlapInput "tabOverlap"
        numberKey pinned.width "tabPinnedTabWidth"
        numberKey outside.first "tabOutsideDistanceStart"
        numberKey outside.second "tabOutsideDistanceEnd"
        numberKey inside.first "tabInsideDistanceStart"
        numberKey inside.second "tabInsideDistanceEnd"
        // The pictures in the shape list follow the overlap.
        overlapInput.ValueChanged.Add(fun _ -> shapeCombo.Invalidate())
        pinned.iconOnly.CheckedChanged.Add(fun _ ->
            pinned.width.Enabled <- pinned.specify.Checked
            write (fun root -> TabEdgeSettings.writeBool root edge "tabPinnedTabWidthIcon" pinned.iconOnly.Checked))
        alignCombo.SelectedIndexChanged.Add(fun _ ->
            if not refreshing && alignCombo.SelectedIndex >= 0 then
                Services.settings.root <- TabEdgeSettings.withPlacement Services.settings.root edge TabEdgeSettings.placementChoices.[alignCombo.SelectedIndex]
                TabEdgeSettings.changed.Trigger(Services.settings.root))
        directionCombo.SelectedIndexChanged.Add(fun _ ->
            let direction = if directionCombo.SelectedIndex = 1 then TabEdges.Direction.AlwaysInside else TabEdges.Direction.Outside
            write (fun root -> TabEdgeSettings.writeString root edge "tabDirection" (TabEdgeSettings.directionName direction)))

    member this.edge = edge
    member this.control = panel :> Control

    member this.setEnabled(enabled) =
        addButtonRow.Enabled <- enabled
        table.Enabled <- enabled
        placementPanel.Enabled <- enabled
        copyButton.Enabled <- enabled

    member private this.copyToOpposite() =
        let source = { TabEdgeSettings.noValues with
                          addTabButton = Some addButton.Checked
                          hideMode = Some(fst (TabEdgeSettings.hideSettings Services.settings.root edge))
                          hideDelay = Some(snd (TabEdgeSettings.hideSettings Services.settings.root edge))
                          tabHeight = Some(int heightInput.Value)
                          tabMaxWidth = Some(int widthInput.Value)
                          tabPinnedTabWidth = Some(int pinned.width.Value)
                          tabPinnedTabWidthIcon = Some pinned.iconOnly.Checked
                          tabOverlap = Some(int overlapInput.Value)
                          tabShape = Some(shownShape ())
                          text = sideText ()
                          textBottomInside = if sideways then Some(textBottomCombo.SelectedIndex <> 1) else None
                          align = Some((TabEdgeSettings.edgeLayout Services.settings.root edge).defaultAlign)
                          direction = Some(if directionCombo.SelectedIndex = 1 then TabEdges.Direction.AlwaysInside else TabEdges.Direction.Outside)
                          outsideStart = Some(int outside.first.Value)
                          outsideEnd = Some(int outside.second.Value)
                          insideStart = Some(int inside.first.Value)
                          insideEnd = Some(int inside.second.Value) }
        if not refreshing then
            let previousTopValues =
                if edge = TabEdges.Edge.Bottom then
                    ["tabAppearance"; "tabVerticalDirection"; "hideTabsWhenDownByDefault"; "hideTabsDelayMilliseconds"]
                    |> List.map (fun key -> key, Services.settings.getValue(key))
                else []
            let root = Services.settings.root
            let result = TabEdgeSettings.copyOppositeValues root edge source
            let changed = not (JToken.DeepEquals(root, result))
            if changed then Services.settings.root <- result
            // Unchanged alignment must preserve each group's own alignment.
            for key, previous in previousTopValues do
                let current = Services.settings.getValue(key)
                if current <> previous then Services.settings.setValue(key, current)
            if changed then TabEdgeSettings.changed.Trigger(Services.settings.root)
            copied()

    /// Show the settings file's values; writes nothing.
    member this.refresh() =
        let previous = refreshing
        refreshing <- true
        try
            refreshAddButton ()
            refreshHideTabs ()
            let v = values ()
            textBottomCombo.SelectedIndex <- if defaultArg v.textBottomInside true then 0 else 1
            let d = defaults ()
            let layout = TabEdgeSettings.layoutOf v (TabEdges.newEdgeLayout edge)
            showShapes layout.text (TabEdgeSettings.edgeShape edge v d.tabShape)
            EdgeRows.setNumber heightInput (defaultArg v.tabHeight d.tabHeight)
            EdgeRows.setNumber widthInput (defaultArg v.tabMaxWidth d.tabMaxWidth)
            EdgeRows.setNumber overlapInput (defaultArg v.tabOverlap d.tabOverlap)
            let iconOnly = defaultArg v.tabPinnedTabWidthIcon d.tabPinnedTabWidthIcon
            pinned.iconOnly.Checked <- iconOnly
            pinned.specify.Checked <- not iconOnly
            pinned.width.Enabled <- not iconOnly
            EdgeRows.setNumber pinned.width (defaultArg v.tabPinnedTabWidth d.tabPinnedTabWidth)
            alignCombo.SelectedIndex <- TabEdgeSettings.placementChoices |> List.findIndex ((=) (TabEdgeSettings.placementOf Services.settings.root edge))
            directionCombo.SelectedIndex <- if layout.direction = TabEdges.Direction.AlwaysInside then 1 else 0
            EdgeRows.setNumber outside.first (fst layout.outsideDistance)
            EdgeRows.setNumber outside.second (snd layout.outsideDistance)
            EdgeRows.setNumber inside.first (fst layout.insideDistance)
            EdgeRows.setNumber inside.second (snd layout.insideDistance)
        finally refreshing <- previous

/// A selectable tool button with its caption and checked state.
type ToolButtonListRow =
    | ToolButtonChoice of AddTabButton.Slot * string * SettingsCheckBox

/// Fixed choices, with native list navigation and the settings preview artwork.
type ToolButtonCheckList(rows: ToolButtonListRow list) as this =
    inherit ListBox()
    let items = rows |> List.map (fun (ToolButtonChoice(slot, key, check)) -> slot, key, check) |> List.toArray
    let mutable keyboardSelection = false
    let mutable mouseEntering = false
    let tips = ThemedTooltip.createForTabs ()
    let rowHeight () = max (SettingsDpi.px 28) (this.Font.Height + SettingsDpi.px 8)
    let visibleHeight () = min 4 items.Length * rowHeight() + 2
    let contentRect index = this.GetItemRectangle index
    let hit (point: Point) =
        let index = this.IndexFromPoint point
        if index >= 0 && index < items.Length && (contentRect index).Contains point then Some index else None
    let toggle index =
        if this.Enabled && index >= 0 && index < items.Length then
            let _,_,check = items.[index]
            if check.Enabled then check.Checked <- not check.Checked
    do
        this.DrawMode <- DrawMode.OwnerDrawFixed
        this.IntegralHeight <- false
        this.BorderStyle <- BorderStyle.FixedSingle
        this.SelectionMode <- SelectionMode.One
        this.HorizontalScrollbar <- false
        this.Margin <- Padding(0, 4, 0, 4)
        this.ItemHeight <- rowHeight()
        this.Height <- visibleHeight()
        for index,(_,key,check) in items |> Array.indexed do
            this.Items.Add(Localization.getString key) |> ignore
            check.CheckedChanged.Add(fun _ -> this.notifyChecked(index))
            check.EnabledChanged.Add(fun _ -> this.Invalidate())
        this.FontChanged.Add(fun _ -> this.refreshMeasurements())
        this.DrawItem.Add(fun e ->
            if e.Index >= 0 && e.Index < items.Length then
                let slot,key,check = items.[e.Index]
                let dark = DarkMode.darkModeEnabled
                let selected = keyboardSelection && (e.State &&& DrawItemState.Selected) <> DrawItemState.None
                let background = if dark then DarkMode.darkPanel else this.BackColor
                let r = e.Bounds
                let bg = if selected then (if dark then DarkMode.darkAccent else SystemColors.Highlight) else background
                use brush = new SolidBrush(bg)
                e.Graphics.FillRectangle(brush, r)
                let enabled = this.Enabled && check.Enabled
                let fg = if not enabled then SystemColors.GrayText elif selected && not dark then SystemColors.HighlightText elif dark then DarkMode.darkText else this.ForeColor
                let boxSize = SettingsDpi.px 13
                let x = r.Left + SettingsDpi.px 6
                let box = Rectangle(x, r.Top + (r.Height-boxSize)/2, boxSize, boxSize)
                // Explicit colors keep the checkbox legible in both settings themes.
                use border = new Pen(fg)
                e.Graphics.DrawRectangle(border, box)
                if check.Checked then
                    use tick = new Pen(fg, float32 (SettingsDpi.px 2))
                    e.Graphics.DrawLines(tick, [|Point(box.Left+boxSize/5, box.Top+boxSize/2); Point(box.Left+boxSize*2/5, box.Top+boxSize*3/4); Point(box.Left+boxSize*4/5, box.Top+boxSize/4)|])
                let iconSize = SettingsDpi.px 24
                let icon = Rectangle(box.Right + SettingsDpi.px 8, r.Top + (r.Height-iconSize)/2, iconSize, iconSize)
                let appearance = Services.program.tabAppearanceInfo
                let colors =
                    match slot with
                    | AddTabButton.CloseAll _ -> appearance.closeAllTabsButtonNormalTabColor, appearance.closeAllTabsButtonNormalBorderColor, appearance.closeAllTabsButtonNormalTextColor
                    | _ -> appearance.addTabButtonNormalTabColor, appearance.addTabButtonNormalBorderColor, appearance.addTabButtonNormalTextColor
                AddTabButton.drawButton e.Graphics icon (float iconSize / 24.0) colors slot
                if not enabled then
                    use veil = new SolidBrush(Color.FromArgb(160, bg))
                    e.Graphics.FillRectangle(veil, icon)
                let name = Rectangle(icon.Right + SettingsDpi.px 8, r.Top, r.Right-icon.Right-SettingsDpi.px 12, r.Height)
                TextRenderer.DrawText(e.Graphics, Localization.getString key, this.Font, name, fg,
                    TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.SingleLine ||| TextFormatFlags.NoPrefix)
                if selected && this.Focused then ControlPaint.DrawFocusRectangle(e.Graphics, r, fg, bg))
        this.MouseMove.Add(fun e ->
            let caption = hit e.Location |> Option.map (fun index -> let _,key,_ = items.[index] in Localization.getString key) |> Option.defaultValue ""
            if tips.GetToolTip(this) <> caption then tips.SetToolTip(this, caption))
        this.MouseLeave.Add(fun _ -> tips.SetToolTip(this, ""))
        this.Disposed.Add(fun _ ->
            tips.Dispose()
            for _,_,check in items do check.Dispose())
    member private _.notifyChecked(index) =
        this.Invalidate()
        this.AccessibilityNotifyClients(AccessibleEvents.StateChange, index)
    override _.CreateAccessibilityInstance() =
        { new Control.ControlAccessibleObject(this) with
            override _.Role = AccessibleRole.List
            override _.GetChildCount() = items.Length
            override _.GetChild(index) =
                if index < 0 || index >= items.Length then null
                else
                    let _,key,check = items.[index]
                    { new AccessibleObject() with
                        override _.Name with get() = Localization.getString key and set _ = ()
                        override _.Role = AccessibleRole.CheckButton
                        override _.Parent = this.AccessibilityObject
                        override _.Bounds = this.RectangleToScreen(contentRect index)
                        override _.State =
                            AccessibleStates.Selectable ||| AccessibleStates.Focusable |||
                            (if check.Checked then AccessibleStates.Checked else AccessibleStates.None) |||
                            (if not this.Enabled || not check.Enabled then AccessibleStates.Unavailable else AccessibleStates.None) |||
                            (if this.SelectedIndex = index then AccessibleStates.Selected else AccessibleStates.None) |||
                            (if this.Focused && this.SelectedIndex = index then AccessibleStates.Focused else AccessibleStates.None)
                        override _.DefaultAction = check.AccessibilityObject.DefaultAction
                        override _.DoDefaultAction() = toggle index }
            override root.GetFocused() = if this.Focused then root.GetChild(this.SelectedIndex) else null
            override root.GetSelected() = root.GetChild(this.SelectedIndex) }
    member private _.refreshMeasurements() =
        this.ItemHeight <- rowHeight()
        this.Height <- visibleHeight()
        this.Invalidate()
    override _.ScaleControl(factor, specified) =
        base.ScaleControl(factor, specified)
        // Recompute after scaling: the font handler already uses device pixels.
        this.refreshMeasurements()
    override _.OnHandleCreated(e) =
        base.OnHandleCreated(e)
        this.refreshMeasurements()
    member _.choiceBounds index = contentRect index
    member _.choiceChecked index = let _,_,check = items.[index] in check.Checked
    member _.choiceEnabled index = this.Enabled && (let _,_,check = items.[index] in check.Enabled)
    override _.GetPreferredSize(proposedSize) =
        Size(proposedSize.Width, visibleHeight())
    override _.WndProc(message: Message byref) =
        // Preserve the distinction between mouse focus and keyboard entry.
        if message.Msg = 0x0201 || message.Msg = 0x0203 then
            mouseEntering <- true
            try base.WndProc(&message)
            finally mouseEntering <- false
        else
            base.WndProc(&message)
            // Re-measure after the parent has applied a monitor DPI change.
            if message.Msg = 0x02E3 then this.refreshMeasurements()
    override _.OnEnter(e) =
        base.OnEnter(e)
        keyboardSelection <- not mouseEntering
        if keyboardSelection then
            this.SelectedIndex <- items |> Array.tryFindIndex (fun (_,_,check) -> check.Enabled) |> Option.defaultValue -1
        this.Invalidate()
    override _.OnLostFocus(e) =
        base.OnLostFocus(e)
        this.Invalidate()
    override _.OnMouseDown(e) =
        keyboardSelection <- false
        this.Invalidate()
        match hit e.Location with
        | Some index ->
            base.OnMouseDown(e)
            if e.Button = MouseButtons.Left then toggle index
        | None -> ()
    override _.OnKeyDown(e) =
        keyboardSelection <- true
        if this.SelectedIndex < 0 then
            this.SelectedIndex <- items |> Array.tryFindIndex (fun (_,_,check) -> check.Enabled) |> Option.defaultValue -1
        this.Invalidate()
        if e.KeyCode = Keys.Space then
            toggle this.SelectedIndex
            e.Handled <- true
            e.SuppressKeyPress <- true
        else base.OnKeyDown(e)

/// A direction list that rejects disabled edges before notifying settings listeners.
type ToolbarPositionComboBox() as this =
    inherit ComboBox()
    let mutable previousIndex = -1
    let mutable reverting = false
    let mutable allowed = TabEdgeSettings.allowedOf Services.settings.root
    let enabled index =
        index >= 0 && index < TabEdgeSettings.toolButtonPositions.Length &&
        TabEdgeSettings.toolButtonPositionEnabled allowed TabEdgeSettings.toolButtonPositions.[index]
    do
        this.AutoSize <- true
        this.DropDownStyle <- ComboBoxStyle.DropDownList
        this.DrawMode <- DrawMode.OwnerDrawFixed
        SettingsField.apply this
        for key in ["ToolButtonsNone"; "ToolButtonsFirst"; "ToolButtonsTop"; "ToolButtonsLeft"; "ToolButtonsRight"; "ToolButtonsBottom"] do
            this.Items.Add(Localization.getString key) |> ignore
        this.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
        this.Margin <- Padding(0, EdgeRows.marginPx, 0, EdgeRows.marginPx)
    override _.GetPreferredSize(proposedSize) =
        let preferred = base.GetPreferredSize(proposedSize)
        Size(preferred.Width, max preferred.Height this.Height)
    member _.SetAllowedEdges(value) =
        allowed <- value
        this.Invalidate()
    override _.OnDrawItem(e) =
        if e.Index >= 0 && e.Index < this.Items.Count then
            let dark = DarkMode.darkModeEnabled
            let itemEnabled = enabled e.Index && this.Enabled
            let selected = itemEnabled && (e.State &&& DrawItemState.Selected) <> DrawItemState.None
            let background = if selected then (if dark then DarkMode.darkAccent else SystemColors.Highlight) elif dark then DarkMode.darkPanel else this.BackColor
            let foreground = if not itemEnabled then (if dark then Color.FromArgb(160, 160, 160) else SystemColors.GrayText) elif selected && not dark then SystemColors.HighlightText elif dark then DarkMode.darkText else this.ForeColor
            use brush = new SolidBrush(background)
            e.Graphics.FillRectangle(brush, e.Bounds)
            TextRenderer.DrawText(e.Graphics, this.GetItemText(this.Items.[e.Index]), this.Font,
                Rectangle(e.Bounds.X + 1, e.Bounds.Y, e.Bounds.Width - 2, e.Bounds.Height), foreground,
                TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.NoPrefix ||| TextFormatFlags.EndEllipsis)
            e.DrawFocusRectangle()
    override _.OnSelectedIndexChanged(e) =
        if not reverting then
            if enabled this.SelectedIndex then
                previousIndex <- this.SelectedIndex
                base.OnSelectedIndexChanged(e)
            else
                reverting <- true
                try this.SelectedIndex <- if enabled previousIndex then previousIndex else 1
                finally reverting <- false
    override _.OnKeyDown(e) =
        if not e.Alt && (e.KeyCode = Keys.Up || e.KeyCode = Keys.Down) then
            this.SelectedIndex <- TabEdgeSettings.nextToolButtonPositionIndex allowed this.SelectedIndex (if e.KeyCode = Keys.Up then -1 else 1)
            e.Handled <- true
            e.SuppressKeyPress <- true
        else base.OnKeyDown(e)

/// The buttons drawn on each tab.
type TabButtonsPanel() =
    let mutable refreshing = false
    let text = Localization.getString
    let buttonChoices = ResizeArray<unit -> unit>()
    let buttonChoice key captions =
        let values = [TabButtonPolicy.activeOnly; TabButtonPolicy.all; TabButtonPolicy.none]
        let combo = EdgeRows.choice (captions |> List.map text)
        buttonChoices.Add(fun () ->
            let value = Services.settings.getValue key |> unbox<string> |> TabButtonPolicy.normalize
            combo.SelectedIndex <- values |> List.findIndex ((=) value))
        combo.SelectedIndexChanged.Add(fun _ ->
            if not refreshing && combo.SelectedIndex >= 0 then Services.settings.setValue(key, box values.[combo.SelectedIndex]))
        combo :> Control
    let table =
        let grid =
            UIHelper.form (List2([
                "TabCloseButton", buttonChoice "tabCloseButton" ["TabCloseActiveOnly"; "TabCloseAll"; "TabCloseNone"]
                "TabPinButton", buttonChoice "tabPinButton" ["TabPinActiveOnly"; "TabPinAll"; "TabPinNone"] ]))
        grid.Dock <- DockStyle.Top
        grid.AutoSize <- true
        grid.AutoScroll <- false
        grid.Margin <- Padding(0)
        EdgeRows.alignRowCaptions grid
        for row in 0 .. 1 do
            let label = grid.GetControlFromPosition(0, row)
            label.MinimumSize <- Size(0, UIHelper.settingsRowHeightPx)
            label.Margin <- Padding(0)
            let control = grid.GetControlFromPosition(1, row)
            control.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
            control.Dock <- DockStyle.None
            control.Margin <- Padding(0)
            grid.RowStyles.[row].SizeType <- SizeType.AutoSize
        grid
    let refreshControls () =
        let previous = refreshing
        refreshing <- true
        try for refreshChoice in buttonChoices do refreshChoice()
        finally refreshing <- previous
    do refreshControls()
    member _.control = table :> Control
    member _.refresh() = refreshControls()

/// The tool buttons and the tab bar.
type ToolButtonsAndTabBarPanel() =
    let mutable refreshing = false
    let text = Localization.getString
    let position = new ToolbarPositionComboBox()
    let check caption =
        let control = new SettingsCheckBox(Text = caption, Anchor = AnchorStyles.Left)
        // Match the edge add-button row; an empty caption must not shrink the glyph.
        control.MinimumSize <- control.Size
        control.AutoSize <- not (String.IsNullOrEmpty caption)
        control
    // Keep the fixed ordering and the boundary together for future list editing.
    let rows = [
        ToolButtonChoice(AddTabButton.GroupMenu, "ToolButtonsGroupMenu", check "")
        ToolButtonChoice(AddTabButton.Settings, "ToolButtonsSettings", check "")
        ToolButtonChoice(AddTabButton.SnapPanel, "SnapPanelTitle", check "")
        ToolButtonChoice(AddTabButton.SnapLeft, "ToolButtonsSnapLeft", check "")
        ToolButtonChoice(AddTabButton.SnapRight, "ToolButtonsSnapRight", check "")
        ToolButtonChoice(AddTabButton.SnapUp, "ToolButtonsSnapUp", check "")
        ToolButtonChoice(AddTabButton.SnapDown, "ToolButtonsSnapDown", check "")
        ToolButtonChoice(AddTabButton.SnapTopLeft, "ToolButtonsSnapTopLeft", check "")
        ToolButtonChoice(AddTabButton.SnapTopRight, "ToolButtonsSnapTopRight", check "")
        ToolButtonChoice(AddTabButton.SnapBottomLeft, "ToolButtonsSnapBottomLeft", check "")
        ToolButtonChoice(AddTabButton.SnapBottomRight, "ToolButtonsSnapBottomRight", check "")
        ToolButtonChoice(AddTabButton.SnapMaximize, "ToolButtonsSnapMaximize", check "")
        ToolButtonChoice(AddTabButton.CloseAll false, "ToolButtonsCloseAll", check "") ]
    let choice slot = rows |> List.pick (function ToolButtonChoice(s,_,check) when s = slot -> Some check | _ -> None)
    let menu = choice AddTabButton.GroupMenu
    let settingsButton = choice AddTabButton.Settings
    let snapPanel = choice AddTabButton.SnapPanel
    let snapLeft = choice AddTabButton.SnapLeft
    let snapRight = choice AddTabButton.SnapRight
    let snapUp = choice AddTabButton.SnapUp
    let snapDown = choice AddTabButton.SnapDown
    let snapTopLeft = choice AddTabButton.SnapTopLeft
    let snapTopRight = choice AddTabButton.SnapTopRight
    let snapBottomLeft = choice AddTabButton.SnapBottomLeft
    let snapBottomRight = choice AddTabButton.SnapBottomRight
    let snapMaximize = choice AddTabButton.SnapMaximize
    let close = choice (AddTabButton.CloseAll false)
    let choices = new ToolButtonCheckList(rows)
    let titleBar = check ""
    let titleBarDragSnap = check ""
    let hide = check ""
    let moveCursor = check ""
    let mode = EdgeRows.choice (["CloseAllButtonConfirm"; "CloseAllButtonImmediate"] |> List.map text)
    let table =
        let fields = List2([
            "ToolButtonsDisplay", position :> Control
            "ToolButtons", choices :> Control
            "HideGroupItemsInTabMenu", hide :> Control
            "CloseAllTabsButtonBehavior", mode :> Control
            "SnapButtonMoveCursor", moveCursor :> Control
            "", new Panel() :> Control
            "ShowTitleBar", titleBar :> Control
            "TitleBarDragSnap", titleBarDragSnap :> Control ])
        let grid = UIHelper.form fields
        grid.Dock <- DockStyle.Top
        grid.AutoSize <- true
        grid.AutoScroll <- false
        grid.Margin <- Padding(0)
        EdgeRows.alignRowCaptions grid
        // Keep the caption on the row grid; match the ordinary field gap below.
        choices.Anchor <- AnchorStyles.Top ||| AnchorStyles.Left ||| AnchorStyles.Right
        choices.Margin <- Padding(0, (UIHelper.settingsRowHeightPx - SettingsField.heightPx) / 2, 0, 0)
        let choicesLabel = grid.GetControlFromPosition(0, 1)
        choicesLabel.Anchor <- AnchorStyles.Top ||| AnchorStyles.Left
        choicesLabel.Margin <- Padding(0)
        for row in [0; 2; 3; 4; 6; 7] do
            let label = grid.GetControlFromPosition(0, row)
            label.MinimumSize <- Size(0, UIHelper.settingsRowHeightPx)
            label.Margin <- Padding(0)
            let control = grid.GetControlFromPosition(1, row)
            control.Anchor <- if row = 2 || row = 6 || row = 7 then AnchorStyles.Left else AnchorStyles.Left ||| AnchorStyles.Right
            control.Dock <- DockStyle.None
            control.Margin <- Padding(0)
            grid.RowStyles.[row].SizeType <- SizeType.AutoSize
        // Allow the existing long cursor caption to wrap in the label column.
        moveCursor.Anchor <- AnchorStyles.Left
        UIHelper.settingsHalfRowGap grid 5
        // Use laid-out bounds, because native combo borders and DPI rounding
        // do not scale in exactly the same way as the row's minimum height.
        let mutable aligningList = false
        grid.Layout.Add(fun _ ->
            if not aligningList then
                let rowTop = grid.DisplayRectangle.Top + (grid.GetRowHeights().[0..0] |> Array.sum)
                // The gap between two stacked fields, taken from a field row.
                let gap = grid.GetRowHeights().[3] - mode.Height
                let inset = max 0 (gap - (rowTop - position.Bottom))
                if choices.Margin.Top <> inset || choices.Margin.Bottom <> inset then
                    aligningList <- true
                    try choices.Margin <- Padding(0, inset, 0, inset)
                    finally aligningList <- false)
        grid
    let refreshControls () =
        let previousRefreshing = refreshing
        refreshing <- true
        try
            let root = Services.settings.root
            let settings = TabEdgeSettings.toolButtons root
            titleBar.Checked <- TabEdgeSettings.showTitleBar root
            titleBarDragSnap.Checked <- TabEdgeSettings.titleBarDragSnap root
            titleBarDragSnap.Enabled <- titleBar.Checked
            table.GetControlFromPosition(0, 7).Enabled <- titleBar.Checked
            position.SetAllowedEdges(TabEdgeSettings.allowedOf root)
            position.SelectedIndex <- TabEdgeSettings.toolButtonPositions |> List.findIndex ((=) settings.position)
            let checks = [menu; settingsButton; snapPanel; snapLeft; snapRight; snapUp; snapDown; snapTopLeft; snapTopRight; snapBottomLeft; snapBottomRight; snapMaximize; close]
            let enabled = TabEdgeSettings.toolButtonChecksEnabled (settings.position <> "none") [settings.groupMenu; settings.settingsButton; settings.snapPanelButton; settings.snapLeftButton; settings.snapRightButton; settings.snapUpButton; settings.snapDownButton; settings.snapTopLeftButton; settings.snapTopRightButton; settings.snapBottomLeftButton; settings.snapBottomRightButton; settings.snapMaximizeButton; settings.closeAll]
            List.iter2 (fun (check: SettingsCheckBox) isEnabled -> check.Enabled <- isEnabled) checks enabled
            choices.Enabled <- settings.position <> "none"
            table.GetControlFromPosition(0, 1).Enabled <- choices.Enabled
            settingsButton.Checked <- settings.settingsButton
            snapPanel.Checked <- settings.snapPanelButton
            snapLeft.Checked <- settings.snapLeftButton
            snapRight.Checked <- settings.snapRightButton
            snapUp.Checked <- settings.snapUpButton
            snapDown.Checked <- settings.snapDownButton
            snapTopLeft.Checked <- settings.snapTopLeftButton
            snapTopRight.Checked <- settings.snapTopRightButton
            snapBottomLeft.Checked <- settings.snapBottomLeftButton
            snapBottomRight.Checked <- settings.snapBottomRightButton
            snapMaximize.Checked <- settings.snapMaximizeButton
            menu.Checked <- settings.groupMenu
            close.Checked <- settings.closeAll
            hide.Enabled <- TabEdgeSettings.menuEnabled settings
            table.GetControlFromPosition(0, 2).Enabled <- hide.Enabled
            hide.Checked <- settings.hideGroupItems
            mode.Enabled <- TabEdgeSettings.closeEnabled settings
            table.GetControlFromPosition(0, 3).Enabled <- mode.Enabled
            mode.SelectedIndex <- TabEdgeSettings.closeAllModeChoices |> List.findIndex (fun (_, value) -> value = TabEdgeSettings.closeAllConfirmation root)
            moveCursor.Enabled <- TabEdgeSettings.snapCursorEnabled settings
            table.GetControlFromPosition(0, 4).Enabled <- moveCursor.Enabled
            moveCursor.Checked <- TabEdgeSettings.snapButtonMoveCursor root
        finally refreshing <- previousRefreshing
    let save () =
        if not refreshing && position.SelectedIndex >= 0 then
            let root = Services.settings.root
            let previous = TabEdgeSettings.toolButtons root
            let requested = { previous with position = TabEdgeSettings.toolButtonPositions.[position.SelectedIndex]
                                            groupMenu = menu.Checked; settingsButton = settingsButton.Checked; snapPanelButton = snapPanel.Checked; snapLeftButton = snapLeft.Checked; snapRightButton = snapRight.Checked; snapUpButton = snapUp.Checked; snapDownButton = snapDown.Checked; snapTopLeftButton = snapTopLeft.Checked; snapTopRightButton = snapTopRight.Checked; snapBottomLeftButton = snapBottomLeft.Checked; snapBottomRightButton = snapBottomRight.Checked; snapMaximizeButton = snapMaximize.Checked; closeAll = close.Checked; hideGroupItems = hide.Checked }
            let settings, resetConfirmation = TabEdgeSettings.transitionToolButtons previous requested
            refreshing <- true
            try
                TabEdgeSettings.writeToolButtons root settings
                if resetConfirmation then TabEdgeSettings.writeCloseAllMode root TabEdgeSettings.Confirm
                Services.settings.root <- root
                TabEdgeSettings.changed.Trigger(Services.settings.root)
                refreshControls()
            finally refreshing <- false
    do
        refreshControls()
        titleBar.CheckedChanged.Add(fun _ ->
            if not refreshing then
                let root = Services.settings.root
                TabEdgeSettings.writeTitleBar root titleBar.Checked
                Services.settings.root <- root
                TabEdgeSettings.changed.Trigger(Services.settings.root))
        titleBarDragSnap.CheckedChanged.Add(fun _ ->
            if not refreshing then
                let root = Services.settings.root
                TabEdgeSettings.writeTitleBarDragSnap root titleBarDragSnap.Checked
                Services.settings.root <- root
                TabEdgeSettings.changed.Trigger(Services.settings.root))
        position.SelectedIndexChanged.Add(fun _ -> save())
        for check in [menu; settingsButton; snapPanel; snapLeft; snapRight; snapUp; snapDown; snapTopLeft; snapTopRight; snapBottomLeft; snapBottomRight; snapMaximize; close; hide] do check.CheckedChanged.Add(fun _ -> save())
        mode.SelectedIndexChanged.Add(fun _ ->
            if not refreshing && mode.SelectedIndex >= 0 then
                let root = Services.settings.root
                TabEdgeSettings.writeCloseAllMode root (snd TabEdgeSettings.closeAllModeChoices.[mode.SelectedIndex])
                Services.settings.root <- root
                TabEdgeSettings.changed.Trigger(Services.settings.root))
        moveCursor.CheckedChanged.Add(fun _ ->
            if not refreshing then
                let root = Services.settings.root
                TabEdgeSettings.writeSnapButtonMoveCursor root moveCursor.Checked
                Services.settings.root <- root
                TabEdgeSettings.changed.Trigger(Services.settings.root))
        let subscription = TabEdgeSettings.changed.Publish.Subscribe(fun _ -> refreshControls())
        table.Disposed.Add(fun _ ->
            subscription.Dispose())
    member _.control = table :> Control
    member _.refresh() = refreshControls()

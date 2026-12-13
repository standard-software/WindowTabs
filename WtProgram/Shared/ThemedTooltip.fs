namespace Bemo
open System
open System.Drawing
open System.Windows.Forms

module ThemedTooltip =
    let padding scale = max 1 (int (Math.Round(8.0 * scale)))

    let measure (graphics: Graphics) (font: Font) (text: string) scale (area: Size) =
        let pad = padding scale
        let width = max 1 (min (int (Math.Round(500.0 * scale))) (area.Width - 2 * pad))
        use format = new StringFormat()
        let measured = graphics.MeasureString(text, font, width, format)
        Size(max 1 (min area.Width (int (Math.Ceiling(float measured.Width)) + 2 * pad)),
             max 1 (min area.Height (int (Math.Ceiling(float measured.Height)) + 2 * pad)))

    let draw (graphics: Graphics) (font: Font) text (colors: Color * Color * Color) scale (bounds: Rectangle) =
        let background, foreground, border = colors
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

    let create getColors (getScale: Graphics -> float) =
        let tooltip = new ToolTip(OwnerDraw = true, UseAnimation = false, UseFading = false)
        tooltip.Popup.Add(fun e ->
            let control = e.AssociatedControl
            use graphics = control.CreateGraphics()
            let area = Screen.FromControl(control).WorkingArea.Size
            e.ToolTipSize <- measure graphics control.Font (tooltip.GetToolTip(control)) (getScale graphics) area)
        tooltip.Draw.Add(fun e ->
            draw e.Graphics e.AssociatedControl.Font e.ToolTipText (getColors()) (getScale e.Graphics) e.Bounds)
        tooltip

    let createForTabs () =
        // TabStrip uses this dark surface and white text in both application themes.
        // Resolve the palette on each draw, just as for theme-dependent callers.
        let tooltip = create (fun () -> TooltipColors.forTheme true) (fun graphics -> float graphics.DpiX / 96.0)
        tooltip.UseAnimation <- true
        tooltip.UseFading <- true
        tooltip

    let attachToToolStrip (strip: ToolStrip) =
        let tooltip = createForTabs ()
        strip.ShowItemToolTips <- false
        let mutable current: ToolStripItem = null
        let attach (item: ToolStripItem) =
            item.MouseEnter.Add(fun _ ->
                current <- item
                tooltip.SetToolTip(strip, item.ToolTipText))
            item.MouseLeave.Add(fun _ ->
                if Object.ReferenceEquals(current, item) then
                    current <- null
                    tooltip.SetToolTip(strip, ""))
        for item in strip.Items do attach item
        strip.ItemAdded.Add(fun e -> attach e.Item)
        strip.MouseLeave.Add(fun _ ->
            current <- null
            tooltip.SetToolTip(strip, ""))
        strip.Disposed.Add(fun _ -> tooltip.Dispose())
        tooltip

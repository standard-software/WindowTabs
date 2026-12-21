namespace Bemo
open System
open System.Drawing
open System.Runtime.InteropServices
open System.Windows.Forms
open Aga.Controls.Tree

module TooltipColors =
    let darkBackground = Color.FromArgb(40, 40, 40)
    let darkForeground = Color.White

    // Tab tooltips have no separate border; use their surface at the edge.
    let forTheme dark =
        if dark then darkBackground, darkForeground, darkBackground
        else SystemColors.Info, SystemColors.InfoText, SystemColors.WindowFrame

module private SettingsColors =
    let darkSurface = Color.FromArgb(32, 32, 32)

module SettingsCheckBoxLayout =
    let isDark (cb: CheckBox) =
        cb.FlatStyle = FlatStyle.Flat && cb.BackColor = SettingsColors.darkSurface

    let darkCaptionFlags =
        TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.NoPadding

    // Settings use a left-to-right, middle-left glyph and caption, normally on one line.
    let glyph (control: Control) =
        let side = 13 + control.Padding.Left
        Rectangle(0, (control.Height - side) / 2, side, side)

    let darkCaptionArea (cb: CheckBox) =
        let x = (glyph cb).Width + SettingsDpi.pxFor cb 4
        Rectangle(x, 0, max 0 (cb.Width - x), cb.Height)

    let caption (cb: CheckBox) (graphics: Graphics) =
        if String.IsNullOrEmpty(cb.Text) then Rectangle.Empty
        elif isDark cb then
            let area = darkCaptionArea cb
            if area.Width <= 0 || area.Height <= 0 then Rectangle.Empty
            else
                // Match the custom GDI caption, including its clipping and vertical alignment.
                let size = TextRenderer.MeasureText(graphics, cb.Text, cb.Font, area.Size, darkCaptionFlags)
                Rectangle.Intersect(area, Rectangle(area.X, area.Y + (area.Height - size.Height) / 2, size.Width, size.Height))
        else
            // Match the Flat adapter: padded client, native check + 1, then
            // the two-pixel text inset. Keep native painting and focus intact.
            let native = int (11.0 * float graphics.DpiX / 96.0)
            let field = Rectangle(cb.Padding.Left + native + 1, cb.Padding.Top,
                                  max 0 (cb.ClientSize.Width - cb.Padding.Horizontal - native - 1),
                                  max 0 (cb.ClientSize.Height - cb.Padding.Vertical))
            let area = Rectangle.Inflate(field, -2, -2)
            if area.Width <= 0 || area.Height <= 0 then Rectangle.Empty
            else
                let size =
                    if cb.UseCompatibleTextRendering then
                        // The Framework adapter measures on a display DC, even
                        // when painting into a bitmap with a different DPI.
                        use measure = cb.CreateGraphics()
                        use format = new StringFormat(Alignment = StringAlignment.Near,
                                                      LineAlignment = StringAlignment.Center,
                                                      Trimming = StringTrimming.Character)
                        format.HotkeyPrefix <- if cb.UseMnemonic then Drawing.Text.HotkeyPrefix.Show else Drawing.Text.HotkeyPrefix.None
                        Size.Ceiling(measure.MeasureString(cb.Text, cb.Font, SizeF(float32 area.Width, float32 area.Height), format))
                    else
                        let flags = TextFormatFlags.WordBreak ||| TextFormatFlags.TextBoxControl |||
                                    (if cb.UseMnemonic then enum<TextFormatFlags> 0 else TextFormatFlags.NoPrefix)
                        TextRenderer.MeasureText(cb.Text, cb.Font, area.Size, flags)
                let bounds = Rectangle(area.X, area.Y + (area.Height - size.Height) / 2, size.Width, size.Height)
                let bounds = Rectangle.Intersect(bounds, field)
                let clip = if cb.UseCompatibleTextRendering then field else area
                let bounds = Rectangle.Intersect(bounds, clip)
                // PaintField shifts GDI+ text left by one and extends its width.
                if cb.UseCompatibleTextRendering then Rectangle(bounds.X - 1, bounds.Y, bounds.Width + 1, bounds.Height)
                else bounds

/// A disabled Label paints an embossed, shadowed text. Paint the plain grey
/// that the disabled radio buttons and check boxes of the dialog use instead.
module FlatDisabledLabel =
    let private attached = System.Runtime.CompilerServices.ConditionalWeakTable<Control, obj>()
    let private color = Color.FromArgb(160, 160, 160)
    let private paint (label: Label) (e: PaintEventArgs) =
        // Only the plain case; anything else keeps the native painting.
        if not label.Enabled && not (String.IsNullOrEmpty label.Text) && isNull label.Image &&
           label.BackColor.A = 255uy && not label.AutoEllipsis && label.RightToLeft <> RightToLeft.Yes then
            let area = Rectangle(label.Padding.Left, label.Padding.Top,
                                 max 0 (label.ClientSize.Width - label.Padding.Horizontal),
                                 max 0 (label.ClientSize.Height - label.Padding.Vertical))
            use background = new SolidBrush(label.BackColor)
            e.Graphics.FillRectangle(background, label.ClientRectangle)
            let align = int label.TextAlign
            let right = align &&& (int ContentAlignment.TopRight ||| int ContentAlignment.MiddleRight ||| int ContentAlignment.BottomRight) <> 0
            let center = align &&& (int ContentAlignment.TopCenter ||| int ContentAlignment.MiddleCenter ||| int ContentAlignment.BottomCenter) <> 0
            let bottom = align &&& (int ContentAlignment.BottomLeft ||| int ContentAlignment.BottomCenter ||| int ContentAlignment.BottomRight) <> 0
            let middle = align &&& (int ContentAlignment.MiddleLeft ||| int ContentAlignment.MiddleCenter ||| int ContentAlignment.MiddleRight) <> 0
            if label.UseCompatibleTextRendering then
                // Same GDI+ layout as the enabled text, so it does not shift.
                use format = new StringFormat()
                format.Alignment <- if right then StringAlignment.Far elif center then StringAlignment.Center else StringAlignment.Near
                format.LineAlignment <- if bottom then StringAlignment.Far elif middle then StringAlignment.Center else StringAlignment.Near
                format.HotkeyPrefix <- if label.UseMnemonic then Drawing.Text.HotkeyPrefix.Show else Drawing.Text.HotkeyPrefix.None
                use brush = new SolidBrush(color)
                e.Graphics.DrawString(label.Text, label.Font, brush, RectangleF(float32 area.X, float32 area.Y, float32 area.Width, float32 area.Height), format)
            else
                let flags =
                    (if right then TextFormatFlags.Right elif center then TextFormatFlags.HorizontalCenter else TextFormatFlags.Left) |||
                    (if bottom then TextFormatFlags.Bottom elif middle then TextFormatFlags.VerticalCenter else TextFormatFlags.Top) |||
                    TextFormatFlags.WordBreak ||| TextFormatFlags.TextBoxControl |||
                    (if label.UseMnemonic then enum<TextFormatFlags> 0 else TextFormatFlags.NoPrefix)
                TextRenderer.DrawText(e.Graphics, label.Text, label.Font, area, color, flags)
    let rec apply (control: Control) =
        match control with
        | :? Label as label when not (control :? LinkLabel) ->
            if not (attached.TryGetValue(control) |> fst) then
                attached.Add(control, obj())
                label.Paint.Add(paint label)
        | _ -> ()
        for child in control.Controls do apply child

module ScaledChoiceGlyph =
    let private images = System.Collections.Generic.Dictionary<bool * int * bool, Bitmap>()

    // Theme parts can keep their intrinsic size even in a larger destination.
    // Render once at the design size and explicitly scale the resulting pixels.
    let draw (graphics: Graphics) (bounds: Rectangle) radio state =
        let themed = Application.RenderWithVisualStyles
        lock images (fun () ->
            let key = radio, state, themed
            let bitmap =
                match images.TryGetValue key with
                | true, image -> image
                | _ ->
                    let image = new Bitmap(13, 13)
                    image.SetResolution(96.0f, 96.0f)
                    use g = Graphics.FromImage image
                    if not radio && state % 4 = 0 then
                        // Native disabled theme contrast varies; match disabled input text.
                        use pen = new Pen(SystemColors.GrayText)
                        g.DrawRectangle(pen, Rectangle(0, 0, 12, 12))
                        if state = 12 then
                            use brush = new SolidBrush(SystemColors.GrayText)
                            g.FillRectangle(brush, Rectangle(3, 5, 7, 3))
                        elif state = 8 then
                            use tick = new Pen(SystemColors.GrayText, 2.0f)
                            g.DrawLines(tick, [| Point(3, 6); Point(5, 9); Point(10, 3) |])
                    elif themed then
                        let renderer = VisualStyles.VisualStyleRenderer("BUTTON", (if radio then 2 else 3), state)
                        renderer.DrawBackground(g, Rectangle(0, 0, 13, 13))
                    else
                        let flags = (if state >= 5 then ButtonState.Checked else ButtonState.Normal) |||
                                    (if state % 4 = 0 then ButtonState.Inactive else ButtonState.Normal)
                        if radio then ControlPaint.DrawRadioButton(g, Rectangle(0, 0, 13, 13), flags)
                        else ControlPaint.DrawCheckBox(g, Rectangle(0, 0, 13, 13), flags)
                    images.Add(key, image)
                    image
            graphics.DrawImage(bitmap, bounds))

    let private attached = System.Runtime.CompilerServices.ConditionalWeakTable<Control, obj>()
    let rec applyLight (control: Control) =
        match control with
        | :? CheckBox | :? RadioButton ->
            if not (attached.TryGetValue(control) |> fst) then
                attached.Add(control, obj())
                let radio = control :? RadioButton
                (match control with
                 | :? CheckBox as cb -> cb.FlatStyle <- FlatStyle.Flat
                 | :? RadioButton as rb -> rb.FlatStyle <- FlatStyle.Flat
                 | _ -> ())
                SettingsDpi.applyGlyphPadding control
                let mutable hot = false
                let mutable pressed = false
                control.MouseEnter.Add(fun _ -> hot <- true; control.Invalidate())
                control.MouseLeave.Add(fun _ -> hot <- false; pressed <- false; control.Invalidate())
                control.MouseDown.Add(fun _ -> pressed <- true; control.Invalidate())
                control.MouseUp.Add(fun _ -> pressed <- false; control.Invalidate())
                control.Paint.Add(fun e ->
                    let state =
                        match control with
                        | :? CheckBox as cb -> if cb.CheckState = CheckState.Indeterminate then 9 elif cb.Checked then 5 else 1
                        | :? RadioButton as rb -> if rb.Checked then 5 else 1
                        | _ -> 1
                    let state = state + (if not control.Enabled then 3 elif pressed then 2 elif hot then 1 else 0)
                    let native = int ((if radio then 12.0 else 11.0) * float e.Graphics.DpiX / 96.0)
                    use background = new SolidBrush(control.BackColor)
                    e.Graphics.FillRectangle(background, Rectangle(0, 0, control.Padding.Left + native + 1, control.Height))
                    draw e.Graphics (SettingsCheckBoxLayout.glyph control) radio state)
        | _ -> ()
        for child in control.Controls do applyLight child

// Settings subpages share the form surface, while headers keep normal tab styling.
type SettingsSurfaceTabControl() =
    inherit TabControl()
    override this.WndProc(m: byref<Message>) =
        base.WndProc(&m)
        if m.Msg = 0x000F || m.Msg = 0x0318 then
            let paint (g: Graphics) =
                let form = this.FindForm()
                if not (isNull form) then
                    let top =
                        if this.TabCount = 0 then 0
                        else this.GetTabRect(0).Bottom + 2
                    let state = g.Save()
                    g.ExcludeClip(this.DisplayRectangle)
                    use brush = new SolidBrush(form.BackColor)
                    g.FillRectangle(brush, Rectangle(0, top, this.Width, max 0 (this.Height - top)))
                    g.Restore(state)
            if m.Msg = 0x0318 && m.WParam <> IntPtr.Zero then
                use g = Graphics.FromHdc(m.WParam)
                paint g
            elif m.Msg = 0x000F then
                use g = Graphics.FromHwnd(this.Handle)
                paint g

module DarkMode =
    // Dark theme palette inspired by Win11 / VS Dark.
    //   darkSurface : form bg + most static surfaces (mid-dark)
    //   darkPanel   : page area, active tab, input controls (slightly lighter)
    //   darkTabStrip: tab strip background + inactive tabs (darker than
    //                 darkSurface so the strip is visually distinct from the
    //                 system title bar above it)
    //   darkBorder  : separator strokes
    //   darkText    : foreground
    //   darkAccent  : selection / pressed / focus ring
    let darkSurface = SettingsColors.darkSurface
    let darkPanel = Color.FromArgb(45, 45, 45)
    let darkTabStrip = Color.FromArgb(20, 20, 20)
    let darkBorder = Color.FromArgb(64, 64, 64)
    let darkText = Color.FromArgb(240, 240, 240)
    let darkAccent = Color.FromArgb(0, 120, 212)

    // Match the disabled captions of labels, check boxes and radio buttons.
    let comboBoxTextColor (combo: ComboBox) =
        if combo.Enabled then darkText else Color.FromArgb(160, 160, 160)

    // Module-wide flag set by DesktopManagerForm before view construction.
    // Used by code paths that need to know dark mode is on but live in
    // modules below DesktopManagerForm in compile order (e.g.
    // DarkNodeCheckBox factory, etc.).
    let mutable darkModeEnabled = false

    // The shipped Aga.Controls.dll is a prebuilt binary so we can't add a
    // dark-mode flag to its source. Instead we paint over the column headers
    // ourselves via the public Paint event and tint cell text via the public
    // BaseTextControl.DrawText event (see attachDarkTreeViewAdvOverlay).

    [<DllImport("dwmapi.dll", EntryPoint = "DwmSetWindowAttribute")>]
    extern int private DwmSetWindowAttributeNative(IntPtr hwnd, int attr, int& pvAttribute, int cbAttribute)

    [<DllImport("uxtheme.dll", CharSet = CharSet.Unicode, EntryPoint = "SetWindowTheme")>]
    extern int private SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList)

    [<DllImport("user32.dll")>]
    extern IntPtr private GetWindowDC(IntPtr hWnd)

    [<DllImport("user32.dll")>]
    extern int private ReleaseDC(IntPtr hWnd, IntPtr hDC)

    [<DllImport("user32.dll")>]
    extern bool private ValidateRect(IntPtr hWnd, IntPtr lpRect)

    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode)>]
    extern IntPtr private LoadLibraryW(string lpLibFileName)

    [<DllImport("kernel32.dll")>]
    extern IntPtr private GetProcAddress(IntPtr hModule, IntPtr lpProcName)

    [<UnmanagedFunctionPointer(CallingConvention.Winapi)>]
    type SetPreferredAppModeDelegate = delegate of int -> int

    [<UnmanagedFunctionPointer(CallingConvention.Winapi)>]
    type FlushMenuThemesDelegate = delegate of unit -> unit

    let DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19
    let DWMWA_USE_IMMERSIVE_DARK_MODE = 20

    let mutable private setPreferredAppMode : SetPreferredAppModeDelegate option = None
    let mutable private flushMenuThemes : FlushMenuThemesDelegate option = None

    // Initialize dark mode for menus
    let private initializeDarkModeForMenus() =
        try
            let hUxtheme = LoadLibraryW("uxtheme.dll")
            if hUxtheme <> IntPtr.Zero then
                // ordinal 135 = SetPreferredAppMode (Windows 10 1903+)
                let pSetPreferredAppMode = GetProcAddress(hUxtheme, IntPtr(135))
                if pSetPreferredAppMode <> IntPtr.Zero then
                    setPreferredAppMode <- Some(Marshal.GetDelegateForFunctionPointer<SetPreferredAppModeDelegate>(pSetPreferredAppMode))

                // ordinal 136 = FlushMenuThemes
                let pFlushMenuThemes = GetProcAddress(hUxtheme, IntPtr(136))
                if pFlushMenuThemes <> IntPtr.Zero then
                    flushMenuThemes <- Some(Marshal.GetDelegateForFunctionPointer<FlushMenuThemesDelegate>(pFlushMenuThemes))

        with
        | ex ->
            System.Diagnostics.Debug.WriteLine(sprintf "Failed to initialize dark mode menu APIs: %s" ex.Message)

    do initializeDarkModeForMenus()

    let setDarkModeForMenus(enabled: bool) =
        try
            match setPreferredAppMode with
            | Some(func) ->
                // 0 = Default (Light mode), 1 = AllowDark (Dark mode)
                let mode = if enabled then 1 else 0
                func.Invoke(mode) |> ignore
            | None -> ()

            match flushMenuThemes with
            | Some(func) ->
                func.Invoke()
            | None -> ()
        with
        | ex -> ()

    // Stronger hint than AllowDark: tells uxtheme to treat the entire process
    // as a dark-mode app. Combined with SetWindowTheme(DarkMode_*) per control
    // this lets dark-aware native pieces switch over even when WinForms colors
    // alone wouldn't reach them.
    let setPreferredAppModeForceDark() =
        try
            match setPreferredAppMode with
            | Some(func) -> func.Invoke(2) |> ignore
            | None -> ()
            match flushMenuThemes with
            | Some(func) -> func.Invoke()
            | None -> ()
        with _ -> ()

    let useImmersiveDarkMode (handle: IntPtr) (enabled: bool) =
        try
            // Always try to apply dark mode on Windows (don't check version)
            // First set the window theme
            if enabled then
                SetWindowTheme(handle, "DarkMode_Explorer", null) |> ignore

            // Try both attribute values to ensure compatibility
            let mutable value = if enabled then 1 else 0

            // Try the newer attribute first (Windows 11/10 20H1+)
            let result1 = DwmSetWindowAttributeNative(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, &value, sizeof<int>)

            // Also try the older attribute (Windows 10 older builds)
            let result2 = DwmSetWindowAttributeNative(handle, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, &value, sizeof<int>)

            result1 = 0 || result2 = 0
        with
        | _ -> false

    let setControlTheme (handle: IntPtr) (subAppName: string) =
        try SetWindowTheme(handle, subAppName, null) |> ignore
        with _ -> ()

    // ComboBox dropdown handle retrieval — used to theme the popup listbox
    // separately from the combo proper.
    [<StructLayout(LayoutKind.Sequential)>]
    type private COMBOBOXINFO =
        struct
            val mutable cbSize: int32
            val mutable rcItem: System.Drawing.Rectangle
            val mutable rcButton: System.Drawing.Rectangle
            val mutable buttonState: int32
            val mutable hwndCombo: IntPtr
            val mutable hwndItem: IntPtr
            val mutable hwndList: IntPtr
        end

    [<DllImport("user32.dll")>]
    extern bool private GetComboBoxInfo(IntPtr hwndCombo, COMBOBOXINFO& info)

    // Recursively apply a "best effort" dark color scheme to a WinForms control
    // tree. Type-aware so each control category gets sensible BackColor / ForeColor
    // / BorderStyle defaults.
    let rec applyDarkColorsToControl (control: Control) =
        try
            match control with
            | :? TextBox as tb ->
                tb.BackColor <- darkPanel
                tb.ForeColor <- darkText
                // NumericUpDown's inner UpDownEdit is also a TextBox, and
                // walking children of NumericUpDown brings us here. The outer
                // NumericUpDown already wears FixedSingle (recoloured in
                // NCPAINT) so a second FixedSingle on the inner edit produces
                // the visible double border the user reported. Inner edit
                // gets None.
                tb.BorderStyle <-
                    match tb.Parent with
                    | :? NumericUpDown -> BorderStyle.None
                    | _ when (match tb.Tag with :? string as t -> t = SettingsField.noBorderTag | _ -> false) ->
                        BorderStyle.None
                    | _ -> BorderStyle.FixedSingle
            | :? NumericUpDown as nud ->
                nud.BackColor <- darkPanel
                nud.ForeColor <- darkText
                // FixedSingle keeps a 1-px border in the NON-CLIENT area —
                // OUTSIDE the inner TextBox's client rect — so focus state
                // changes on the inner edit can never erase the top edge.
                // The inner TextBox has its DarkMode_CFD theme stripped (in
                // applyDarkNativeThemeToControl) so we don't get a second
                // "double" border, and DarkNumericUpDownFrameSubclass
                // recolors this NC border in dark grey via WM_NCPAINT.
                // A field inside a box of its own leaves the border to the box.
                nud.BorderStyle <-
                    match nud.Tag with
                    | :? string as t when t = SettingsField.noBorderTag -> BorderStyle.None
                    | _ -> BorderStyle.FixedSingle
            | :? Button as btn ->
                // Skip buttons whose BackColor IS the content (e.g. the
                // ColorEditor's color-swatch button). They are tagged with
                // "DarkModePreserveColor" so we don't overwrite the chosen
                // color when applying the theme.
                let preserve =
                    match btn.Tag with
                    | :? string as s when s = "DarkModePreserveColor" -> true
                    | _ -> false
                if preserve then
                    // Preserve content color but switch to Flat with a 1-px
                    // dark border so the system "raised" chrome doesn't add
                    // a thick white frame around the swatch.
                    btn.FlatStyle <- FlatStyle.Flat
                    btn.FlatAppearance.BorderColor <- darkBorder
                    btn.FlatAppearance.BorderSize <- 1
                if not preserve then
                    btn.BackColor <- darkPanel
                    btn.ForeColor <- darkText
                    btn.FlatStyle <- FlatStyle.Flat
                    btn.FlatAppearance.BorderColor <- darkBorder
                    // FlatStyle still uses the system "disabled" foreground
                    // color when btn.Enabled = false, which renders as nearly
                    // black on our dark panel. For text-only buttons, re-draw
                    // the text on top in a readable tone (lighter when
                    // enabled, mid-grey when disabled). Skip image-bearing
                    // buttons so we don't overlap their glyph.
                    if isNull btn.Image then
                        btn.Paint.Add(fun e ->
                            if not (System.String.IsNullOrEmpty(btn.Text)) then
                                let g = e.Graphics
                                let textColor =
                                    if btn.Enabled then darkText
                                    else Color.FromArgb(160, 160, 160)
                                use bgBrush = new SolidBrush(darkPanel)
                                g.FillRectangle(bgBrush, btn.ClientRectangle)
                                use borderPen = new Pen(darkBorder)
                                let r = btn.ClientRectangle
                                g.DrawRectangle(borderPen, Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1))
                                let alignFlags =
                                    match btn.TextAlign with
                                    | ContentAlignment.MiddleLeft -> TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter
                                    | ContentAlignment.MiddleRight -> TextFormatFlags.Right ||| TextFormatFlags.VerticalCenter
                                    | ContentAlignment.TopCenter -> TextFormatFlags.HorizontalCenter ||| TextFormatFlags.Top
                                    | ContentAlignment.BottomCenter -> TextFormatFlags.HorizontalCenter ||| TextFormatFlags.Bottom
                                    | _ -> TextFormatFlags.HorizontalCenter ||| TextFormatFlags.VerticalCenter
                                TextRenderer.DrawText(g, btn.Text, btn.Font, btn.ClientRectangle, textColor, alignFlags ||| TextFormatFlags.EndEllipsis))
            | :? CheckBox as cb ->
                cb.BackColor <- darkSurface
                cb.ForeColor <- darkText
                // FlatStyle.Flat lets FlatAppearance colors take effect, but
                // the underlying glyph rendering can still leak system grey
                // through. Attach a Paint handler that overpaints the box area
                // with pure black + grey border + light check glyph AFTER the
                // system paint, guaranteeing the desired look. The box is 13 x
                // 13 at 100% and grows with the monitor scale - WinForms' own
                // glyph does not, so this overpaint is also what keeps the
                // check box in proportion with the text beside it.
                cb.FlatStyle <- FlatStyle.Flat
                cb.FlatAppearance.CheckedBackColor <- darkSurface
                cb.FlatAppearance.BorderColor <- Color.FromArgb(120, 120, 120)
                cb.FlatAppearance.MouseOverBackColor <- Color.FromArgb(60, 60, 60)
                cb.FlatAppearance.MouseDownBackColor <- Color.FromArgb(60, 60, 60)
                // Make room for a glyph bigger than the 13 px WinForms lays
                // out. A left Padding moves the caption AND WinForms' own
                // glyph right by that many pixels and widens an AutoSize
                // button by the same amount - both measured - so reserving
                // (scaled - 13) px there is what buys the space. Assigned
                // absolutely, not accumulated: this walk runs twice per
                // dialog (before Show and again from
                // applyDarkThemeBranch15ToForm), and SettingsDpi registers
                // the control so a monitor change recomputes the reservation
                // rather than letting Control.Scale multiply a number that is
                // not proportional to the scale. Every check box and radio
                // button in the settings views is built with Padding.Empty,
                // so Padding.Left IS the reservation, which is also what lets
                // the Paint handler derive the box size from it.
                SettingsDpi.applyGlyphPadding cb
                cb.Paint.Add(fun e ->
                    let g = e.Graphics
                    let boxRect = SettingsCheckBoxLayout.glyph cb
                    let boxSize = boxRect.Width
                    // Redraw disabled text in the standard readable grey, using
                    // the same caption origin as enabled checkboxes.
                    use wipe = new SolidBrush(cb.BackColor)
                    g.FillRectangle(wipe, cb.ClientRectangle)
                    let textRect = SettingsCheckBoxLayout.darkCaptionArea cb
                    let textColor = if cb.Enabled then darkText else Color.FromArgb(160, 160, 160)
                    TextRenderer.DrawText(g, cb.Text, cb.Font, textRect, textColor,
                        SettingsCheckBoxLayout.darkCaptionFlags)
                    // Fill the box with the parent surface tone so the box
                    // visually melts into the background (only the grey
                    // border outlines it). Matches the "transparent / match
                    // bg" preference from branch-18 review.
                    use bg = new SolidBrush(cb.BackColor)
                    g.FillRectangle(bg, boxRect)
                    use border = new Pen(if cb.Enabled then Color.FromArgb(120, 120, 120) else textColor)
                    g.DrawRectangle(border, boxRect)
                    // The tick was drawn against a 13-px box, so every offset
                    // and the pen width are ratios of it rather than constants.
                    let ratio = float boxSize / 13.0
                    let at (v: int) = int (Math.Round(float v * ratio, MidpointRounding.AwayFromZero))
                    if cb.Checked then
                        use checkPen = new Pen(textColor, float32 (2.0 * ratio))
                        checkPen.StartCap <- System.Drawing.Drawing2D.LineCap.Round
                        checkPen.EndCap <- System.Drawing.Drawing2D.LineCap.Round
                        g.DrawLines(checkPen, [|
                            Point(boxRect.X + at 3, boxRect.Y + at 6)
                            Point(boxRect.X + at 5, boxRect.Y + at 9)
                            Point(boxRect.X + at 10, boxRect.Y + at 3)
                        |])
                    elif cb.CheckState = CheckState.Indeterminate then
                        use fillBrush = new SolidBrush(textColor)
                        g.FillRectangle(fillBrush, Rectangle(boxRect.X + at 3, boxRect.Y + at 5, boxRect.Width - at 6, max 1 (at 3))))
            | :? RadioButton as rb ->
                rb.BackColor <- darkSurface
                rb.ForeColor <- darkText
                rb.FlatStyle <- FlatStyle.Flat
                rb.FlatAppearance.CheckedBackColor <- darkSurface
                rb.FlatAppearance.BorderColor <- Color.FromArgb(120, 120, 120)
                rb.FlatAppearance.MouseOverBackColor <- Color.FromArgb(60, 60, 60)
                rb.FlatAppearance.MouseDownBackColor <- Color.FromArgb(60, 60, 60)
                // Same reservation as the CheckBox above, and it matters more
                // here: every radio button in the settings views carries a
                // caption, so an enlarged circle with no padding would be
                // drawn straight over its first characters.
                SettingsDpi.applyGlyphPadding rb
                rb.Paint.Add(fun e ->
                    let g = e.Graphics
                    let circleSize = 13 + rb.Padding.Left
                    // Erase the native flat glyph first, exactly like the
                    // CheckBox above. RadioButtonFlatAdapter draws its ring
                    // (int)(12 * DpiX / 96) px wide from x = Padding.Left, so
                    // the right of the ring survived outside the circle drawn
                    // below on any scaled monitor. The caption clearance was
                    // scanned on the same replica and behaves identically -
                    // +3 px at 100% widening to +7 px at 250% - which matters
                    // more here than for the CheckBox, because these are the
                    // controls in the settings views that actually carry a
                    // caption (the check boxes come from UIHelper.BoolEditor
                    // and their text lives in the label column instead).
                    use wipe = new SolidBrush(rb.BackColor)
                    // The native caption of a disabled flat radio button is
                    // near black, unreadable on the dark surface. Draw the
                    // caption here in both states, like the CheckBox above,
                    // so it does not shift when the button is disabled.
                    g.FillRectangle(wipe, rb.ClientRectangle)
                    let textX = circleSize + SettingsDpi.pxFor rb 4
                    let textRect = Rectangle(textX, 0, max 0 (rb.Width - textX), rb.Height)
                    let textColor = if rb.Enabled then darkText else Color.FromArgb(160, 160, 160)
                    TextRenderer.DrawText(g, rb.Text, rb.Font, textRect, textColor,
                        SettingsCheckBoxLayout.darkCaptionFlags)
                    let circleY = (rb.Height - circleSize) / 2
                    let circleRect = Rectangle(0, circleY, circleSize, circleSize)
                    g.SmoothingMode <- System.Drawing.Drawing2D.SmoothingMode.AntiAlias
                    // Match the parent surface so the circle outline sits on
                    // an invisible disc rather than a stark black puck.
                    use bg = new SolidBrush(rb.BackColor)
                    g.FillEllipse(bg, circleRect)
                    use border = new Pen(Color.FromArgb(120, 120, 120))
                    g.DrawEllipse(border, circleRect)
                    if rb.Checked then
                        // 4 px inside a 13-px circle; kept as that ratio.
                        let dotInset = max 1 (int (Math.Round(4.0 * float circleSize / 13.0, MidpointRounding.AwayFromZero)))
                        let dotRect = Rectangle(circleRect.X + dotInset, circleRect.Y + dotInset, circleRect.Width - dotInset * 2, circleRect.Height - dotInset * 2)
                        use dot = new SolidBrush(darkText)
                        g.FillEllipse(dot, dotRect))
            | :? ComboBox as cmb ->
                cmb.BackColor <- darkPanel
                cmb.ForeColor <- darkText
                cmb.FlatStyle <- FlatStyle.Flat
                // Only own the popup rendering for combos that don't already
                // have a custom DrawItem (the colorThemeComboBox uses
                // OwnerDrawVariable + its own DrawItem with category-aware
                // separators — overdrawing on top of it would put a divider
                // line on EVERY item, which is what the user reported in
                // dark mode). For other combos, promote DrawMode to
                // OwnerDrawFixed and render items in dark palette.
                let weOwnDrawing = cmb.DrawMode = DrawMode.Normal
                if weOwnDrawing then
                    cmb.DrawMode <- DrawMode.OwnerDrawFixed
                    cmb.DrawItem.Add(fun e ->
                        let g = e.Graphics
                        let isSelected = (e.State &&& DrawItemState.Selected) <> DrawItemState.None
                        let bgColor = if isSelected then darkAccent else darkPanel
                        use bg = new SolidBrush(bgColor)
                        g.FillRectangle(bg, e.Bounds)
                        if e.Index >= 0 && e.Index < cmb.Items.Count then
                            let txt =
                                match cmb.Items.[e.Index] with
                                | null -> ""
                                | o -> o.ToString()
                            TextRenderer.DrawText(
                                g, txt, cmb.Font, e.Bounds, comboBoxTextColor cmb,
                                TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.EndEllipsis))
                // Theme the dropdown LIST (popup) separately when it's about
                // to open. The popup is a different HWND from the combo proper
                // so SetWindowTheme on the combo doesn't reach it.
                cmb.DropDown.Add(fun _ ->
                    try
                        let mutable info = Unchecked.defaultof<COMBOBOXINFO>
                        info.cbSize <- Marshal.SizeOf(typeof<COMBOBOXINFO>)
                        if GetComboBoxInfo(cmb.Handle, &info) && info.hwndList <> IntPtr.Zero then
                            setControlTheme info.hwndList "DarkMode_Explorer"
                    with _ -> ())
            | :? StatusBar as sb ->
                sb.BackColor <- darkSurface
                sb.ForeColor <- darkText
                // StatusBar.Panels also need their colors; the BackColor of
                // the StatusBar covers the bar itself but each panel can draw
                // separately. We rely on the panels inheriting the parent.
                sb.SizingGrip <- false
            | :? TreeViewAdv as tva ->
                // Aga's TreeViewAdv: set the WinForms-level colors. Column
                // headers are overpainted in attachDarkTreeViewAdvOverlay
                // below since the prebuilt DLL still uses SystemBrushes for
                // them. Cell text color is hooked via BaseTextControl.DrawText
                // events on each NodeControl.
                tva.BackColor <- darkPanel
                tva.ForeColor <- darkText
                // The default LineColor (SystemColors.ControlDark, light
                // gray) is invisible against the dark background. Use a
                // mid-tone so the tree branch lines are at least faintly
                // visible.
                tva.LineColor <- Color.FromArgb(120, 120, 120)
                // HideSelection makes the inactive (focus-elsewhere)
                // selection invisible. Without this, the workspace tab's
                // initial appearance shows light selection background under
                // light text — a "row is selected but invisible" symptom.
                tva.HideSelection <- true
                // Default BorderStyle.Fixed3D draws a thick light sunken
                // edge around the tree which looks like a "white frame"
                // against the dark theme. Drop it so the tree blends with
                // the surrounding TabPage.
                tva.BorderStyle <- BorderStyle.None
            | :? Label as lbl ->
                lbl.BackColor <- darkSurface
                lbl.ForeColor <- darkText
            | :? GroupBox as gb ->
                gb.BackColor <- darkSurface
                gb.ForeColor <- darkText
            | :? TabControl as tc ->
                tc.BackColor <- darkTabStrip
                tc.ForeColor <- darkText
            | :? TabPage as tp ->
                // Page area uses darkPanel so it matches the active tab's fill
                tp.BackColor <- if tp.Parent :? SettingsSurfaceTabControl then darkSurface else darkPanel
                tp.ForeColor <- darkText
            | :? ListView as lv ->
                lv.BackColor <- darkPanel
                lv.ForeColor <- darkText
            | :? ListBox as lb ->
                lb.BackColor <- darkPanel
                lb.ForeColor <- darkText
            | :? DataGridView as dgv ->
                dgv.BackgroundColor <- darkSurface
                dgv.GridColor <- darkBorder
                dgv.DefaultCellStyle.BackColor <- darkPanel
                dgv.DefaultCellStyle.ForeColor <- darkText
                dgv.ColumnHeadersDefaultCellStyle.BackColor <- darkSurface
                dgv.ColumnHeadersDefaultCellStyle.ForeColor <- darkText
                dgv.RowHeadersDefaultCellStyle.BackColor <- darkSurface
                dgv.RowHeadersDefaultCellStyle.ForeColor <- darkText
                dgv.EnableHeadersVisualStyles <- false
            | _ ->
                // Also covers Panel and TableLayoutPanel, which used to have
                // their own (identical, and for TableLayoutPanel unreachable -
                // it derives from Panel) branches here.
                control.BackColor <- darkSurface
                control.ForeColor <- darkText
        with _ -> ()
        for child in control.Controls do
            applyDarkColorsToControl(child)

    // SetWindowTheme pass — see branch 3 commit message for rationale.
    let rec applyDarkNativeThemeToControl (control: Control) =
        let applyTheme () =
            try
                if control.IsHandleCreated then
                    match control with
                    | :? ComboBox ->
                        // Disable visual styles entirely on the combo proper so
                        // the system stops drawing hover/focus border flashes
                        // (white-blink on MouseEnter). Our FlatStyle.Flat +
                        // DarkComboBoxSubclass owns the appearance instead. The
                        // dropdown LIST popup is themed separately via
                        // DarkMode_Explorer in the cmb.DropDown handler.
                        SetWindowTheme(control.Handle, "", "") |> ignore
                    | :? TextBox when not (control.Parent :? NumericUpDown) ->
                        // The dark edit theme paints its own border, and a
                        // different one under the mouse and with the caret in
                        // it, over the frame drawn by DarkTextBoxFrameSubclass.
                        // Without the theme the frame is the only line there is.
                        SetWindowTheme(control.Handle, "", "") |> ignore
                    | :? TextBox when (control.Parent :? NumericUpDown) ->
                        // Inner edit of NumericUpDown: kill its DarkMode_CFD
                        // border so the only visible frame is the outer
                        // FixedSingle (recoloured by DarkNumericUpDownFrameSubclass
                        // via WM_NCPAINT). Without this we'd see the inner CFD
                        // 1-px line plus the outer FixedSingle 1-px line as a
                        // visible double border.
                        SetWindowTheme(control.Handle, "", "") |> ignore
                    | _ ->
                        let appName =
                            match control with
                            | :? TextBox -> "DarkMode_CFD"
                            | :? NumericUpDown -> "DarkMode_CFD"
                            | :? ListView -> "DarkMode_Explorer"
                            | :? ListBox -> "DarkMode_Explorer"
                            | :? DataGridView -> "DarkMode_Explorer"
                            | _ -> "DarkMode_Explorer"
                        setControlTheme control.Handle appName
            with _ -> ()
        // Apply now if the handle is already created. Otherwise defer to
        // HandleCreated — TabPages and their nested controls (e.g.
        // Interaction page's AutoScroll TableLayoutPanel) are realized lazily
        // when the user first selects the tab, so applying the theme only
        // during the initial form-load pass would leave their NC scrollbars
        // unthemed.
        if control.IsHandleCreated then applyTheme()
        else control.HandleCreated.Add(fun _ -> applyTheme())
        for child in control.Controls do
            applyDarkNativeThemeToControl(child)

    // Owner-draw the tab headers of a TabControl. Active tab uses darkPanel
    // (matching the page area for visual unity) and inactive tabs use
    // darkTabStrip (noticeably darker so they're readily distinguishable
    // from the active tab). The fill extends 2 px BELOW the tab bounds to
    // hide the system divider line between the strip and the page; we do
    // NOT extend above any more — that caused inactive-tab text to overlap
    // the strip top edge.
    let attachDarkTabControlOwnerDraw (tabControl: TabControl) =
        // Tab geometry only — actual painting is done by
        // DarkTabControlFrameSubclass which fully owns WM_PAINT and paints
        // each tab + the page-frame area itself. DrawMode stays Normal
        // because no DrawItem dispatch is needed (base.WndProc never runs
        // for WM_PAINT once the subclass is attached).
        tabControl.ItemSize <- Size(0, 26)
        tabControl.SizeMode <- TabSizeMode.Normal

    // Owner-draw a GroupBox: the system always paints the title text + frame
    // in window colors, so we paint a dark frame + dark title text on top.
    let attachDarkGroupBoxOwnerDraw (gb: GroupBox) =
        gb.Paint.Add(fun e ->
            let g = e.Graphics
            use bgBrush = new SolidBrush(darkSurface)
            g.FillRectangle(bgBrush, gb.ClientRectangle)
            let textSize = TextRenderer.MeasureText(gb.Text, gb.Font)
            let halfText = textSize.Height / 2
            use borderPen = new Pen(darkBorder)
            // Outer frame with a gap above for the title text
            let titleStart = if String.IsNullOrEmpty(gb.Text) then 0 else 8
            let titleEnd = titleStart + textSize.Width
            // Top: left gap + skip text + right gap
            g.DrawLine(borderPen, 0, halfText, titleStart - 2, halfText)
            g.DrawLine(borderPen, titleEnd + 2, halfText, gb.Width - 1, halfText)
            // Sides + bottom
            g.DrawLine(borderPen, 0, halfText, 0, gb.Height - 1)
            g.DrawLine(borderPen, gb.Width - 1, halfText, gb.Width - 1, gb.Height - 1)
            g.DrawLine(borderPen, 0, gb.Height - 1, gb.Width - 1, gb.Height - 1)
            if not (String.IsNullOrEmpty(gb.Text)) then
                use textBrush = new SolidBrush(darkText)
                g.DrawString(gb.Text, gb.Font, textBrush, float32 titleStart, 0.0f))

    // Walk a control tree and attach owner-draw handlers to every TabControl
    // and GroupBox encountered.
    let rec attachDarkOwnerDrawHandlers (control: Control) =
        match control with
        | :? TabControl as tc -> attachDarkTabControlOwnerDraw tc
        | :? GroupBox as gb -> attachDarkGroupBoxOwnerDraw gb
        | _ -> ()
        for child in control.Controls do
            attachDarkOwnerDrawHandlers(child)

    // === Branch-7 era helper, retained ===================================
    // The TabControl background fill helper (paint-event based) was retired
    // when branch 21 took over WM_PAINT entirely (base.WndProc skipped, so
    // the Paint event no longer fires) — see DarkTabControlFrameSubclass
    // below. The HotKey common control fallback below remains as a safety
    // net for the rare case where dark mode is on but UseManaged is somehow
    // false.

    // Throw multiple theme names at the HotKey common control to find one it
    // accepts, plus force its WinForms-side properties. If none stick, the
    // user at least sees the control clearly because its parent (set up by
    // applyDarkColorsToControl) is dark.
    let tryDarkenHotKeyLikeControl (control: Control) =
        try
            // The HotKey common control class name is "msctls_hotkey32".
            // We can't easily detect that from F# without P/Invoking GetClassName;
            // detect by the (already-public) BackColor/ForeColor write attempt
            // and the fact that this is called from a HotKey-aware caller.
            control.BackColor <- darkPanel
            control.ForeColor <- darkText
            if control.IsHandleCreated then
                // The HOTKEY common control occasionally responds to the modern
                // explorer dark-mode theme; try a few candidates.
                setControlTheme control.Handle "DarkMode_CFD"
                setControlTheme control.Handle "DarkMode_Explorer"
                setControlTheme control.Handle "DarkMode"
        with _ -> ()

    // Detect candidates by class name and apply the HotKey-specific treatment.
    [<DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")>]
    extern int private GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount)

    let private classNameOf (handle: IntPtr) =
        let buf = System.Text.StringBuilder(64)
        let len = GetClassName(handle, buf, buf.Capacity)
        if len > 0 then buf.ToString() else ""

    let rec applyDarkExtraTreatments (control: Control) =
        try
            // HotKey common control: identified by class name
            if control.IsHandleCreated then
                let cls = classNameOf control.Handle
                if cls = "msctls_hotkey32" || cls.StartsWith("msctls_hotkey") then
                    tryDarkenHotKeyLikeControl control
        with _ -> ()
        for child in control.Controls do
            applyDarkExtraTreatments(child)

    // === Branch-9 specific helpers =====================================
    // Branch 9 attacks the residual problem cases reported in branch 7
    // testing: TreeViewAdv (column headers + node text), TabControl
    // background gaps, StatusBar visibility, and ComboBox drop-down popups.
    // It modifies treeviewadv source (TreeColumn / BaseTextControl /
    // TreeViewAdv.Draw) to honor a dark-mode flag and pairs that with
    // F#-side hooks for the WinForms layer.

    // NativeWindow subclass that overpaints WM_ERASEBKGND with the dark
    // surface so the entire TabControl client area starts off dark — the
    // owner-drawn tab headers and the (also-dark) tab pages sit on top of
    // this background, eliminating any "right of the last tab" or "between
    // strip and page" light gaps.
    type private DarkBackgroundSubclass(target: Control) as this =
        inherit NativeWindow()
        let WM_ERASEBKGND = 0x0014
        // TabControl uses the dedicated darkTabStrip color so the strip is
        // visibly distinct from the system title bar; everything else uses
        // darkSurface.
        let bgColor =
            match target with
            | :? TabControl -> darkTabStrip
            | _ -> darkSurface
        do
            let attach() = if target.IsHandleCreated then this.AssignHandle(target.Handle)
            attach()
            target.HandleCreated.Add(fun _ -> attach())
            target.HandleDestroyed.Add(fun _ -> this.ReleaseHandle())
        override this.WndProc(m: byref<Message>) =
            if m.Msg = WM_ERASEBKGND then
                try
                    use g = Graphics.FromHdc(m.WParam)
                    use brush = new SolidBrush(bgColor)
                    g.FillRectangle(brush, target.ClientRectangle)
                    m.Result <- IntPtr(1)
                with _ ->
                    base.WndProc(&m)
            else
                base.WndProc(&m)

    // Branch-13 TabControl frame killer. The WM_ERASEBKGND subclass above
    // covers the initial background, but the system still draws a 2-3 px
    // light frame around the tab page during WM_PAINT. This subclass
    // intercepts WM_PAINT, lets the system paint normally (so the
    // owner-drawn tabs appear), then immediately overpaints the four frame
    // strips around the selected tab page with darkSurface.
    // Full-owner-paint TabControl subclass. Earlier branches let the OS
    // paint the tab control via base.WndProc and then over-painted darker
    // colours on top, but the OS-drawn 1-px frame around the tab pages
    // kept showing through near the strip/page boundary (the "white line
    // under the tabs" the user reported through B17-B20). This subclass
    // takes over WM_PAINT entirely: skips base.WndProc, paints background
    // / each tab / frame area from scratch, and ValidateRect's the whole
    // window so the OS does not re-issue a paint. WM_ERASEBKGND is also
    // suppressed so the system never gets to flash a light background
    // first.
    type private DarkTabControlFrameSubclass(tc: TabControl) as this =
        inherit NativeWindow()
        let WM_PAINT = 0x000F
        let WM_ERASEBKGND = 0x0014
        let attach() =
            try if tc.IsHandleCreated && this.Handle = IntPtr.Zero then this.AssignHandle(tc.Handle)
            with _ -> ()
        let paintAll (g: Graphics) =
            try
                let cr = tc.ClientRectangle
                // Background: darkTabStrip everywhere first; will be
                // overpainted with darkPanel for the page-frame area below.
                use stripBrush = new SolidBrush(darkTabStrip)
                g.FillRectangle(stripBrush, cr)
                // stripBottom = bottom edge of the tab strip
                let stripBottom =
                    if tc.TabPages.Count > 0 then
                        try (tc.GetTabRect(0)).Bottom
                        with _ -> 26
                    else 26
                // Page-frame area: from stripBottom down, paint with
                // darkPanel so the area around (and under) the active tab
                // matches the tab page surface. This intentionally extends
                // up to stripBottom (does NOT enter the tab strip), so
                // inactive tabs keep their darker fill all the way to
                // their bottom edge — no "light band under tabs".
                use pageBrush = new SolidBrush(if tc :? SettingsSurfaceTabControl then darkSurface else darkPanel)
                if cr.Height > stripBottom then
                    g.FillRectangle(pageBrush, Rectangle(0, stripBottom, cr.Width, cr.Height - stripBottom))
                // Each tab: paint background + text. Replicates the per-
                // tab DrawItem dispatch so we don't depend on base.WndProc
                // running.
                use textBrush = new SolidBrush(darkText)
                use format = new StringFormat()
                format.Alignment <- StringAlignment.Center
                format.LineAlignment <- StringAlignment.Center
                let selectedIndex = tc.SelectedIndex
                for i in 0 .. tc.TabPages.Count - 1 do
                    try
                        let r = tc.GetTabRect(i)
                        let isSelected = i = selectedIndex
                        let bg = if isSelected then darkPanel else darkTabStrip
                        use bgBrush = new SolidBrush(bg)
                        // Slightly extend each tab fill so the system's old
                        // 1-px outline (now never drawn anyway) cannot
                        // reappear at the edges.
                        let extended = Rectangle(r.X - 1, r.Y - 2, r.Width + 2, r.Height + 4)
                        g.FillRectangle(bgBrush, extended)
                        let txt = tc.TabPages.[i].Text
                        let textRectF = RectangleF(float32 r.X, float32 r.Y, float32 r.Width, float32 r.Height)
                        g.DrawString(txt, tc.Font, textBrush, textRectF, format)
                    with _ -> ()
            with _ -> ()
        do
            attach()
            tc.HandleCreated.Add(fun _ -> attach())
            tc.HandleDestroyed.Add(fun _ -> try this.ReleaseHandle() with _ -> ())
            // Repaint on selection change so the active-tab fill follows
            // the user's click immediately.
            tc.SelectedIndexChanged.Add(fun _ -> try tc.Invalidate() with _ -> ())
        override this.WndProc(m: byref<Message>) =
            match m.Msg with
            | msg when msg = WM_ERASEBKGND ->
                m.Result <- IntPtr(1)
            | msg when msg = WM_PAINT ->
                use g = Graphics.FromHwnd(tc.Handle)
                paintAll g
                ValidateRect(tc.Handle, IntPtr.Zero) |> ignore
                m.Result <- IntPtr.Zero
            | 0x0318 when tc :? SettingsSurfaceTabControl && m.WParam <> IntPtr.Zero ->
                use g = Graphics.FromHdc(m.WParam)
                paintAll g
                m.Result <- IntPtr.Zero
            | _ ->
                base.WndProc(&m)

    // Walk the control tree and attach the dark-erase subclass to TabControls
    // and to any other control where the system paints a light background that
    // can't be covered via BackColor alone (notably TreeViewAdv's scrollbar
    // box corner). For TabControls also attach the frame-killer subclass so
    // the post-WM_PAINT system frame around the selected tab page is
    // overdrawn dark.
    let rec attachDarkBackgroundSubclassRecursive (control: Control) =
        match control with
        | :? TabControl as tc ->
            DarkBackgroundSubclass(control) |> ignore
            DarkTabControlFrameSubclass(tc) |> ignore
        | _ -> ()
        for child in control.Controls do
            attachDarkBackgroundSubclassRecursive(child)

    // Force every TreeViewAdv in the tree to invalidate so the new dark
    // overlays take effect on already-rendered cells / headers.
    let rec invalidateTreeViewAdvs (control: Control) =
        match control with
        | :? TreeViewAdv as tva -> tva.Invalidate()
        | _ -> ()
        for child in control.Controls do
            invalidateTreeViewAdvs(child)

    // TreeViewAdv.OnPaint doesn't call base.OnPaint(e), so the Paint event
    // never fires — Aga's prebuilt control owns the entire paint cycle. To
    // overlay the column header we have to subclass via NativeWindow and
    // overdraw after WM_PAINT lets the base do its system-themed render.
    type private DarkTreeViewAdvSubclass(tva: TreeViewAdv) as this =
        inherit NativeWindow()
        let WM_PAINT = 0x000F
        let attach() =
            try if tva.IsHandleCreated && this.Handle = IntPtr.Zero then this.AssignHandle(tva.Handle)
            with _ -> ()
        do
            attach()
            tva.HandleCreated.Add(fun _ -> attach())
            tva.HandleDestroyed.Add(fun _ -> try this.ReleaseHandle() with _ -> ())
        override this.WndProc(m: byref<Message>) =
            base.WndProc(&m)
            if m.Msg = WM_PAINT then
                try
                    use g = Graphics.FromHwnd(tva.Handle)
                    use bg = new SolidBrush(darkPanel)
                    // Overpaint the scrollbar corner box (the small square
                    // between vertical + horizontal scrollbars when both are
                    // visible). Aga's TreeViewAdv.DrawScrollBarsBox fills it
                    // with SystemBrushes.Control which renders light against
                    // dark mode. Mirror Aga's geometry: the rect from the
                    // bottom-right of DisplayRectangle to the bottom-right of
                    // ClientRectangle.
                    let cr = tva.ClientRectangle
                    let dr = tva.DisplayRectangle
                    if cr.Width > dr.Width && cr.Height > dr.Height then
                        let cornerRect = Rectangle(dr.Right, dr.Bottom, cr.Width - dr.Width, cr.Height - dr.Height)
                        g.FillRectangle(bg, cornerRect)
                    // Column header overpaint.
                    if tva.UseColumns then
                        // SettingsDpi assigns this same height to Aga's native
                        // layout at every DPI, including a return to 100%.
                        // Keep overpaint aligned with the first content row.
                        let columnHeaderHeight = tva.ColumnHeaderHeight
                        let headerRect = Rectangle(0, 0, cr.Width, columnHeaderHeight)
                        g.FillRectangle(bg, headerRect)
                        // Draw a subtle bottom rule for the header
                        use border = new Pen(Color.FromArgb(80, 80, 80))
                        g.DrawLine(border, 0, columnHeaderHeight - 1, cr.Width, columnHeaderHeight - 1)
                        // Column titles + per-column divider lines on the right
                        // edge of each column header.
                        let mutable contentX = 0
                        let headerPad = SettingsDpi.pxFor tva 5
                        use textBrush = new SolidBrush(darkText)
                        use dividerPen = new Pen(Color.FromArgb(80, 80, 80))
                        use format = new StringFormat()
                        format.LineAlignment <- StringAlignment.Center
                        format.Trimming <- StringTrimming.EllipsisCharacter
                        format.FormatFlags <- StringFormatFlags.NoWrap
                        for col in tva.Columns do
                            if col.IsVisible then
                                let frozen = tva.FrozenWidth > 0 && col.Index < tva.FrozenColumnCount
                                let x = contentX - (if frozen then 0 else tva.OffsetX)
                                let state = g.Save()
                                if tva.FrozenWidth > 0 then
                                    let left = if frozen then 0 else tva.FrozenWidth
                                    let right = if frozen then min tva.FrozenWidth dr.Width else dr.Width
                                    g.SetClip(Rectangle(left, 0, max 0 (right - left), columnHeaderHeight), Drawing2D.CombineMode.Intersect)
                                let r = RectangleF(float32 (x + headerPad), 0.0f, float32 (col.Width - headerPad * 2), float32 (columnHeaderHeight - 1))
                                format.Alignment <-
                                    match col.TextAlign with
                                    | HorizontalAlignment.Right -> StringAlignment.Far
                                    | HorizontalAlignment.Center -> StringAlignment.Center
                                    | _ -> StringAlignment.Near
                                if not (String.IsNullOrEmpty(col.Header)) then
                                    if col.Header.Contains("\n") then
                                        col.DrawHeaderText(g, Rectangle(x, 0, col.Width, columnHeaderHeight - 1), tva.Font, darkText, headerPad)
                                    else
                                        g.DrawString(col.Header, tva.Font, textBrush, r, format)
                                // Right divider — drawn in a slightly lighter
                                // tone so it's visible against darkPanel.
                                g.DrawLine(dividerPen, x + col.Width - 1, 2, x + col.Width - 1, columnHeaderHeight - 3)
                                g.Restore(state)
                                contentX <- contentX + col.Width
                with _ -> ()

    // Long-lived brush for the inactive-selection background so we don't
    // allocate one per draw call.
    let private inactiveSelectionBrush = new SolidBrush(Color.FromArgb(60, 60, 60))

    let attachDarkTreeViewAdvOverlay (tva: TreeViewAdv) =
        // Header overpaint via NativeWindow subclass (Paint event doesn't
        // fire because TreeViewAdv.OnPaint omits the base call).
        DarkTreeViewAdvSubclass(tva) |> ignore
        // TreeViewAdv hosts _vScrollBar / _hScrollBar (managed VScrollBar /
        // HScrollBar) as child controls. Their handles may not exist when the
        // form-wide DarkMode_Explorer theming pass runs (the scrollbars are
        // hidden until content overflows on that axis), so apply the theme
        // both eagerly (if already created) and on every later HandleCreated.
        // This addresses the "vertical scrollbar still light" report on the
        // Programs / Workspace tabs after the tree gains enough rows to
        // require scrolling.
        for child in tva.Controls do
            match child with
            | :? ScrollBar as sb ->
                let applyTheme () =
                    try
                        sb.BackColor <- darkPanel
                        if sb.IsHandleCreated then
                            setControlTheme sb.Handle "DarkMode_Explorer"
                    with _ -> ()
                applyTheme()
                sb.HandleCreated.Add(fun _ -> applyTheme())
                // Resize / VisibleChanged don't recreate the handle but a
                // theme re-apply is cheap and keeps things stable across
                // show / hide transitions.
                sb.VisibleChanged.Add(fun _ -> applyTheme())
            | _ -> ()
        // Hook DrawText on each NodeControl that's a BaseTextControl. Active
        // selection keeps system highlight colors so the focus row stays
        // distinguishable; everything else goes light. Inactive selection
        // (focus elsewhere) gets a slightly-lighter dark surface so the
        // selection state is still visible — fixes the workspace-tab "initial
        // selection looks white" issue where SystemBrushes.InactiveBorder
        // resolves to a light shade against our dark background.
        for nc in tva.NodeControls do
            match nc with
            | :? Aga.Controls.Tree.NodeControls.BaseTextControl as btc ->
                btc.DrawText.Add(fun args ->
                    match args.Context.DrawSelection with
                    | DrawSelectionMode.Active -> ()
                    | DrawSelectionMode.Inactive ->
                        args.TextColor <- darkText
                        args.BackgroundBrush <- inactiveSelectionBrush :> Brush
                    | _ -> args.TextColor <- darkText)
            | _ -> ()

    let rec attachDarkTreeViewAdvOverlayRecursive (control: Control) =
        match control with
        | :? TreeViewAdv as tva -> attachDarkTreeViewAdvOverlay tva
        | _ -> ()
        for child in control.Controls do
            attachDarkTreeViewAdvOverlayRecursive(child)

    // Helper to draw a dark-themed downward chevron (▼) glyph centered in a
    // given rectangle. Used by the ComboBox and NumericUpDown subclasses to
    // overpaint the system-themed dropdown / spinner glyphs.
    let darkArrowOffsets (control: Control) =
        SettingsDpi.pxFor control 4, SettingsDpi.pxFor control 2, SettingsDpi.pxFor control 3

    let drawDarkArrow (control: Control) (g: Graphics) (rect: Rectangle) (down: bool) =
        let cx = rect.X + rect.Width / 2
        let cy = rect.Y + rect.Height / 2
        // Resolve the owning form on every paint, including after a monitor move.
        let w, near, far = darkArrowOffsets control
        let pts =
            if down then
                [| Point(cx - w, cy - near); Point(cx + w, cy - near); Point(cx, cy + far) |]
            else
                [| Point(cx - w, cy + near); Point(cx + w, cy + near); Point(cx, cy - far) |]
        use brush = new SolidBrush(darkText)
        g.FillPolygon(brush, pts)

    // After a ComboBox paints itself, overdraw the right-edge dropdown arrow
    // area in dark and re-render the chevron in light text. The arrow rect
    // is the rightmost ~17 px of the client rectangle.
    // Full-owner-paint ComboBox subclass. Earlier versions painted darkBorder
    // AFTER base.WndProc on top of the system render, but the system's
    // hover/focus paint (a brief white frame) was visible for the frame
    // before our overpaint landed. This version skips base.WndProc for
    // WM_PAINT entirely, paints the background / border / arrow / selected
    // text from scratch, and ValidateRect's the window so the OS doesn't
    // re-issue WM_PAINT. WM_ERASEBKGND is also suppressed so the system
    // never has a chance to flash a light background.
    // Allows a custom combo to share its selected-item renderer with dark paint.
    type PreviewComboBox() =
        inherit ComboBox()
        member this.DrawSelectedItem(graphics: Graphics, bounds: Rectangle) =
            let args = new DrawItemEventArgs(graphics, this.Font, bounds, this.SelectedIndex,
                                            (DrawItemState.ComboBoxEdit ||| (if this.Enabled then DrawItemState.None else DrawItemState.Disabled)),
                                            comboBoxTextColor this, darkPanel)
            this.OnDrawItem(args)

    // Shared by native painting and offscreen layout verification.
    let drawDarkComboBox (cmb: ComboBox) (g: Graphics) (r: Rectangle) =
        // Background
        use bg = new SolidBrush(darkPanel)
        g.FillRectangle(bg, r)
        // Right-edge arrow area
        let arrowWidth = SystemInformation.HorizontalScrollBarArrowWidth
        let arrowRect = Rectangle(r.Right - arrowWidth, r.Top, arrowWidth, r.Height)
        use sep = new Pen(darkBorder)
        g.DrawLine(sep, arrowRect.Left, arrowRect.Top + 2, arrowRect.Left, arrowRect.Bottom - 2)
        drawDarkArrow cmb g arrowRect true
        // Selected item text. For DropDownList style there is no
        // separate edit child, so we render the text ourselves to
        // ensure a fully-themed appearance with no system paint
        // leaking through.
        if cmb.SelectedIndex >= 0 && (cmb :? PreviewComboBox) then
            let itemRect = Rectangle(r.Left + 2, r.Top + 2, max 0 (r.Width - arrowWidth - 4), max 0 (r.Height - 4))
            let state = g.Save()
            try
                g.SetClip(itemRect)
                (cmb :?> PreviewComboBox).DrawSelectedItem(g, itemRect)
            finally
                g.Restore(state)
        elif cmb.SelectedIndex >= 0 then
            let txt =
                match cmb.Items.[cmb.SelectedIndex] with
                | null -> ""
                | o -> o.ToString()
            let textRect = Rectangle(r.Left + 4, r.Top, r.Width - arrowWidth - 8, r.Height)
            TextRenderer.DrawText(
                g, txt, cmb.Font, textRect, comboBoxTextColor cmb,
                TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.EndEllipsis)
        elif not (System.String.IsNullOrEmpty(cmb.Text)) then
            let textRect = Rectangle(r.Left + 4, r.Top, r.Width - arrowWidth - 8, r.Height)
            TextRenderer.DrawText(
                g, cmb.Text, cmb.Font, textRect, comboBoxTextColor cmb,
                TextFormatFlags.Left ||| TextFormatFlags.VerticalCenter ||| TextFormatFlags.EndEllipsis)
        // Border last so it sits on top of any earlier fill.
        use border = new Pen(darkBorder)
        g.DrawRectangle(border, Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1))

    type private DarkComboBoxSubclass(cmb: ComboBox) as this =
        inherit NativeWindow()
        let WM_PAINT = 0x000F
        let WM_ERASEBKGND = 0x0014
        let attach() =
            try if cmb.IsHandleCreated && this.Handle = IntPtr.Zero then this.AssignHandle(cmb.Handle)
            with _ -> ()
        let paintAll() =
            try
                use g = Graphics.FromHwnd(cmb.Handle)
                drawDarkComboBox cmb g cmb.ClientRectangle
            with _ -> ()
        do
            attach()
            cmb.HandleCreated.Add(fun _ -> attach())
            cmb.HandleDestroyed.Add(fun _ -> try this.ReleaseHandle() with _ -> ())
        override this.WndProc(m: byref<Message>) =
            match m.Msg with
            | msg when msg = WM_ERASEBKGND ->
                m.Result <- IntPtr(1)
            | msg when msg = WM_PAINT ->
                // Take over the paint cycle: render everything ourselves and
                // tell the OS the area is clean so no system paint runs.
                paintAll()
                ValidateRect(cmb.Handle, IntPtr.Zero) |> ignore
                m.Result <- IntPtr.Zero
            | _ ->
                base.WndProc(&m)

    // NumericUpDown outer-frame subclass: recolors the FixedSingle border
    // via WM_NCPAINT. The border lives in the NON-CLIENT area of the
    // NumericUpDown — outside the inner TextBox's client rectangle — so
    // even when the TextBox's WM_PAINT redraws on focus state change, it
    // can never erase any pixel of our border (the previous attempt
    // painted in the client area at Y=0 which the inner TextBox happily
    // overpainted on focus, leaving the user with a missing top edge).
    type private DarkNumericUpDownFrameSubclass(nud: NumericUpDown) as this =
        inherit NativeWindow()
        let WM_NCPAINT = 0x0085
        let WM_PAINT = 0x000F
        let WM_NCCALCSIZE = 0x0083
        let attach() =
            try
                if nud.IsHandleCreated && this.Handle <> nud.Handle then
                    if this.Handle <> IntPtr.Zero then this.ReleaseHandle()
                    this.AssignHandle(nud.Handle)
            with _ -> ()
        let paintBorder() =
            try
                let hdc = GetWindowDC(nud.Handle)
                if hdc <> IntPtr.Zero then
                    try
                        use g = Graphics.FromHdc(hdc)
                        use pen = new Pen(darkBorder)
                        // Window rect, in window coordinates: (0,0) -
                        // (Width-1, Height-1). The 1-px FixedSingle border
                        // occupies the outermost ring; we draw exactly on
                        // top of it.
                        g.DrawRectangle(pen, Rectangle(0, 0, nud.Width - 1, nud.Height - 1))
                    finally
                        ReleaseDC(nud.Handle, hdc) |> ignore
            with _ -> ()
        do
            attach()
            nud.HandleCreated.Add(fun _ -> attach())
            nud.HandleDestroyed.Add(fun _ -> try this.ReleaseHandle() with _ -> ())
        override this.WndProc(m: byref<Message>) =
            if m.Msg = WM_NCPAINT then
                paintBorder()
                m.Result <- IntPtr.Zero
            else
                base.WndProc(&m)
                // Also after an ordinary paint: a field only a border wide
                // outside its client area is not always asked to paint that
                // border again, and the system's light line was left showing.
                if m.Msg = WM_PAINT then paintBorder()

    // A text box: the system's dark edit theme draws its border a lighter grey
    // than everything around it, and draws it again - in another grey - when
    // the mouse is over the box or the caret is in it. The box is left without
    // a border of its own and the frame is drawn by whatever holds it: a
    // parent repaints on its own account, never because its child took focus,
    // so the line never flickers.
    let private framedBoxes = Runtime.CompilerServices.ConditionalWeakTable<Control, obj>()

    let private drawFrameAround (parent: Control) (g: Graphics) =
        use pen = new Pen(darkBorder)
        for child in parent.Controls do
            match child with
            | :? TextBoxBase as box when (match framedBoxes.TryGetValue(box) with | true, _ -> true | _ -> false) ->
                if box.Visible then
                    g.DrawRectangle(pen, Rectangle(box.Left - 1, box.Top - 1, box.Width + 1, box.Height + 1))
            | _ -> ()

    let private frameTextBox (box: TextBoxBase) =
        match framedBoxes.TryGetValue(box) with
        | true, _ -> ()
        | _ ->
            framedBoxes.Add(box, obj())
            box.BorderStyle <- BorderStyle.None
            let parent = box.Parent
            if parent <> null then
                match framedBoxes.TryGetValue(parent) with
                | true, _ -> ()
                | _ ->
                    framedBoxes.Add(parent, obj())
                    parent.Paint.Add(fun e -> drawFrameAround parent e.Graphics)
                // A box that moves takes its frame with it: the parent has to
                // paint the place it left as well as the one it went to.
                box.LocationChanged.Add(fun _ -> parent.Invalidate())
                box.SizeChanged.Add(fun _ -> parent.Invalidate())
                box.VisibleChanged.Add(fun _ -> parent.Invalidate())

    // NumericUpDown: the spin button child window paints its own up/down
    // arrows via the system theme. We subclass that child to overpaint in
    // dark colors. Find it via NumericUpDown.Controls (spin buttons are
    // exposed as a child Control of type System.Windows.Forms.UpDownBase+UpDownButtons).
    type private DarkUpDownButtonsSubclass(spinControl: Control) as this =
        inherit NativeWindow()
        let WM_PAINT = 0x000F
        let attach() =
            try if spinControl.IsHandleCreated && this.Handle = IntPtr.Zero then this.AssignHandle(spinControl.Handle)
            with _ -> ()
        do
            attach()
            spinControl.HandleCreated.Add(fun _ -> attach())
            spinControl.HandleDestroyed.Add(fun _ -> try this.ReleaseHandle() with _ -> ())
        override this.WndProc(m: byref<Message>) =
            base.WndProc(&m)
            if m.Msg = WM_PAINT || m.Msg = 0x0318 (* WM_PRINTCLIENT *) then
                try
                    use g =
                        if m.Msg = WM_PAINT then Graphics.FromHwnd(spinControl.Handle)
                        else Graphics.FromHdc(m.WParam)
                    let r = spinControl.ClientRectangle
                    use bg = new SolidBrush(darkPanel)
                    g.FillRectangle(bg, r)
                    let half = r.Height / 2
                    let upRect = Rectangle(r.X, r.Y, r.Width, half)
                    let downRect = Rectangle(r.X, r.Y + half, r.Width, half)
                    use sep = new Pen(darkBorder)
                    g.DrawLine(sep, r.Left, r.Y + half, r.Right, r.Y + half)
                    g.DrawLine(sep, r.Left, r.Top, r.Left, r.Bottom)
                    // Pixel-aligned rows make the ink bounds symmetric about
                    // each button center at fractional scale factors too.
                    let arrow (rect: Rectangle) down =
                        let height = max 2 (SettingsDpi.pxFor spinControl 5)
                        let width = min (SettingsDpi.pxFor spinControl 4) ((rect.Width - 3) / 2)
                        let top = rect.Top + (rect.Height - height) / 2
                        let center = rect.Left + (rect.Width - 1) / 2
                        use brush = new SolidBrush(darkText)
                        for row in 0 .. height - 1 do
                            let step = if down then height - 1 - row else row
                            let halfWidth = width * step / (height - 1)
                            g.FillRectangle(brush, center - halfWidth, top + row, 2 * halfWidth + 1, 1)
                    arrow upRect false
                    arrow downRect true
                with _ -> ()

    // Walk a control tree and attach the ComboBox / NumericUpDown subclasses.
    let rec attachDarkSpinnerAndArrowSubclassesRecursive (control: Control) =
        try
            match control with
            | :? ComboBox as cmb -> DarkComboBoxSubclass(cmb) |> ignore
            | :? NumericUpDown as nud ->
                // Outer-frame subclass: stable 1-px grey border that doesn't
                // disappear on focus state transitions.
                DarkNumericUpDownFrameSubclass(nud) |> ignore
                // NumericUpDown's child controls include the editing TextBox
                // and a spin-buttons control. Subclass anything that isn't
                // the textbox.
                for child in nud.Controls do
                    if not (child :? TextBox) then
                        DarkUpDownButtonsSubclass(child) |> ignore
            | :? TextBoxBase as box when not (box.Parent :? NumericUpDown) ->
                frameTextBox box
            | _ -> ()
        with _ -> ()
        for child in control.Controls do
            attachDarkSpinnerAndArrowSubclassesRecursive(child)

    // Custom ProfessionalColorTable that returns dark tones so any
    // ContextMenuStrip wearing ToolStripProfessionalRenderer renders dark.
    type private DarkColorTable() =
        inherit ProfessionalColorTable()
        override _.MenuItemSelected = darkAccent
        override _.MenuItemSelectedGradientBegin = darkAccent
        override _.MenuItemSelectedGradientEnd = darkAccent
        override _.MenuItemBorder = darkAccent
        override _.MenuBorder = darkBorder
        override _.MenuStripGradientBegin = darkPanel
        override _.MenuStripGradientEnd = darkPanel
        override _.ToolStripDropDownBackground = darkPanel
        override _.ImageMarginGradientBegin = darkPanel
        override _.ImageMarginGradientMiddle = darkPanel
        override _.ImageMarginGradientEnd = darkPanel
        override _.SeparatorDark = darkBorder
        override _.SeparatorLight = darkBorder
        override _.ToolStripBorder = darkBorder
        override _.ToolStripGradientBegin = darkPanel
        override _.ToolStripGradientMiddle = darkPanel
        override _.ToolStripGradientEnd = darkPanel
        override _.ButtonSelectedGradientBegin = darkAccent
        override _.ButtonSelectedGradientMiddle = darkAccent
        override _.ButtonSelectedGradientEnd = darkAccent
        override _.ButtonSelectedBorder = darkAccent
        override _.ButtonPressedGradientBegin = darkAccent
        override _.ButtonPressedGradientMiddle = darkAccent
        override _.ButtonPressedGradientEnd = darkAccent
        override _.ButtonPressedBorder = darkAccent
        override _.MenuItemPressedGradientBegin = darkAccent
        override _.MenuItemPressedGradientEnd = darkAccent

    let private darkRenderer =
        { new ToolStripProfessionalRenderer(DarkColorTable()) with
            override this.OnRenderArrow(e: ToolStripArrowRenderEventArgs) =
                e.ArrowColor <- darkText
                base.OnRenderArrow(e) }

    // Toolbar drop-downs use the same palette as their popup menus.
    let attachDarkToolStripTheme (strip: ToolStrip) =
        strip.Renderer <- darkRenderer
        strip.BackColor <- darkPanel
        strip.ForeColor <- darkText

    let attachDarkContextMenuStripTheme (cms: ContextMenuStrip) =
        cms.Renderer <- darkRenderer
        cms.BackColor <- darkPanel
        cms.ForeColor <- darkText
        for item in cms.Items do
            try
                item.BackColor <- darkPanel
                item.ForeColor <- darkText
            with _ -> ()

    // Walk the entire form tree finding ContextMenuStrip instances. They live
    // off the Control.ContextMenuStrip property AND off DropdownButton's menu
    // (a custom class — not directly on the visual tree). For the latter we
    // catch any ToolStripDropDown known to the WinForms message loop.
    let rec attachDarkContextMenuStripsRecursive (control: Control) =
        try
            if not (isNull control.ContextMenuStrip) then
                attachDarkContextMenuStripTheme control.ContextMenuStrip
        with _ -> ()
        for child in control.Controls do
            attachDarkContextMenuStripsRecursive(child)

    // StatusBar owner-draw — the legacy StatusBar panels paint with system
    // raised borders and can leak system colors. Switching each panel to
    // OwnerDraw and rendering ourselves guarantees a dark surface with light
    // text regardless of system theme.
    let attachDarkStatusBarOwnerDraw (sb: StatusBar) =
        for panel in sb.Panels do
            try panel.Style <- StatusBarPanelStyle.OwnerDraw with _ -> ()
        sb.DrawItem.Add(fun e ->
            let g = e.Graphics
            use brush = new SolidBrush(darkSurface)
            g.FillRectangle(brush, e.Bounds)
            let panel = e.Panel
            if not (String.IsNullOrEmpty(panel.Text)) then
                use textBrush = new SolidBrush(darkText)
                use format = new StringFormat()
                format.LineAlignment <- StringAlignment.Center
                format.Trimming <- StringTrimming.EllipsisCharacter
                let r = RectangleF(float32 (e.Bounds.X + 2), float32 e.Bounds.Y, float32 (e.Bounds.Width - 4), float32 e.Bounds.Height)
                g.DrawString(panel.Text, sb.Font, textBrush, r, format))

    let rec attachDarkStatusBarOwnerDrawRecursive (control: Control) =
        match control with
        | :? StatusBar as sb -> attachDarkStatusBarOwnerDraw sb
        | _ -> ()
        for child in control.Controls do
            attachDarkStatusBarOwnerDrawRecursive(child)

    // Phase-1 entry point: only sets BackColor / ForeColor on the form and
    // recursively on every child control. No handle-dependent operations
    // (SetWindowTheme, NativeWindow subclass attachments, etc.) so this can
    // be safely invoked BEFORE form.Show(), eliminating the brief light->
    // dark flicker the user otherwise sees on dialog open.
    let applyDarkColorsBeforeShow (form: Form) =
        form.BackColor <- darkSurface
        form.ForeColor <- darkText
        for child in form.Controls do
            applyDarkColorsToControl(child)

    // Branch-15 entry point: identical pipeline to branch 13 but expects
    // applyDarkColorsBeforeShow to have already run during DesktopManagerForm
    // construction so the form is born dark and there's no light->dark
    // flicker visible to the user.
    let applyDarkThemeBranch15ToForm (form: Form) (enabled: bool) =
        if enabled then
            setPreferredAppModeForceDark()
            useImmersiveDarkMode form.Handle true |> ignore
            // Re-apply colors here (in addition to the pre-show pass) in case
            // any control was created lazily after the early call.
            form.BackColor <- darkSurface
            form.ForeColor <- darkText
            for child in form.Controls do
                applyDarkColorsToControl(child)
                attachDarkOwnerDrawHandlers(child)
            for child in form.Controls do
                applyDarkNativeThemeToControl(child)
            for child in form.Controls do
                applyDarkExtraTreatments(child)
            for child in form.Controls do
                attachDarkBackgroundSubclassRecursive(child)
            for child in form.Controls do
                attachDarkTreeViewAdvOverlayRecursive(child)
            for child in form.Controls do
                attachDarkSpinnerAndArrowSubclassesRecursive(child)
            for child in form.Controls do
                attachDarkContextMenuStripsRecursive(child)
            for child in form.Controls do
                attachDarkStatusBarOwnerDrawRecursive(child)
            for child in form.Controls do
                invalidateTreeViewAdvs(child)
            form.Invalidate(true)

    /// Apply the complete dark pipeline only to a settings page created after
    /// the form was shown. Existing pages keep their handlers and subclasses.
    let applyDarkThemeToAddedControl (control: Control) =
        applyDarkColorsToControl(control)
        attachDarkOwnerDrawHandlers(control)
        applyDarkNativeThemeToControl(control)
        applyDarkExtraTreatments(control)
        attachDarkBackgroundSubclassRecursive(control)
        attachDarkTreeViewAdvOverlayRecursive(control)
        attachDarkSpinnerAndArrowSubclassesRecursive(control)
        attachDarkContextMenuStripsRecursive(control)
        attachDarkStatusBarOwnerDrawRecursive(control)
        invalidateTreeViewAdvs(control)

// A NodeCheckBox subclass that paints itself in our dark palette so the
// Programs-tab Tabs / AutoGrouping / Category columns match the standard
// CheckBox dark style instead of the system-themed white square.
type DarkNodeCheckBox() =
    inherit Aga.Controls.Tree.NodeControls.NodeCheckBox()

    override this.MeasureSize(_node: Aga.Controls.Tree.TreeNodeAdv, _context: Aga.Controls.Tree.DrawContext) =
        let size = SettingsDpi.checkBoxSizeFor this.Parent
        System.Drawing.Size(size, size)

    override this.Draw(node: Aga.Controls.Tree.TreeNodeAdv, context: Aga.Controls.Tree.DrawContext) =
        let bounds = this.GetBounds(node, context)
        let state = this.GetCheckState(node)
        let g = context.Graphics
        let imgSize = SettingsDpi.checkBoxSizeFor this.Parent
        // Every offset below was drawn for a 13-px box; carry them across at
        // the same ratio so the tick keeps its proportions.
        let unit = float imgSize / float Aga.Controls.Tree.NodeControls.NodeCheckBox.ImageSize
        let at (v: int) = int (System.Math.Round(float v * unit, System.MidpointRounding.AwayFromZero))
        let rect = System.Drawing.Rectangle(bounds.X, bounds.Y, imgSize, imgSize)
        // Box background — slightly lighter grey when checked, near-black
        // otherwise. Matches the user's preferred "grey box with a check"
        // look for NodeCheckBox in the Programs tab columns rather than the
        // accent-blue checked state used by colored selection highlights.
        let bgColor =
            if state = System.Windows.Forms.CheckState.Checked then DarkMode.darkPanel
            else System.Drawing.Color.FromArgb(50, 50, 50)
        use bg = new System.Drawing.SolidBrush(bgColor)
        g.FillRectangle(bg, rect)
        // Grey border — same tone as the standard CheckBox chrome.
        use border = new System.Drawing.Pen(System.Drawing.Color.FromArgb(120, 120, 120))
        g.DrawRectangle(border, rect)
        // Check / indeterminate glyph in light text color.
        match state with
        | System.Windows.Forms.CheckState.Checked ->
            use checkPen = new System.Drawing.Pen(DarkMode.darkText, 2.0f * float32 unit)
            checkPen.StartCap <- System.Drawing.Drawing2D.LineCap.Round
            checkPen.EndCap <- System.Drawing.Drawing2D.LineCap.Round
            g.DrawLines(checkPen, [|
                System.Drawing.Point(rect.X + at 3, rect.Y + at 6)
                System.Drawing.Point(rect.X + at 5, rect.Y + at 9)
                System.Drawing.Point(rect.X + at 10, rect.Y + at 3)
            |])
        | System.Windows.Forms.CheckState.Indeterminate ->
            use fillBrush = new System.Drawing.SolidBrush(DarkMode.darkText)
            g.FillRectangle(fillBrush,
                System.Drawing.Rectangle(rect.X + at 3, rect.Y + at 5, rect.Width - (at 3) * 2, max 1 (at 3)))
        | _ -> ()

// The light-mode counterpart. Aga's stock NodeCheckBox hands the const 13-px
// ImageSize straight to the visual-style renderer, so without this the tree
// check boxes would stay 13 px however tall the scaled rows get - the one
// place in the dialog where the dark and light paths would have disagreed.
// DrawBackground stretches the theme part to whatever rectangle it is given,
// so drawing the same element into a scaled rectangle is all that is needed.
//
// At 100% the size is unchanged and Draw defers to the base class, so an
// unscaled monitor goes through exactly the code path it always did.
type ScaledNodeCheckBox() =
    inherit Aga.Controls.Tree.NodeControls.NodeCheckBox()

    override this.MeasureSize(_node: Aga.Controls.Tree.TreeNodeAdv, _context: Aga.Controls.Tree.DrawContext) =
        let size = SettingsDpi.checkBoxSizeFor this.Parent
        System.Drawing.Size(size, size)

    override this.Draw(node: Aga.Controls.Tree.TreeNodeAdv, context: Aga.Controls.Tree.DrawContext) =
        let size = SettingsDpi.checkBoxSizeFor this.Parent
        if size = Aga.Controls.Tree.NodeControls.NodeCheckBox.ImageSize
           || not System.Windows.Forms.Application.RenderWithVisualStyles then
            base.Draw(node, context)
        else
            let bounds = this.GetBounds(node, context)
            let element =
                match this.GetCheckState(node) with
                | System.Windows.Forms.CheckState.Indeterminate ->
                    System.Windows.Forms.VisualStyles.VisualStyleElement.Button.CheckBox.MixedNormal
                | System.Windows.Forms.CheckState.Checked ->
                    System.Windows.Forms.VisualStyles.VisualStyleElement.Button.CheckBox.CheckedNormal
                | _ ->
                    System.Windows.Forms.VisualStyles.VisualStyleElement.Button.CheckBox.UncheckedNormal
            ScaledChoiceGlyph.draw context.Graphics
                (System.Drawing.Rectangle(bounds.X, bounds.Y, size, size)) false element.State

module DarkModeFactory =
    /// Create a NodeCheckBox - DarkNodeCheckBox if dark mode is on, the
    /// DPI-scaling light variant otherwise. Both follow the settings scale;
    /// both are identical to the stock control at 100%.
    let makeNodeCheckBox () : Aga.Controls.Tree.NodeControls.NodeCheckBox =
        if DarkMode.darkModeEnabled then
            DarkNodeCheckBox() :> Aga.Controls.Tree.NodeControls.NodeCheckBox
        else
            ScaledNodeCheckBox() :> Aga.Controls.Tree.NodeControls.NodeCheckBox

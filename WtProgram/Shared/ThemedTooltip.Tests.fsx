// Run with .NET Framework FSI against the isolated verification output.
#r "System.Drawing"
#r "System.Windows.Forms"
#r "Aga.Controls.dll"
#r "Win32.dll"
#r "WindowTabs.exe"
#load "ThemedTooltip.fs"
open System
open System.Drawing
open System.Drawing.Text
open System.Reflection
open System.Windows.Forms
open Bemo

let check name condition = if not condition then failwith name
let invoke name (tooltip: ToolTip) args =
    typeof<ToolTip>.GetMethod(name, BindingFlags.Instance ||| BindingFlags.NonPublic).Invoke(tooltip, [| args |]) |> ignore

let render (tooltip: ToolTip) (control: Control) (text: string) scale (colors: Color * Color * Color) =
    let background, foreground, border = colors
    use bitmap = new Bitmap(600, 240)
    bitmap.SetResolution(float32 (96.0 * scale), float32 (96.0 * scale))
    use graphics = Graphics.FromImage(bitmap)
    graphics.TextRenderingHint <- TextRenderingHint.SingleBitPerPixelGridFit
    let bounds = Rectangle(0, 0, bitmap.Width, bitmap.Height)
    let args = DrawToolTipEventArgs(graphics, control, control, bounds, text, Color.Magenta, Color.Magenta, control.Font)
    invoke "OnDraw" tooltip args
    check "background matches tabs" (bitmap.GetPixel(2, 2).ToArgb() = background.ToArgb())
    check "border matches palette" (bitmap.GetPixel(0, 0).ToArgb() = border.ToArgb())
    let hasInk y0 y1 =
        seq { for y in y0 .. y1 do
                  for x in 1 .. bitmap.Width - 2 do
                      yield bitmap.GetPixel(x, y).ToArgb() = foreground.ToArgb() }
        |> Seq.exists id
    check "foreground matches palette" (hasInk 1 (bitmap.Height - 2))
    if text.Contains("\n") then
        check "second line rendered" (hasInk (int (control.Font.GetHeight(graphics)) + ThemedTooltip.padding scale) (bitmap.Height - 2))
    let single = ThemedTooltip.measure graphics control.Font "value-1" scale bitmap.Size
    let multiple = ThemedTooltip.measure graphics control.Font text scale bitmap.Size
    check "multiline measured" (not (text.Contains("\n")) || multiple.Height > single.Height)

// Hidden ToolStrip items suppress native mouse notifications; invoke the registered handlers.
type TestButton() =
    inherit ToolStripButton("value-1")
    override _.CanRaiseEvents = true
    member this.Raise(name: string) =
        let key = typeof<ToolStripItem>.GetFields(BindingFlags.Static ||| BindingFlags.NonPublic) |> Array.find (fun f -> f.Name.ToLowerInvariant().Contains(name))
        let handler = this.Events.[key.GetValue(null)] :?> EventHandler
        handler.Invoke(this, EventArgs.Empty)

let run () =
    use control = new Label()
    use tooltip = ThemedTooltip.createForTabs ()
    use defaults = new ToolTip()
    check "initial delay retained" (tooltip.InitialDelay = defaults.InitialDelay)
    check "display duration retained" (tooltip.AutoPopDelay = defaults.AutoPopDelay)
    check "reshow delay retained" (tooltip.ReshowDelay = defaults.ReshowDelay)
    let originalTheme = DarkMode.darkModeEnabled
    try
        for dark in [false; true; false] do
            DarkMode.darkModeEnabled <- dark
            for scale in [1.0; 1.5; 2.0] do
                use font = new Font(FontFamily.GenericSansSerif, float32 (12.0 * scale), GraphicsUnit.Pixel)
                control.Font <- font
                render tooltip control "value-1\nvalue-2" scale
                    (TooltipColors.darkBackground, TooltipColors.darkForeground, TooltipColors.darkBackground)
        control.Font <- SystemFonts.DefaultFont
        tooltip.SetToolTip(control, "value-1\nvalue-2")
        let popup = PopupEventArgs(control, control, false, Size(1, 1))
        invoke "OnPopup" tooltip popup
        check "popup measures content" (popup.ToolTipSize.Width > 1 && popup.ToolTipSize.Height > 1)
    finally
        DarkMode.darkModeEnabled <- originalTheme

    let mutable dark = false
    use themed = ThemedTooltip.create (fun () -> TooltipColors.forTheme dark) (fun _ -> 1.0)
    for next in [false; true; false] do
        dark <- next
        render themed control "value-1" 1.0 (TooltipColors.forTheme dark)
    printfn "PASS tooltip palette, theme changes, multiline and DPI checks"

    use strip = new ToolStrip()
    strip.Size <- Size(400, 30)
    use button = new TestButton()
    strip.Items.Add(button) |> ignore
    strip.PerformLayout()
    use stripTooltip = ThemedTooltip.attachToToolStrip strip
    check "native toolbar tooltip replaced" (not strip.ShowItemToolTips)
    button.Raise("mouseenter")
    check "toolbar text retained" (stripTooltip.GetToolTip(strip) = button.ToolTipText)
    button.Raise("mouseleave")
    check "toolbar tooltip cleared" (stripTooltip.GetToolTip(strip) = "")
    use added = new TestButton()
    added.Text <- "value-2"
    strip.Items.Add(added) |> ignore
    added.Raise("mouseenter")
    check "new toolbar item attached" (stripTooltip.GetToolTip(strip) = added.ToolTipText)
    added.Raise("mouseleave")
    let mutable disposed = false
    stripTooltip.Disposed.Add(fun _ -> disposed <- true)
    strip.Dispose()
    check "toolbar tooltip disposed" disposed
    printfn "PASS toolbar tooltip checks"

run ()




#r "System.Drawing"
#r "System.Windows.Forms"
#r "Newtonsoft.Json.dll"
#r "FSharp.PowerPack.dll"
#r "Aga.Controls.dll"
#r "Win32.dll"
#r "WindowTabs.exe"
open System
open System.Drawing
open System.Windows.Forms
open System.Reflection
open Bemo

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let result = Rectangle(-1700,48,720,630)
let calls = ResizeArray<int * string * int option>()
let calculate display direction percent =
    calls.Add(display,direction,percent)
    result
for mode in SnapPanelLayout.modes do
    for display in [0;1] do
        for region,_ in SnapPanelLayout.cellsForMode (Rectangle(0,0,320,240)) mode do
            calls.Clear()
            check "screen preview returns the shared destination unchanged" (Some result)
                (SnapPanel.previewForHover calculate mode (Some(display,region)))
            let direction,percent = SnapPanelLayout.actionForMode mode region
            check "screen and miniature previews use the click action and target display"
                [(display,direction,percent)] (Seq.toList calls)
            if mode = SnapPanelLayout.Move then
                check "move preview never resizes by percentage" None percent
                check "move preview uses a position action" true (SnapPanelLayout.pureMovePosition direction).IsSome
calls.Clear()
check "leaving a place button clears the destination" None
    (SnapPanel.previewForHover calculate SnapPanelLayout.Move None)
check "no geometry request outside a place button" 0 calls.Count
for invalid in [Rectangle.Empty;Rectangle(20,30,0,40);Rectangle(20,30,40,-1)] do
    check "invalid geometry is not displayed" None
        (SnapPanel.previewForHover (fun _ _ _ -> invalid) (SnapPanelLayout.Snap None) (Some(0,3)))

// Inspect the existing overlay's safety policy without creating or showing its HWND.
type PreviewProbe() =
    inherit SnapPreview()
    member this.Styles = this.CreateParams.ExStyle
    member this.NoActivation = this.ShowWithoutActivation
    member this.Dispatch(message) =
        let mutable msg = Message.Create(IntPtr.Zero,message,IntPtr.Zero,IntPtr.Zero)
        this.WndProc(&msg)
        msg.Result
using (new PreviewProbe()) (fun probe ->
    let required = 0x08000000 ||| 0x80 ||| 0x20 ||| 0x8 ||| 0x80000
    check "existing overlay retains no-activate and layered click-through styles" required (probe.Styles &&& required)
    check "existing overlay never activates on show" true probe.NoActivation
    check "mouse activation is rejected" (IntPtr(3)) (probe.Dispatch(0x21))
    check "overlay hit testing passes through" (IntPtr(-1)) (probe.Dispatch(0x84))
    probe.HideImmediately()
    check "safety checks never create an overlay window" false probe.IsHandleCreated)

// Exercise real panel events offscreen. Shown never runs, so no hooks are installed.
let screens = [|IntPtr(1),Rectangle(-1920,0,1920,1080);IntPtr(2),Rectangle(0,0,1920,1080)|]
let work = Rectangle(0,0,1920,1080)
let target () = Some ({ Window=IntPtr(3); Display=1; Bounds=Rectangle(120,100,800,600);
                       Restored=Rectangle(120,100,800,600); Minimized=false; Maximized=false } : SnapPanel.TargetState)
let mouseUp = typeof<Control>.GetMethod("OnMouseUp",BindingFlags.Instance ||| BindingFlags.NonPublic)
let mouseLeave = typeof<Control>.GetMethod("OnMouseLeave",BindingFlags.Instance ||| BindingFlags.NonPublic)
let center (r: Rectangle) = Point(r.X+r.Width/2,r.Y+r.Height/2)
for index,mode in SnapPanelLayout.modes |> Array.indexed do
    let mutable disposed = false
    let mutable requests = []
    let mutable previewCalls = 0
    let preview _ _ _ = previewCalls <- previewCalls+1; result
    let source () = failwith "A hidden panel must not request an on-screen animation source"
    use panel = SnapPanel.create target screens (SnapPanelLayout.Cursor(Point(100,100))) (fun _ _ -> false)
                    work 1.0 false id preview source (fun display direction percent ->
                        check "panel resources are disposed before placement" true disposed
                        requests <- (display,direction,percent)::requests)
    panel.Disposed.Add(fun _ -> disposed <- true)
    let layout = SnapPanelLayout.panelWithLabelWidth (SnapPanel.measureModeLabels id) 1.0 work.Size (screens |> Array.map snd)
    let click (point: Point) = mouseUp.Invoke(panel,[|box (MouseEventArgs(MouseButtons.Left,1,point.X,point.Y,0))|]) |> ignore
    click (center layout.Buttons.[index])
    mouseLeave.Invoke(panel,[|box EventArgs.Empty|]) |> ignore
    check "mode changes and leave do not perform placement" [] requests
    let region,cell = SnapPanelLayout.cellsForMode layout.Displays.[0] mode |> Array.head
    click (center cell)
    let direction,percent = SnapPanelLayout.actionForMode mode region
    check "click applies the same mode and target display" [(0,direction,percent)] requests
    check "panel stayed hidden" false panel.Visible
    check "hidden panel never opens an on-screen preview" 0 previewCalls
    check "click disposed the panel" true panel.IsDisposed
printfn "SnapPanelPreview: PASS"

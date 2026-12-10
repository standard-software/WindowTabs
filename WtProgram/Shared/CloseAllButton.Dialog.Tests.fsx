// Run against the verification output with .NET Framework FSI.
// Construct dialogs offscreen without showing them or starting the application.
#r "System.Drawing"
#r "System.Windows.Forms"
#r "Newtonsoft.Json.dll"
#r "FSharp.PowerPack.dll"
#r "Aga.Controls.dll"
#r "Win32.dll"
#r "WindowTabs.exe"
open System.Drawing
open System.Windows.Forms
open Bemo
let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let area = Rectangle(-20000, -20000, 1200, 900)
let names = ["item-1"; "item-2"; "item-3"]
let edges = [TabEdges.Edge.Top; TabEdges.Edge.Left; TabEdges.Edge.Top]
let selected = [true;false;true]
let text key =
    match key with
    | "CloseAllButtonQuestion" | "CloseSelectedButtonStatement" -> "Close {0} tabs"
    | _ -> key
for dark in [false;true] do
    for scale in [1.0;1.5] do
        for initial in [None; Some selected; Some [false;false;false]] do
            use form = new CloseTabsDialog(names, area, area, scale, dark, text, edges, selected, ?initialChecks = initial)
            check "never visible" false form.Visible
            check "initial checks" (defaultArg initial [true;true;true]) form.CheckedItems
            let panel = form.Controls |> Seq.cast<Control> |> Seq.pick (function :? Panel as p -> Some p | _ -> None)
            let rows = panel.Controls |> Seq.cast<Control> |> Seq.choose (function :? CheckBox as row -> Some row | _ -> None) |> Seq.sortBy (fun row -> row.TabIndex) |> Seq.toArray
            check "row order" names (rows |> Array.map (fun row -> row.Text) |> Array.toList)
            let all = form.Controls |> Seq.cast<Control> |> Seq.pick (function :? CheckBox as row -> Some row | _ -> None)
            check "select-all state" (initial.IsNone) all.Checked
            rows.[1].Checked <- not rows.[1].Checked
            check "checks remain editable" (not (defaultArg initial [true;true;true]).[1]) form.CheckedItems.[1]
            check "stale targets excluded" [1] (CloseTabsSelection.targets [1;2;3] [true;false;true] (Set.ofList [1;2;4]))
printfn "PASS hidden close-all dialog checks"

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

check "new arrivals excluded" [1;3] (CloseTabsSelection.targets [1;2;3] [true;false;true] (Set.ofList [1;2;3;4]))
check "empty or merged group" [] (CloseTabsSelection.targets [1;2;3] [true;true;true] Set.empty)
for result in [DialogResult.OK; DialogResult.Cancel] do
    let form = new CloseTabsDialog(names, area, area, 1.0, false, text, edges, selected)
    check "Enter defaults to cancel" DialogResult.Cancel ((form.AcceptButton :?> Button).DialogResult)
    check "Escape cancels" DialogResult.Cancel ((form.CancelButton :?> Button).DialogResult)
    let button = form.Controls |> Seq.cast<Control> |> Seq.pick (function :? Button as b when b.DialogResult = result -> Some b | _ -> None)
    form.Handle |> ignore
    let mutable completed = 0
    form.FormClosed.Add(fun _ -> completed <- completed + 1)
    // Invoke the click handler without showing the form or changing focus.
    typeof<Button>.GetMethod("OnClick", System.Reflection.BindingFlags.Instance ||| System.Reflection.BindingFlags.NonPublic).Invoke(button, [|box System.EventArgs.Empty|]) |> ignore
    check "button completion recorded" true form.ClosedByButton
    check "button result" result form.DialogResult
    check "modeless click closes" true form.IsDisposed
    check "completion fires once" 1 completed
    form.Dispose()
    check "never shown" false form.Visible
printfn "PASS hidden modeless completion checks"

// Exercise the same scaling calls as settings without constructing its services.
// OnShown is invoked directly; no form is ever made visible.
let shown (form: Form) =
    typeof<DpiAwareDialog>.GetMethod("OnShown", System.Reflection.BindingFlags.Instance ||| System.Reflection.BindingFlags.Public ||| System.Reflection.BindingFlags.NonPublic).Invoke(form, [|box System.EventArgs.Empty|]) |> ignore
let orders = [[0;1;2]; [0;2;1]; [1;0;2]; [1;2;0]; [2;0;1]; [2;1;0]]
let originalScale = SettingsDpi.current()
try
    for order in orders do
        for settingsFirst in [false; true] do
            SettingsDpi.setCurrent 1.0
            use settings = new Form()
            let settingsScale = ref 1.0
            let moveSettings target =
                SettingsDpi.applyScale settings settingsScale.Value target
                settingsScale.Value <- target
                SettingsDpi.reassertAfterShow settings
            if settingsFirst then moveSettings 1.5
            let forms = [|for scale in [1.0;1.25;2.0] ->
                            let form = new CloseTabsDialog(names, area, area, scale, false, text, edges, selected)
                            check "construction preserves settings scale" settingsScale.Value (SettingsDpi.current())
                            form.Handle |> ignore
                            shown form
                            check "shown preserves settings scale" settingsScale.Value (SettingsDpi.current())
                            form|]
            try
                moveSettings 1.75
                for form in forms do
                    form.ApplyDpi(2.25, area)
                    shown form
                    check "group monitor change preserves settings scale" 1.75 (SettingsDpi.current())
                    check "DPI test stays hidden" false form.Visible
                for index in order do
                    forms.[index].CancelWithoutFocus()
                    check "automatic cancel has no user focus request" false forms.[index].ClosedByButton
                    check "arbitrary close order preserves settings scale" settingsScale.Value (SettingsDpi.current())
                    check "automatic cancel disposes" true forms.[index].IsDisposed
                    moveSettings (settingsScale.Value + 0.25)
            finally
                for form in forms do form.Dispose()
    // The original modal path still publishes and restores its saved scale.
    SettingsDpi.setCurrent 1.5
    use modal = new DpiAwareDialog()
    modal.InitializeDpi(2.0)
    modal.Handle |> ignore
    shown modal
    check "modal still publishes settings scale" 2.0 (SettingsDpi.current())
    modal.Close()
    check "modal still restores settings scale" 1.5 (SettingsDpi.current())
finally SettingsDpi.setCurrent originalScale
printfn "PASS hidden settings DPI coexistence and every group close order"

// Paint metrics belong to the containing independent form, not the settings UI.
let savedPaintScale = SettingsDpi.current()
try
    SettingsDpi.setCurrent 1.0
    use first = new CloseTabsDialog(names, area, area, 1.5, true, text, edges, selected)
    use second = new CloseTabsDialog(names, area, area, 2.0, true, text, edges, selected)
    let rec descendants (control: Control) = seq {
        yield control
        for child in control.Controls do yield! descendants child }
    let checkMetrics expected (form: CloseTabsDialog) =
        let controls = descendants form |> Seq.toList
        for control in controls do
            check "nested controls inherit owning scale" expected (SettingsDpi.forControl control)
        for row in controls |> List.choose (function :? CheckBox as c -> Some c | _ -> None) do
            // Repeated theme application must also use the local scale.
            SettingsDpi.applyGlyphPadding row
            check "checkbox glyph size" (Dpi.px expected 13) (SettingsCheckBoxLayout.glyph row).Width
            check "checkbox caption offset" (Dpi.px expected 13 + Dpi.px expected 4) (SettingsCheckBoxLayout.darkCaptionArea row).X
        let combo = controls |> List.pick (function :? ComboBox as c -> Some c | _ -> None)
        check "combo arrow offsets" (Dpi.px expected 4, Dpi.px expected 2, Dpi.px expected 3) (DarkMode.darkArrowOffsets combo)
        use bitmap = new Bitmap(160, 40)
        use graphics = Graphics.FromImage(bitmap)
        DarkMode.drawDarkComboBox combo graphics (Rectangle(0, 0, 160, 40))
        check "paint remains hidden" false form.Visible
    for shared in [1.0; 1.25; 2.5] do
        SettingsDpi.setCurrent shared
        checkMetrics 1.5 first
        checkMetrics 2.0 second
        check "painting leaves shared settings scale alone" shared (SettingsDpi.current())
    first.ApplyDpi(1.75, area)
    checkMetrics 1.75 first
    checkMetrics 2.0 second
    use nested = new Panel()
    use radio = new RadioButton()
    nested.Controls.Add(radio)
    first.Controls.Add(nested)
    SettingsDpi.applyGlyphPadding radio
    check "radio padding uses containing form" (Dpi.px 1.75 13 - 13) radio.Padding.Left
    second.Controls.Add(nested)
    SettingsDpi.applyGlyphPadding radio
    check "reparented radio uses new form" (Dpi.px 2.0 13 - 13) radio.Padding.Left
    first.CancelWithoutFocus()
    checkMetrics 2.0 second
    check "closing first leaves shared scale alone" 2.5 (SettingsDpi.current())
    use settings = new Form()
    use settingsCheck = new CheckBox()
    settings.Controls.Add(settingsCheck)
    use modal = new DpiAwareDialog()
    modal.InitializeDpi(1.5)
    use modalCheck = new CheckBox()
    modal.Controls.Add(modalCheck)
    use detached = new CheckBox()
    for shared in [1.0; 2.0] do
        SettingsDpi.setCurrent shared
        for control in [settingsCheck; modalCheck; detached] do
            check "settings modal and detached fallback unchanged" shared (SettingsDpi.forControl control)
            SettingsDpi.applyGlyphPadding control
            check "fallback caption offset unchanged" (Dpi.px shared 13 + Dpi.px shared 4) (SettingsCheckBoxLayout.darkCaptionArea control).X
finally SettingsDpi.setCurrent savedPaintScale
printfn "PASS independent paint metrics, monitor moves, reparenting and shared fallback"

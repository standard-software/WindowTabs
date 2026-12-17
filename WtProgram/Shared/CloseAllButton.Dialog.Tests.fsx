// Run against the verification output with .NET Framework FSI.
// Most checks construct hidden panels; dismissal smoke checks briefly show a small panel.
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
            check "borderless panel" FormBorderStyle.None form.FormBorderStyle
            let cancel = form.CancelButton :?> Button
            let ok = form.Controls |> Seq.cast<Control> |> Seq.pick (function :? Button as b when b.DialogResult = DialogResult.OK -> Some b | _ -> None)
            check "buttons align right" (form.Controls |> Seq.cast<Control> |> Seq.pick (function :? Panel as p -> Some p.Left | _ -> None)) (form.ClientSize.Width - cancel.Right)
            check "OK precedes cancel" true (ok.Right < cancel.Left)
            check "OK enabled only with targets" (form.CheckedItems |> List.exists id) ok.Enabled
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

let work = Rectangle(0, 0, 1000, 800)
let size = Size(300, 200)
let place edge button = CloseTabsPanel.placement work size work (Some button) (Some edge)
for edge, normal, overflow, flipped in
    [ TabEdges.Edge.Top, Point(400,320), Point(520,320), Point(400,500)
      TabEdges.Edge.Bottom, Point(400,100), Point(520,100), Point(400,120)
      TabEdges.Edge.Left, Point(400,320), Point(520,320), Point(400,500)
      TabEdges.Edge.Right, Point(400,320), Point(520,320), Point(400,500) ] do
    let overflowButton = Rectangle(800,300,20,20)
    let flipButton =
        match edge with
        | TabEdges.Edge.Top -> Rectangle(400,700,20,20)
        | TabEdges.Edge.Bottom -> Rectangle(400,100,20,20)
        | TabEdges.Edge.Left -> Rectangle(400,700,20,20)
        | TabEdges.Edge.Right -> Rectangle(400,700,20,20)
    check "preferred side and alignment" normal (place edge (Rectangle(400,300,20,20)))
    check "overflow reverses alignment" overflow (place edge overflowButton)
    check "insufficient space flips side" flipped (place edge flipButton)
    check "center fallback" (Point(350,300)) (CloseTabsPanel.placement work size work None (Some edge))
    check "flip once then clamp" (Point(0,0)) (CloseTabsPanel.placement (Rectangle(0,0,200,100)) size work (Some(Rectangle(50,50,20,20))) (Some edge))
check "unknown edge uses top" (Point(400,320)) (CloseTabsPanel.placement work size work (Some(Rectangle(400,300,20,20))) None)
check "center without edge" (Point(350,300)) (CloseTabsPanel.placement work size work None None)
check "negative monitor" (Point(-300,-680)) (CloseTabsPanel.placement (Rectangle(-1000,-800,1000,800)) size work (Some(Rectangle(-300,-700,20,20))) (Some TabEdges.Edge.Top))
for edge, button, expected in
    [ TabEdges.Edge.Top, Rectangle(700,580,20,20), Point(700,600)
      TabEdges.Edge.Bottom, Rectangle(700,200,20,20), Point(700,0)
      TabEdges.Edge.Left, Rectangle(700,580,20,20), Point(700,600)
      TabEdges.Edge.Right, Rectangle(700,580,20,20), Point(700,600) ] do
    check "exact work edges do not flip" expected (place edge button)
// Replay MouseUp -> pre-activation -> closeAllClick, including synchronous Deactivate.
for panelOpen in [false; true] do
    let mutable openNow = panelOpen
    let activate = CloseTabsPanel.activateBeforeClick true true openNow
    if activate then openNow <- false // Synchronous Deactivate during activation.
    let action = CloseAllButtonPolicy.dialogAction openNow true true
    check "MouseUp toggle survives pre-activation" (if panelOpen then CloseAllButtonPolicy.CancelDialog else CloseAllButtonPolicy.OpenDialog) action
// Execute the production cancellation sequence with observable callbacks.
for confirm in [false;true] do
    let mutable openNow = true
    let calls = ResizeArray<string>()
    if CloseTabsPanel.activateBeforeClick true true openNow then
        failwith "An open panel must survive pre-activation"
    match CloseAllButtonPolicy.dialogAction openNow true confirm with
    | CloseAllButtonPolicy.CancelDialog ->
        CloseTabsPanel.cancelThenActivate
            (fun () -> calls.Add("cancel"); openNow <- false)
            (fun () ->
                check "panel closed before activation" false openNow
                calls.Add("activate"))
    | _ -> failwith "Repeated click must cancel"
    check "cancel precedes activation exactly once" ["cancel";"activate"] (List.ofSeq calls)
    check "toggle does not reopen panel" false openNow
check "right click activation unchanged" true (CloseTabsPanel.activateBeforeClick true false true)
check "other tools activate" true (CloseTabsPanel.activateBeforeClick false true true)
check "panel opening avoids late worker activation" false (CloseTabsPanel.useActivationWorker true true true)
check "immediate closing retains worker" true (CloseTabsPanel.useActivationWorker true true false)
let handle n = System.IntPtr(n: int)
let parent (hwnd: System.IntPtr) =
    match hwnd.ToInt32() with
    | 2 -> handle 1 // Child control.
    | 3 -> System.IntPtr.Zero // Detached ComboLBox; membership cannot identify it.
    | 4 -> handle 1 // Tooltip owned by form.
    | 5 -> handle 4 // Nested owned popup.
    | 8 -> handle 9 // Malformed owner cycle must terminate.
    | 9 -> handle 8
    | _ -> System.IntPtr.Zero
for n in [1;2;3;4;5;6;8;9] do
    let belongs = CloseTabsPanel.belongsToPanel parent (handle 1) (handle n)
    check "panel child and owned popup membership" (List.contains n [1;2;4;5]) belongs
    for left in [false;true] do
        for onButton in [false;true] do
            for droppedDown in [false;true] do
                check "dropdown and owned popups stay inside"
                    (not droppedDown && not (List.contains n [1;2;4;5]) && not (left && onButton))
                    (CloseTabsPanel.outsidePress droppedDown belongs left onButton)
let showSmall (form: Form) =
    let work = Screen.PrimaryScreen.WorkingArea
    form.Bounds <- Rectangle(work.Right - 160, work.Bottom - 100, 160, 100)
    form.Show()
    check "smoke shown" true form.Visible
do
    use form = new CloseTabsDialog(names, area, area, 1.0, false, text, edges, selected)
    showSmall form
    typeof<Form>.GetMethod("OnDeactivate", System.Reflection.BindingFlags.Instance ||| System.Reflection.BindingFlags.NonPublic).Invoke(form, [|box System.EventArgs.Empty|]) |> ignore
    check "deactivation closes even with cursor on opener" true form.IsDisposed
    check "outside click cancels" DialogResult.Cancel form.DialogResult
    check "outside click does not restore focus" false form.ClosedByButton
printfn "PASS panel placement, dismissal and toggle checks"

for key in [Keys.Enter; Keys.Escape] do
    use form = new CloseTabsDialog(names, area, area, 1.0, false, text, edges, selected)
    showSmall form
    typeof<Form>.GetMethod("ProcessDialogKey", System.Reflection.BindingFlags.Instance ||| System.Reflection.BindingFlags.NonPublic).Invoke(form, [|box key|]) |> ignore
    check "keyboard cancels" DialogResult.Cancel form.DialogResult
    check "keyboard closes" true form.IsDisposed
printfn "PASS brief Show/Close, Enter and Escape smoke checks"

// Escape policy is independent of focus, including normal and system key messages.
for down, up in [0x100, 0x101; 0x104, 0x105] do
    check "Escape press hides" CloseTabsPanel.Hide (CloseTabsPanel.escapeAction false true 0 down 0x1B)
    check "Escape repeat is swallowed while hidden" CloseTabsPanel.Swallow (CloseTabsPanel.escapeAction true false 0 down 0x1B)
    check "Escape release cancels while hidden" CloseTabsPanel.Cancel (CloseTabsPanel.escapeAction true false 0 up 0x1B)
    check "Escape release on visible panel cancels" CloseTabsPanel.Cancel (CloseTabsPanel.escapeAction false true 0 up 0x1B)
    check "closed panel passes Escape" CloseTabsPanel.Pass (CloseTabsPanel.escapeAction false false 0 down 0x1B)
    check "negative hook code passes" CloseTabsPanel.Pass (CloseTabsPanel.escapeAction true true -1 down 0x1B)
    check "other keys pass" CloseTabsPanel.Pass (CloseTabsPanel.escapeAction true true 0 down 0x41)
check "other messages pass" CloseTabsPanel.Pass (CloseTabsPanel.escapeAction true true 0 0x102 0x1B)
printfn "PASS Escape hook policy"

// Invoke the panel's actual callback with synthetic data, without sending global input.
let privateFields = System.Reflection.BindingFlags.Instance ||| System.Reflection.BindingFlags.NonPublic
let field name = typeof<CloseTabsDialog>.GetField(name, privateFields)
let hook name form = (field name).GetValue(form) :?> System.IntPtr
for down, up, unfocused in [0x100, 0x101, false; 0x100, 0x101, true; 0x104, 0x105, true] do
    use form = new CloseTabsDialog(names, area, area, 1.0, false, text, edges, selected)
    let mutable completed = 0
    let mutable hiding = 0
    form.FormClosed.Add(fun _ -> completed <- completed + 1)
    form.EscapeHiding.Add(fun () ->
        check "focus capture precedes hide" true form.Visible
        hiding <- hiding + 1)
    showSmall form
    Application.DoEvents()
    if unfocused then
        // Clear only this test thread's keyboard focus; do not activate another app.
        WinUserApi.SetFocus(System.IntPtr.Zero) |> ignore
        check "panel does not have focus" false form.ContainsFocus
    check "keyboard hook installed" true (hook "keyHook" form <> System.IntPtr.Zero)
    let callback = (field "keyProc").GetValue(form) :?> HOOKPROC
    let data = System.Runtime.InteropServices.Marshal.AllocHGlobal(24)
    try
        for offset in [0;4;8;12;16;20] do System.Runtime.InteropServices.Marshal.WriteInt32(data, offset, 0)
        System.Runtime.InteropServices.Marshal.WriteInt32(data, 0x1B)
        let send message = callback.Invoke(0, System.IntPtr(message: int), data)
        check "keydown consumed" 1 (send down)
        // A queued button click or focused dialog-key route cannot close early.
        for button in form.Controls |> Seq.cast<Control> |> Seq.choose (function :? Button as b -> Some b | _ -> None) do
            if button.DialogResult = DialogResult.OK || button.DialogResult = DialogResult.Cancel then
                typeof<Button>.GetMethod("OnClick", privateFields).Invoke(button, [|box System.EventArgs.Empty|]) |> ignore
        check "buttons cannot finish held Escape" 0 completed
        Application.DoEvents()
        check "hidden while Escape held" false form.Visible
        check "not disposed before release" false form.IsDisposed
        check "hidden hook retained" true (hook "keyHook" form <> System.IntPtr.Zero)
        check "repeat consumed" 1 (send down)
        check "keyup consumed" 1 (send up)
        Application.DoEvents()
        check "focus snapshot taken once" 1 hiding
        check "Escape completes once" 1 completed
        check "Escape result is cancellation" DialogResult.Cancel form.DialogResult
        check "Escape uses button focus policy" true form.ClosedByButton
        check "Escape disposes panel" true form.IsDisposed
        check "keyboard hook removed" System.IntPtr.Zero (hook "keyHook" form)
        check "mouse hook removed" System.IntPtr.Zero (hook "mouseHook" form)
    finally System.Runtime.InteropServices.Marshal.FreeHGlobal(data)
do
    use form = new CloseTabsDialog(names, area, area, 1.0, false, text, edges, selected)
    showSmall form
    Application.DoEvents()
    check "direct disposal starts with hook installed" true (hook "keyHook" form <> System.IntPtr.Zero)
    form.Dispose()
    check "direct disposal removes keyboard hook" System.IntPtr.Zero (hook "keyHook" form)
    check "direct disposal removes mouse hook" System.IntPtr.Zero (hook "mouseHook" form)
printfn "PASS Escape callback lifecycle and cleanup smoke checks"

// Synthetic elapsed durations exercise the same pure decision used by timer cleanup.
for delay in 0..3 do
    let quiet = CloseTabsPanel.escapeQuietPeriod delay
    let initialRepeat = int64 (250 * (delay + 1))
    check "fallback exceeds initial repeat delay" true (quiet > initialRepeat)
    check "initial repeat wait retains hook" false (CloseTabsPanel.escapeFallbackDue true delay 0L initialRepeat)
    check "old two-sample deadline retains hook" false (CloseTabsPanel.escapeFallbackDue true delay 0L 200L)
    let mutable lastDown = 0L
    for now in [initialRepeat .. 400L .. initialRepeat + 8000L] do
        check "continuous hold does not finish before repeat" false (CloseTabsPanel.escapeFallbackDue true delay lastDown now)
        check "continuous hold consumes repeat" CloseTabsPanel.Swallow (CloseTabsPanel.escapeAction true false 0 0x100 0x1B)
        lastDown <- now
        check "repeat renews hook retention" false (CloseTabsPanel.escapeFallbackDue true delay lastDown (now + quiet))
    check "keyup ends hold immediately" CloseTabsPanel.Cancel (CloseTabsPanel.escapeAction true false 0 0x101 0x1B)
    check "released hold needs no fallback" false (CloseTabsPanel.escapeFallbackDue false delay lastDown (lastDown + quiet + 1L))
    check "missing keyup waits at deadline" false (CloseTabsPanel.escapeFallbackDue true delay lastDown (lastDown + quiet))
    check "missing keyup ends after silence" true (CloseTabsPanel.escapeFallbackDue true delay lastDown (lastDown + quiet + 1L))
printfn "PASS Escape hold, repeat, keyup and quiet-period policy"
for directDispose in [false; true] do
    use form = new CloseTabsDialog(names, area, area, 1.0, false, text, edges, selected)
    let mutable completed = 0
    form.FormClosed.Add(fun _ -> completed <- completed + 1)
    showSmall form
    let callback = (field "keyProc").GetValue(form) :?> HOOKPROC
    let timer = (field "escapeTimer").GetValue(form) :?> Timer
    let data = System.Runtime.InteropServices.Marshal.AllocHGlobal(24)
    try
        System.Runtime.InteropServices.Marshal.WriteInt32(data, 0x1B)
        check "missing keyup keydown consumed" 1 (callback.Invoke(0, System.IntPtr(0x100), data))
        check "fallback timer starts on Escape" true timer.Enabled
        // Drive ticks explicitly to avoid depending on message-pump timing.
        timer.Stop()
        Application.DoEvents()
        check "missing keyup panel hidden" false form.Visible
        if directDispose then
            timer.Start()
            form.Dispose()
        else
            let tick() = typeof<Timer>.GetMethod("OnTick", privateFields).Invoke(timer, [|box System.EventArgs.Empty|]) |> ignore
            let quiet = CloseTabsPanel.escapeQuietPeriod SystemInformation.KeyboardDelay
            let lastDown() = (field "lastEscapeDownMs").GetValue(form) :?> int64
            let setLastDown value = (field "lastEscapeDownMs").SetValue(form, box (value: int64))
            // Use synthetic activity values; exact time boundaries are covered by pure checks.
            let future = System.Int64.MaxValue / 2L
            setLastDown future
            tick()
            check "early tick keeps panel alive" false form.IsDisposed
            check "early tick retains keyboard hook" true (hook "keyHook" form <> System.IntPtr.Zero)
            for _ in 1..20 do
                setLastDown future
                check "held repeat consumed" 1 (callback.Invoke(0, System.IntPtr(0x100), data))
                check "repeat records latest activity" true (lastDown() >= 0L && lastDown() < future)
                tick()
                check "repeats keep hidden panel alive" false form.IsDisposed
                check "repeats keep keyboard hook installed" true (hook "keyHook" form <> System.IntPtr.Zero)
            setLastDown future
            tick()
            check "recent activity keeps panel alive" false form.IsDisposed
            setLastDown (-quiet - 1L)
            timer.Start()
            tick()
            check "missing keyup closes panel" true form.IsDisposed
            check "missing keyup cancels once" 1 completed
            check "fallback result is cancellation" DialogResult.Cancel form.DialogResult
            check "fallback preserves Escape focus policy" true form.ClosedByButton
        check "fallback timer stopped after cleanup" false timer.Enabled
        check "fallback keyboard hook removed" System.IntPtr.Zero (hook "keyHook" form)
        check "fallback mouse hook removed" System.IntPtr.Zero (hook "mouseHook" form)
    finally System.Runtime.InteropServices.Marshal.FreeHGlobal(data)
printfn "PASS missing Escape keyup fallback and timer cleanup"

let checkRoute = check

// Preserve ownership through repeats and release, even if modifiers change first.
for down, up in [0x100, 0x101; 0x104, 0x105] do
    for vk in [0x10; 0x11; 0x12; 0x5B; 0x5C] do
        let blocked = CloseTabsPanel.hasEscapeModifier ((=) vk)
        checkRoute "each modifier bypasses Escape" (false, true) (CloseTabsPanel.escapeInput false false blocked 0 down 0x1B)
    checkRoute "Ctrl Shift Escape bypasses" true (CloseTabsPanel.hasEscapeModifier (fun vk -> vk = 0x10 || vk = 0x11))
    checkRoute "plain Escape is consumed" (true, false) (CloseTabsPanel.escapeInput false false false 0 down 0x1B)
    checkRoute "passed repeat stays passed after modifiers are released" (false, true) (CloseTabsPanel.escapeInput false true false 0 down 0x1B)
    checkRoute "passed keyup stays passed and clears state" (false, false) (CloseTabsPanel.escapeInput false true false 0 up 0x1B)
    checkRoute "modified keyup passes" (false, false) (CloseTabsPanel.escapeInput false false true 0 up 0x1B)
    checkRoute "consumed repeat stays consumed with modifiers" (true, false) (CloseTabsPanel.escapeInput true false true 0 down 0x1B)
    checkRoute "consumed release stays consumed with modifiers" (true, false) (CloseTabsPanel.escapeInput true false true 0 up 0x1B)
    checkRoute "negative hook leaves state alone" (false, true) (CloseTabsPanel.escapeInput false true false -1 down 0x1B)
    checkRoute "other key leaves state alone" (false, true) (CloseTabsPanel.escapeInput false true false 0 down 0x41)
checkRoute "unrelated message leaves state alone" (false, true) (CloseTabsPanel.escapeInput false true false 0 0x102 0x1B)
checkRoute "no modifier" false (CloseTabsPanel.hasEscapeModifier (fun _ -> false))
printfn "PASS Escape modifier routing and press ownership"

for down, up in [0x100, 0x101; 0x104, 0x105] do
    let consume, passed = CloseTabsPanel.escapeInput false false true 0 down 0x1B
    check "dropdown press passes" false consume
    check "dropdown repeat passes after list closes" (false, true) (CloseTabsPanel.escapeInput false passed false 0 down 0x1B)
    check "dropdown keyup passes after list closes" (false, false) (CloseTabsPanel.escapeInput false passed false 0 up 0x1B)
    check "next plain press can dismiss panel" (true, false) (CloseTabsPanel.escapeInput false false false 0 down 0x1B)
printfn "PASS dropdown Escape press and release routing"

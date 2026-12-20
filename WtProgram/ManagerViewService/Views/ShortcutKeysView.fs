namespace Bemo
open System
open System.Drawing
open System.Windows.Forms
open Bemo.Win32
open Bemo.Win32.Forms

// The "Shortcut Keys" tab of the settings dialog.
//
// One form in the layout the other tabs use (UIHelper.form: 250-px caption
// column, input column). Rows, top to bottom: "Activate Tab" with the 3 x 3
// grid of number fields and the two mode check boxes under it; Previous / Next; "Add a new tab to the right of the active tab";
// "Close all tabs of the group". Every field
// is a HotKeyEditor. Next / Previous retain their settings keys
// on the Shortcut Keys page, so nobody's setting is lost.
//
// The number fields are what HotKeyPolicy.numberKeyMode says they are. In
// the Ctrl or Alt mode they are locked (disabled and read-only) and show
// Ctrl + N / Alt + N; the user's own keys are neither shown nor touched. In
// the custom mode they show and edit the user's keys. A value this code puts
// into a field is never written back - `suppress` guards the changed
// handlers - so switching Ctrl on and off again leaves the custom keys
// exactly as they were.
//
// Nothing here registers a hot key. Each write goes through
// Services.program.setHotKey or Services.settings.setValue, and Program
// resyncs from there (Program.syncHotKeys).
type ShortcutKeysView() =
    // Set while this code changes a control's value itself, so the handlers
    // that write to the settings stay quiet.
    let mutable suppress = false

    let hotKeyEditor key =
        let editor = HotKeyEditor() :> IPropEditor
        editor.control.Name <- key
        editor.control.Margin <- Padding(0, UIHelper.settingsRowMarginPx, 0, UIHelper.settingsRowMarginPx)
        let defaultValue = HotKeyPolicy.defaultCode key
        let caption =
            if defaultValue = HotKeyPolicy.noKey then Localization.getString "HotKeyNone"
            else HotKeyControl.FormatMenuShortcut(defaultValue, HotKeyControl.UseManaged)
        NumericFieldMenu.attach editor.control (fun _ -> false) ignore (Some(caption, fun () ->
            if editor.control.Enabled && not suppress then
                suppress <- true
                try editor.value <- box defaultValue
                finally suppress <- false
                Services.program.setHotKey key defaultValue))
        editor

    // A hot key field that reads and writes one settings key. The value is
    // put in before the handler is attached, so opening the tab writes
    // nothing.
    let boundEditor key =
        let editor = hotKeyEditor key
        editor.value <- box(Services.program.getHotKey(key))
        editor.changed.Add <| fun () ->
            if not suppress then
                Services.program.setHotKey key (unbox<int>(editor.value))
        editor

    // ----------------------------------------------------- activate tab --

    let numberEditors = HotKeyPolicy.numbers |> List.map (fun n -> n, hotKeyEditor (HotKeyPolicy.activateTabKey n))

    // The check boxes carry their own caption, "[x] Enable Ctrl+1, ...",
    // inside the item's input column, rather than the Interaction page's
    // "caption in the label column, bare check box in the input column".
    // They are sub-options of the "Activate Tab" item - the user asked for
    // them as rows under its 3 x 3 grid - and a caption in the label column
    // would read as a separate item of the form. The captions are also the
    // longest on the tab and would wrap in the 250-px column.
    let modeCheckBox captionKey =
        let checkBox = SettingsCheckBox()
        // A space between the box and its caption, the width of one of
        // them, so the two do not read as one word.
        checkBox.Text <- " " + Localization.getString captionKey
        checkBox.AutoSize <- true
        checkBox
    let ctrlCheck = modeCheckBox "EnableCtrlNumberHotKey"
    let altCheck = modeCheckBox "EnableAltNumberHotKey"

    let storedNumberKey n = Services.program.getHotKey(HotKeyPolicy.activateTabKey n)

    let currentMode () = HotKeyPolicy.numberKeyMode ctrlCheck.Checked altCheck.Checked

    // Put the nine fields in the state the check boxes ask for.
    let applyMode () =
        let mode = currentMode()
        let editable = HotKeyPolicy.numberFieldsEditable mode
        let previous = suppress
        suppress <- true
        try
            for (n, editor) in numberEditors do
                editor.value <- box(HotKeyPolicy.numberKeyCode mode storedNumberKey n)
                editor.control.Enabled <- editable
                // Disabled AND read-only, as asked. The managed (dark-mode)
                // control is read-only by construction - it records keys
                // itself and must never accept typed text - so it stays
                // read-only in the custom mode too.
                match editor.control with
                | :? HotKeyControl as hotKey -> hotKey.ReadOnly <- (not editable) || hotKey.IsManaged
                | _ -> ()
        finally
            suppress <- previous

    // Write the check boxes to the settings - only the flag that differs
    // from what is stored, since each write is a file save and a resync of
    // the hot keys. A file with both flags on (hand-edited; shown as Ctrl
    // alone, see HotKeyPolicy.numberKeyMode) gets both written the first
    // time the user touches a box, which is what makes the file agree with
    // the dialog from then on.
    let saveMode () =
        for (checkBox, setting) in [ ctrlCheck, HotKeyPolicy.enableCtrlNumberSetting
                                     altCheck, HotKeyPolicy.enableAltNumberSetting ] do
            let stored = unbox<bool>(Services.settings.getValue(setting))
            if stored <> checkBox.Checked then
                Services.settings.setValue(setting, box(checkBox.Checked))

    // The two check boxes are exclusive: switching one on switches the other
    // off. Both off is allowed - that is the custom mode.
    let onModeCheckChanged (changed: CheckBox) (other: CheckBox) =
        if not suppress then
            if changed.Checked && other.Checked then
                suppress <- true
                try other.Checked <- false
                finally suppress <- false
            saveMode()
            applyMode()

    let activateTabPanel =
        // Same shape as the Appearance tab's colour grid: fixed columns, the
        // fields sharing the width. Rows:
        //   [1][field]  [2][field]  [3][field]
        //   [4][field]  [5][field]  [6][field]
        //   [7][field]  [8][field]  [9][field]
        //   [x] Enable Ctrl+1, ...Ctrl+9 to activate tab
        //   [x] Enable Alt+1, ...Alt+9 to activate tab
        let table = SettingsTableLayoutPanel()
        // AutoSize on a nested container is mandatory here for the reason
        // AppearanceView's pinned-width panel gives: an AutoSize row takes a
        // non-AutoSize child's CURRENT size, and a never-laid-out panel is
        // still at its 200 x 100 default.
        table.AutoSize <- true
        table.AutoSizeMode <- AutoSizeMode.GrowAndShrink
        table.Margin <- Padding(0)
        table.ColumnCount <- 6
        table.RowCount <- 5
        for _ in 1 .. 3 do
            table.ColumnStyles.Add(ColumnStyle(SizeType.AutoSize)) |> ignore          // number
            table.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 33.33f)) |> ignore   // field
        // Five 35-px rows, the same grid as every other settings tab, so the
        // shortcut rows below follow the shared settings-row grid.
        for _ in 1 .. 5 do
            table.RowStyles.Add(RowStyle(SizeType.Absolute, float32 UIHelper.settingsRowHeightPx)) |> ignore
        for (n, editor) in numberEditors do
            let row = (n - 1) / 3
            let column = ((n - 1) % 3) * 2
            let label = UIHelper.label (string n)
            label.Anchor <- AnchorStyles.Left
            let fieldMargin = (UIHelper.settingsRowHeightPx - SettingsField.heightPx) / 2
            label.Margin <- Padding(0, fieldMargin, 6, fieldMargin)
            editor.control.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
            editor.control.Margin <- Padding(0, fieldMargin, 12, fieldMargin)
            table.Controls.Add(label, column, row)
            table.Controls.Add(editor.control, column + 1, row)
        table.Controls.Add(ctrlCheck, 0, 3)
        table.SetColumnSpan(ctrlCheck, 6)
        ctrlCheck.Margin <- Padding(0, UIHelper.settingsRowMarginPx * 3, 0, UIHelper.settingsRowMarginPx)
        table.Controls.Add(altCheck, 0, 4)
        table.SetColumnSpan(altCheck, 6)
        altCheck.Margin <- Padding(0, UIHelper.settingsRowMarginPx, 0, UIHelper.settingsRowMarginPx)
        table

    do
        // Initial state from the file. A file with both flags on shows Ctrl
        // alone, which is what HotKeyPolicy makes of it too; nothing is
        // written until the user changes something.
        let ctrl = unbox<bool>(Services.settings.getValue(HotKeyPolicy.enableCtrlNumberSetting))
        let alt = unbox<bool>(Services.settings.getValue(HotKeyPolicy.enableAltNumberSetting))
        suppress <- true
        ctrlCheck.Checked <- ctrl
        altCheck.Checked <- alt && not ctrl
        suppress <- false
        for (n, editor) in numberEditors do
            editor.changed.Add <| fun () ->
                if not suppress && HotKeyPolicy.numberFieldsEditable (currentMode()) then
                    Services.program.setHotKey (HotKeyPolicy.activateTabKey n) (unbox<int>(editor.value))
        ctrlCheck.CheckedChanged.Add <| fun _ -> onModeCheckChanged ctrlCheck altCheck
        altCheck.CheckedChanged.Add <| fun _ -> onModeCheckChanged altCheck ctrlCheck
        applyMode()

    // --------------------------------------------------------- the form --

    let nextTabEditor = boundEditor HotKeyPolicy.nextTabKey
    let prevTabEditor = boundEditor HotKeyPolicy.prevTabKey
    let newTabRightEditor = boundEditor HotKeyPolicy.newTabRightKey
    let closeAllTabsEditor = boundEditor HotKeyPolicy.closeAllTabsKey
    let stepSnapLeftEditor = boundEditor HotKeyPolicy.stepSnapLeftKey
    let stepSnapRightEditor = boundEditor HotKeyPolicy.stepSnapRightKey
    let stepSnapUpEditor = boundEditor HotKeyPolicy.stepSnapUpKey
    let stepSnapDownEditor = boundEditor HotKeyPolicy.stepSnapDownKey
    let snapTopLeftEditor = boundEditor HotKeyPolicy.snapTopLeftKey
    let snapTopRightEditor = boundEditor HotKeyPolicy.snapTopRightKey
    let snapBottomLeftEditor = boundEditor HotKeyPolicy.snapBottomLeftKey
    let snapBottomRightEditor = boundEditor HotKeyPolicy.snapBottomRightKey
    let snapMaximizeEditor = boundEditor HotKeyPolicy.snapMaximizeKey

    // All paired groups share label widths so their key boxes align.
    let pairedGroups =
        [ "ShortcutSwitchTabs", ["ShortcutPrevious", prevTabEditor; "ShortcutNext", nextTabEditor]
          "NewTabRightOfActive", ["", newTabRightEditor]
          "CloseAllTabsOfGroup", ["", closeAllTabsEditor]
          "ShortcutSnap", ["ShortcutLeft", stepSnapLeftEditor; "ShortcutRight", stepSnapRightEditor;
                           "ShortcutTop", stepSnapUpEditor; "ShortcutBottom", stepSnapDownEditor;
                           "ShortcutMaximize", snapMaximizeEditor]
          "ShortcutMove", ["ShortcutTopLeft", snapTopLeftEditor; "ShortcutTopRight", snapTopRightEditor;
                           "ShortcutBottomLeft", snapBottomLeftEditor; "ShortcutBottomRight", snapBottomRightEditor] ]

    let pairLabelWidth =
        pairedGroups |> List.collect snd |> List.map (fun (caption, _) ->
            use label = UIHelper.label ((if caption = "" then "" else Localization.getString caption))
            label.GetPreferredSize(Size.Empty).Width) |> List.max

    let pairedPanel fields =
        let table = SettingsTableLayoutPanel()
        table.AutoSize <- true
        table.AutoSizeMode <- AutoSizeMode.GrowAndShrink
        table.Margin <- Padding(0)
        table.ColumnCount <- 4
        table.RowCount <- (List.length fields + 1) / 2
        for _ in 1 .. 2 do
            table.ColumnStyles.Add(ColumnStyle(SizeType.Absolute, float32 (pairLabelWidth + UIHelper.settingsRowMarginPx))) |> ignore
            table.ColumnStyles.Add(ColumnStyle(SizeType.Percent, 50.0f)) |> ignore
        let rowHeight = max UIHelper.settingsRowHeightPx (SettingsField.heightPx + 2 * UIHelper.settingsRowMarginPx)
        for _ in 1 .. table.RowCount do
            table.RowStyles.Add(RowStyle(SizeType.Absolute, float32 rowHeight)) |> ignore
        fields |> List.iteri (fun index (caption, editor: IPropEditor) ->
            let column = (index % 2) * 2
            let label = UIHelper.label ((if caption = "" then "" else Localization.getString caption))
            label.Anchor <- AnchorStyles.Left
            label.Margin <- Padding(0, UIHelper.settingsRowMarginPx, UIHelper.settingsRowMarginPx, UIHelper.settingsRowMarginPx)
            editor.control.Anchor <- AnchorStyles.Left ||| AnchorStyles.Right
            editor.control.Margin <- Padding(0, UIHelper.settingsRowMarginPx,
                (if column = 0 then UIHelper.settingsRowMarginPx * 2 else 0), UIHelper.settingsRowMarginPx)
            table.Controls.Add(label, column, index / 2)
            table.Controls.Add(editor.control, column + 1, index / 2))
        table

    let groupedPanels = pairedGroups |> List.map (fun (caption, fields) -> caption, pairedPanel fields)

    let panel =
        let group caption = groupedPanels |> List.find (fun (key, _) -> key = caption) |> snd :> Control
        let form = UIHelper.form (List2([
            ("ActivateTab", activateTabPanel :> Control)
            ("ShortcutSwitchTabs", group "ShortcutSwitchTabs")
            ("NewTabRightOfActive", group "NewTabRightOfActive")
            ("CloseAllTabsOfGroup", group "CloseAllTabsOfGroup")
            ("ShortcutSnap", group "ShortcutSnap")
            ("ShortcutMove", group "ShortcutMove")
            ]))
        // Each nested row already includes the shared vertical margins.
        for _, table in groupedPanels do table.Margin <- Padding(0)
        // The nested table itself owns five complete 35-px rows. An additional
        // outer margin would make the following shortcut start off-grid.
        // Half a settings row of space before Next Tab.
        activateTabPanel.Margin <- Padding(0, 0, 0, UIHelper.settingsRowHeightPx / 2)
        form.Dock <- DockStyle.Top
        form.AutoScroll <- false
        // Same padding as the Appearance and Interaction pages.
        form.Padding <- UIHelper.settingsPagePadding
        // Let the complete table determine the scroll extent, including its last row.
        let scroll = new Panel(Dock = DockStyle.Fill, AutoScroll = true)
        scroll.Controls.Add(form)
        scroll

    member this.refresh() =
        let previous = suppress
        suppress <- true
        try
            let ctrl = unbox<bool>(Services.settings.getValue(HotKeyPolicy.enableCtrlNumberSetting))
            let alt = unbox<bool>(Services.settings.getValue(HotKeyPolicy.enableAltNumberSetting))
            ctrlCheck.Checked <- ctrl
            altCheck.Checked <- alt && not ctrl
            for key, editor in [HotKeyPolicy.nextTabKey, nextTabEditor;
                                HotKeyPolicy.prevTabKey, prevTabEditor;
                                HotKeyPolicy.newTabRightKey, newTabRightEditor;
                                HotKeyPolicy.closeAllTabsKey, closeAllTabsEditor;
                                HotKeyPolicy.stepSnapLeftKey, stepSnapLeftEditor;
                                HotKeyPolicy.stepSnapRightKey, stepSnapRightEditor;
                                HotKeyPolicy.stepSnapUpKey, stepSnapUpEditor;
                                HotKeyPolicy.stepSnapDownKey, stepSnapDownEditor;
                                HotKeyPolicy.snapTopLeftKey, snapTopLeftEditor;
                                HotKeyPolicy.snapTopRightKey, snapTopRightEditor;
                                HotKeyPolicy.snapBottomLeftKey, snapBottomLeftEditor;
                                HotKeyPolicy.snapBottomRightKey, snapBottomRightEditor;
                                HotKeyPolicy.snapMaximizeKey, snapMaximizeEditor] do
                editor.value <- box(Services.program.getHotKey(key))
            applyMode()
        finally
            suppress <- previous

    interface ISettingsView with
        member x.key = SettingsViewType.ShortcutKeySettings
        member x.title = Localization.getString("ShortcutKeys")
        member x.control = panel :> Control

// TestRuntime: Manual
// Run with Framework FSI and --lib pointing to the isolated Debug build.
// Load the assembly as a library; never start the application or show controls.
#r "System.Drawing"
#r "System.Windows.Forms"
#r "Accessibility"
#r "Newtonsoft.Json.dll"
#r "FSharp.PowerPack.dll"
#r "Aga.Controls.dll"
#r "Win32.dll"
#r "WindowTabs.exe"
open System
open System.IO
open System.Drawing
open System.Reflection
open System.Windows.Forms
open System.Runtime.Remoting.Proxies
open System.Runtime.Remoting.Messaging
open Bemo

let check name condition = if not condition then failwith name
let flags = BindingFlags.Instance ||| BindingFlags.NonPublic
// Use an unused synthetic path and inject JSON into the cache: no settings writes.
Environment.SetEnvironmentVariable("WINDOWTABS_BENCHMARK_SETTINGS", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "settings.json"))
let settings = Settings(false)
let read json =
    settings.clearCaches()
    typeof<Settings>.GetField("cachedSettingsString", flags).SetValue(settings, Some json)
    typeof<Settings>.GetField("cachedSettingsRec", flags).SetValue(settings, None)
    settings.settings.tabAppearance
let defaults = read "{}"
let mutable current = defaults
let mutable root = Newtonsoft.Json.Linq.JObject()
let values =
    Array.zip (Microsoft.FSharp.Reflection.FSharpType.GetRecordFields(typeof<SettingsRec>)) (Microsoft.FSharp.Reflection.FSharpValue.GetRecordFields settings.settings)
    |> Array.map (fun (p,v) -> p.Name,v) |> Map.ofArray
let fakeSettings =
    { new ISettings with
        member _.activePath = ""
        member _.transferSettings(_, _) = failwith "Unexpected settings transfer"
        member _.getValue key =
            match key with
            | "tabPositionByDefault" -> box (if isNull root.["TabPositionByDefault"] then "TopRight" else string root.["TabPositionByDefault"])
            | "tabVerticalDirection" -> box (if isNull root.["TabVerticalDirection"] then "auto" else string root.["TabVerticalDirection"])
            | "hideTabsWhenDownByDefault" -> box (fst (TabEdgeSettings.hideSettings root TabEdges.Edge.Top))
            | "hideTabsDelayMilliseconds" -> box (snd (TabEdgeSettings.hideSettings root TabEdges.Edge.Top))
            | "tabAppearance" -> box current
            | _ -> values.[key]
        member _.setValue((key, value)) = if key = "tabAppearance" then current <- unbox value
        member _.root
            with get() = root
            and set value =
                root <- value
                if not (isNull root.["TabAppearance"]) then current <- read (root.ToString())
        member _.notifyValue key callback = () }
type ProgramProxy() =
    inherit RealProxy(typeof<IProgram>)
    override _.Invoke(message) =
        let call = message :?> IMethodCallMessage
        let result =
            match call.MethodName with
            | "getHotKey" ->
                let key = unbox<string> call.Args.[0]
                let keys = root.getObject("HotKeys").def(Newtonsoft.Json.Linq.JObject())
                box (keys.getInt32(key).def(HotKeyPolicy.defaultCode key))
            | "setHotKey" ->
                let key = unbox<string> call.Args.[0]
                let value = unbox<int> call.Args.[1]
                let keys = root.getObject("HotKeys").def(Newtonsoft.Json.Linq.JObject())
                keys.setInt32(key, value)
                root.setObject("HotKeys", keys)
                // Settings saves JSON text and reparses it on the next read.
                read (root.ToString()) |> ignore
                root <- settings.settingsJson
                null
            | "get_tabAppearanceInfo" -> box current
            | name when name.EndsWith("TabAppearanceInfo") -> box defaults
            | name -> failwith ("Unexpected service call: " + name)
        ReturnMessage(result, null, 0, call.LogicalCallContext, call) :> IMessage
Services.registerLocal<ISettings>(fakeSettings)
Services.registerLocal<IProgram>(ProgramProxy().GetTransparentProxy() :?> IProgram)


let rec descendants (c:Control) = seq {
    yield c
    for child in c.Controls do yield! descendants child }
let languages=Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__,"../Settings/Language"))
let setLanguage name =
    let json=Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(Path.Combine(languages,name+".json")))
    let dict=Collections.Generic.Dictionary<string,string>()
    for p in json.Properties() do dict.[p.Name]<-p.Value.ToString()
    let prop=typeof<AppearanceView>.Assembly.GetType("Bemo.Localization").GetProperty("loadedStrings",BindingFlags.Static ||| BindingFlags.NonPublic ||| BindingFlags.Public)
    prop.SetValue(null,Some(dict :> Collections.Generic.IDictionary<string,string>),null)
let keys = ["ToolButtonsGroupMenu";"ToolButtonsSettings";"SnapPanelTitle";"ToolButtonsSnapLeft";"ToolButtonsSnapRight";"ToolButtonsSnapUp";"ToolButtonsSnapDown";"ToolButtonsSnapTopLeft";"ToolButtonsSnapTopRight";"ToolButtonsSnapBottomLeft";"ToolButtonsSnapBottomRight";"ToolButtonsSnapMaximize";"ToolButtonsCloseAll"]
// Original wording takes precedence over width; only these captions may wrap.
let wrappingCaptions =
    [ "Bulgarian", ["ToolButtonsDisplay",2; "HideGroupItemsInTabMenu",3; "CloseAllTabsButtonBehavior",3; "SnapButtonMoveCursor",3; "TabCloseButton",2; "TabPinButton",2]
      "Greek", ["ToolButtonsDisplay",2; "HideGroupItemsInTabMenu",2; "CloseAllTabsButtonBehavior",3; "SnapButtonMoveCursor",4; "TabCloseButton",2; "TabPinButton",3]
      "Ukrainian", ["ToolButtonsDisplay",2; "HideGroupItemsInTabMenu",2; "CloseAllTabsButtonBehavior",2; "SnapButtonMoveCursor",3; "TabCloseButton",2; "TabPinButton",2]
      "Croatian", ["TabPinButton",2]
      "French", ["HideGroupItemsInTabMenu",2]
      "Italian", ["HideGroupItemsInTabMenu",2]
      "Spanish", ["HideGroupItemsInTabMenu",2] ]
    |> List.collect (fun (language, entries) -> entries |> List.map (fun (key, lines) -> (language,key), lines)) |> Map.ofList
let pictures = ResizeArray<string * Bitmap>()
let mouseDown (list: ToolButtonCheckList) (point: Point) =
    typeof<ToolButtonCheckList>.GetMethod("OnMouseDown", flags ||| BindingFlags.Public).Invoke(list, [|box (MouseEventArgs(MouseButtons.Left,1,point.X,point.Y,0))|]) |> ignore
let clickRow (list: ToolButtonCheckList) index =
    list.TopIndex <- index
    let r = list.choiceBounds index
    mouseDown list (Point(r.Right-8,r.Top+r.Height/2))
let space (list: ToolButtonCheckList) =
    typeof<ToolButtonCheckList>.GetMethod("OnKeyDown", flags ||| BindingFlags.Public).Invoke(list, [|box (KeyEventArgs(Keys.Space))|]) |> ignore
for dark in [false; true] do
 for scale in [1.0;1.5] do
  for language in ["Japanese";"English";"German"] do
    setLanguage language
    DarkMode.darkModeEnabled <- dark
    SettingsDpi.setCurrent 1.0
    root <- Newtonsoft.Json.Linq.JObject.Parse("{\"ToolButtonsPosition\":\"first\",\"ToolButtonItems\":{\"GroupMenu\":false,\"Settings\":false,\"SnapLeft\":false,\"SnapRight\":false,\"CloseAll\":true}}")
    let view = AppearanceView()
    view.refresh()
    use form = new Form(AutoScaleMode=AutoScaleMode.None,Size=Size(800,616),Location=Point(-20000,-20000))
    use outer = new System.Windows.Forms.TabControl(Dock=DockStyle.Fill)
    use page = new TabPage()
    form.Controls.Add outer
    outer.TabPages.Add page
    let panel = (view :> ISettingsView).control
    page.Controls.Add panel
    let tabs = descendants panel |> Seq.pick(function :? System.Windows.Forms.TabControl as t -> Some t | _ -> None)
    tabs.SelectedIndex <- tabs.TabPages.Count - 1
    SettingsDpi.captureLayoutDesigns form
    SettingsDpi.applyScale form 1.0 scale
    form.Handle |> ignore
    outer.Handle |> ignore
    tabs.Handle |> ignore
    page.Visible <- true
    tabs.SelectedTab.Visible <- true
    SettingsDpi.reassertAfterShow form
    SettingsField.reassert form
    if dark then DarkMode.applyDarkThemeBranch15ToForm form true
    form.PerformLayout()
    let content = tabs.SelectedTab.Controls.[0] :?> TableLayoutPanel
    if language = "English" && not dark then
        // Measure every translation with this page's actual font and caption column.
        let files = Directory.GetFiles(languages,"*.json") |> Array.filter (fun path ->
            let name = Path.GetFileNameWithoutExtension path
            name <> "FileList")
        check "35 language files" (files.Length=35)
        for path in files do
            let name = Path.GetFileNameWithoutExtension path
            let json = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText path)
            // Apply each translation to the real controls so row height is tested too.
            let captions = [0,"ToolButtonsDisplay";2,"HideGroupItemsInTabMenu";3,"CloseAllTabsButtonBehavior";4,"SnapButtonMoveCursor";6,"TabCloseButton";7,"TabPinButton"]
            for row,key in captions do content.GetControlFromPosition(0,row).Text <- string json.[key]
            content.PerformLayout()
            for row,key in captions do
                let caption = content.GetControlFromPosition(0,row)
                let available = content.GetColumnWidths().[0] - caption.Margin.Horizontal - caption.Padding.Horizontal
                let value = string json.[key]
                let single = TextRenderer.MeasureText(value,caption.Font,Size(Int32.MaxValue,Int32.MaxValue),TextFormatFlags.SingleLine)
                let wrapped = TextRenderer.MeasureText(value,caption.Font,Size(available,Int32.MaxValue),TextFormatFlags.WordBreak)
                // The close-all caption keeps its released wording in every language and may wrap.
                let allowedLines = if key = "CloseAllTabsButtonBehavior" then 4 else wrappingCaptions |> Map.tryFind (name,key) |> Option.defaultValue 1
                check (sprintf "%s %s %g%% allowed wrapping" name key (scale*100.0))
                    (wrapped.Height <= allowedLines * single.Height && (allowedLines>1 || single.Width<=available))
                check (sprintf "%s %s %g%% caption and row have enough height (%d/%d)" name key (scale*100.0) caption.Height wrapped.Height)
                    (caption.Height >= wrapped.Height && content.GetRowHeights().[row] >= caption.Height + caption.Margin.Vertical)
            let choices = content.GetControlFromPosition(1,1) :?> ToolButtonCheckList
            for index,key in List.indexed keys do
                let available = (choices.choiceBounds index).Width - SettingsDpi.px 64
                let value = string json.[key]
                let single = TextRenderer.MeasureText(value,choices.Font,Size(Int32.MaxValue,Int32.MaxValue),TextFormatFlags.SingleLine)
                let wrapped = TextRenderer.MeasureText(value,choices.Font,Size(available,Int32.MaxValue),TextFormatFlags.WordBreak)
                check (sprintf "%s %s %g%% list text fits one line (%d/%d px)" name key (scale*100.0) single.Width available)
                    (single.Width <= available && wrapped.Height <= single.Height && not (value.Contains("\n")))
        for row,key in [0,"ToolButtonsDisplay";2,"HideGroupItemsInTabMenu";3,"CloseAllTabsButtonBehavior";4,"SnapButtonMoveCursor";6,"TabCloseButton";7,"TabPinButton"] do
            content.GetControlFromPosition(0,row).Text <- Localization.getString key
        content.PerformLayout()
        printfn "PASS: 35 languages, explicit wrapping exceptions and unclipped rows at %g%%" (scale*100.0)
    let list = content.GetControlFromPosition(1,1) :?> ToolButtonCheckList
    check "one thirteen-choice list in the control column" (list.Items.Count=13 && content.GetColumnSpan(list)=1 && list.Left >= content.GetColumnWidths().[0])
    check "content fits page" (content.Right <= tabs.SelectedTab.ClientSize.Width && content.Bottom <= tabs.SelectedTab.ClientSize.Height)
    for index in 0..12 do
        list.TopIndex <- index
        let r = list.choiceBounds index
        check "each choice is reachable by scrolling" (r.Top>=0 && r.Bottom<=list.ClientSize.Height)
        check "localized item name" (string list.Items.[index]=Localization.getString keys.[index])
        let size = TextRenderer.MeasureText(string list.Items.[index],list.Font)
        check "item text fits without clipping" (size.Width + SettingsDpi.px 64 <= r.Width && size.Height <= r.Height)
    list.TopIndex <- 10
    let last = list.choiceBounds 12
    let previous = list.choiceBounds 11
    check "close all follows the previous item without a gap" (last.Top=previous.Bottom)
    check "bottom has four complete choices and no empty strip"
        (list.TopIndex=9 && (list.choiceBounds 9).Top=0 && last.Bottom=list.ClientSize.Height)
    let referenceGap = content.GetControlFromPosition(1,7).Top - content.GetControlFromPosition(1,6).Bottom
    check "checklist matches stacked combo gap"
        (list.Top-content.GetControlFromPosition(1,0).Bottom=referenceGap)
    let fixedHeight = list.Height
    for index in 0..12 do
        list.TopIndex <- index
        check "scrolling preserves the four-row height" (list.Height=fixedHeight && list.ClientSize.Height=4*list.GetItemHeight(0))
        check "every item has the same height" (list.GetItemHeight(index)=list.GetItemHeight(0))
        let first = list.TopIndex
        check "four complete choices at every scroll position"
            ((list.choiceBounds first).Top=0 && (list.choiceBounds (first+3)).Bottom=list.ClientSize.Height)
    list.TopIndex <- 10
    // Tab-style entry selects the first enabled row; Space acts immediately.
    list.SelectedIndex <- -1
    typeof<ToolButtonCheckList>.GetMethod("OnEnter", flags ||| BindingFlags.Public).Invoke(list,[|box EventArgs.Empty|]) |> ignore
    let first = [0..12] |> List.find (fun i -> list.choiceEnabled i)
    check "keyboard entry selects first enabled item" (list.SelectedIndex=first)
    let checkedBefore = list.choiceChecked first
    space list
    check "space works immediately on entry" (list.choiceChecked first <> checkedBefore)
    let accessible = list.AccessibilityObject.GetChild first
    check "accessible checkbox name and role" (accessible.Name=Localization.getString keys.[first] && accessible.Role=AccessibleRole.CheckButton)
    check "accessible checked state" (((accessible.State &&& AccessibleStates.Checked) <> AccessibleStates.None)=list.choiceChecked first)
    space list
    // A click anywhere in the item toggles immediately, even when first selecting it.
    clickRow list 3
    check "single click toggles left snap" (TabEdgeSettings.toolButtons root).snapLeftButton
    check "snap panel is checked by default" (list.choiceChecked 2)
    list.SelectedIndex <- 4
    space list
    check "space toggles right snap" (TabEdgeSettings.toolButtons root).snapRightButton
    list.SelectedIndex <- 1
    Bemo.WinUserApi.SendMessage(list.Handle,0x100,IntPtr(int Keys.Down),IntPtr.Zero) |> ignore
    check "down from settings reaches panel item" (list.SelectedIndex=2)
    space list
    check "space turns default-on snap panel off" (not (TabEdgeSettings.toolButtons root).snapPanelButton)
    list.SelectedIndex <- 11
    Bemo.WinUserApi.SendMessage(list.Handle,0x100,IntPtr(int Keys.Down),IntPtr.Zero) |> ignore
    check "down reaches close item" (list.SelectedIndex=12)
    Bemo.WinUserApi.SendMessage(list.Handle,0x100,IntPtr(int Keys.Up),IntPtr.Zero) |> ignore
    check "up reaches maximize snap item" (list.SelectedIndex=11)
    // All thirteen options obey the same minimum-one rule and persist independently.
    for keep in 0..12 do
        if not (list.choiceChecked keep) then clickRow list keep
        for index in 0..12 do
            if index<>keep && list.choiceChecked index then clickRow list index
        check "only the last checked option is locked" ([0..12] |> List.forall (fun i -> list.choiceEnabled i = (i<>keep)))
        let before = root.ToString()
        clickRow list keep
        list.SelectedIndex <- keep
        space list
        check "last checked option cannot be cleared" (root.ToString()=before && list.choiceChecked keep)
        root <- Newtonsoft.Json.Linq.JObject.Parse(root.ToString())
        view.refresh()
        check "thirteen choices reload independently" ([0..12] |> List.forall (fun i -> list.choiceChecked i = (i=keep)))
    let position = content.GetControlFromPosition(1,0) :?> ComboBox
    position.SelectedIndex <- 0
    let hidden = root.ToString()
    clickRow list 0
    space list
    check "hidden choices cannot change" (not list.Enabled && root.ToString()=hidden)
    position.SelectedIndex <- 1
    check "show restores saved selection" (list.choiceChecked 12 && not (list.choiceEnabled 12))
    let cursor = content.GetControlFromPosition(1,4) :?> CheckBox
    let caption = content.GetControlFromPosition(0,4)
    check "cursor uses normal label and input columns" (cursor.Text="" && caption.Text=Localization.getString "SnapButtonMoveCursor" && content.GetColumnSpan(cursor)=1)
    let measured = TextRenderer.MeasureText(caption.Text,caption.Font,Size(caption.Width,Int32.MaxValue),TextFormatFlags.WordBreak)
    check "cursor caption fits" (caption.Height>=measured.Height)
    check "cursor defaults on" cursor.Checked
    let originalTools = TabEdgeSettings.toolButtons root
    let originalCursor = cursor.Checked
    for shown in [false;true] do
     for left in [false;true] do
      for right in [false;true] do
        TabEdgeSettings.writeToolButtons root { originalTools with position=(if shown then "first" else "none"); snapLeftButton=left; snapRightButton=right }
        view.refresh()
        check "cursor row follows usable snap buttons" (cursor.Enabled=(shown && (left || right)) && caption.Enabled=cursor.Enabled)
        check "disabling preserves cursor preference" (cursor.Checked=originalCursor && TabEdgeSettings.snapButtonMoveCursor root=originalCursor)
    TabEdgeSettings.writeToolButtons root originalTools
    view.refresh()
    let toolSettings = TabEdgeSettings.toolButtons root
    for enabled in [false;true] do
        cursor.Checked <- enabled
        check "cursor UI persists" (TabEdgeSettings.snapButtonMoveCursor root=enabled)
        check "cursor UI preserves snap options" (TabEdgeSettings.toolButtons root=toolSettings)
    // Use a representative enabled selection for the visual contact sheet.
    clickRow list 0
    clickRow list 3
    list.SelectedIndex <- -1
    let bitmap = new Bitmap(content.Width,content.Height)
    // Draw hidden children explicitly: WM_PRINT skips invisible descendants.
    use drawing = Graphics.FromImage bitmap
    drawing.Clear content.BackColor
    for child in content.Controls |> Seq.cast<Control> |> Seq.filter (fun c -> c.Width > 0 && c.Height > 0) do
        use childImage = new Bitmap(child.Width,child.Height)
        child.DrawToBitmap(childImage,Rectangle(Point.Empty,childImage.Size))
        // Native dropdowns omit their edit text in WM_PRINT while the host is hidden.
        match child with
        | :? ComboBox as combo ->
            use ink = Graphics.FromImage childImage
            let field = Rectangle(SettingsDpi.px 4, 1, child.Width-SettingsDpi.px 28, child.Height-2)
            TextRenderer.DrawText(ink,combo.Text,combo.Font,field,combo.ForeColor,
                TextFormatFlags.VerticalCenter ||| TextFormatFlags.SingleLine ||| TextFormatFlags.NoPrefix)
        | _ -> ()
        drawing.DrawImageUnscaled(childImage,child.Left,child.Top)
    pictures.Add(sprintf "%s / %s / %g%%" language (if dark then "Dark" else "Light") (scale*100.0),bitmap)
    check "host never shown" (not form.Visible)
    printfn "PASS: %s %s %g%% checklist input, persistence and layout" language (if dark then "dark" else "light") (scale*100.0)
let tileWidth = pictures |> Seq.map (fun (_,b) -> b.Width) |> Seq.max
let tileHeight = (pictures |> Seq.map (fun (_,b) -> b.Height) |> Seq.max) + 32
let output =
    match Environment.GetEnvironmentVariable("WT_TOOL_BUTTONS_IMAGE") with
    | null | "" -> Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__,"../../unite/reports/tool-buttons-list.png"))
    | path -> Path.GetFullPath path
Directory.CreateDirectory(Path.GetDirectoryName output) |> ignore
using (new Bitmap(tileWidth*3,tileHeight*4)) (fun canvas ->
    use g = Graphics.FromImage canvas
    g.Clear Color.White
    for index in 0..pictures.Count-1 do
        let label, bitmap = pictures.[index]
        let x,y = (index%3)*tileWidth,(index/3)*tileHeight
        g.DrawString(label,SystemFonts.DefaultFont,Brushes.Black,float32 x,float32 y)
        g.DrawImageUnscaled(bitmap,x,y+32)
        bitmap.Dispose()
    canvas.Save(output,Imaging.ImageFormat.Png))
DarkMode.darkModeEnabled <- false

// The actual page binds both new keys through the existing settings service.
for managed in [false;true] do
 Bemo.Win32.HotKeyControl.UseManaged <- managed
 for language in ["Japanese"; "English"; "German"] do
  for scale in [1.0; 1.5] do
     setLanguage language
     SettingsDpi.setCurrent 1.0
     root <- Newtonsoft.Json.Linq.JObject.Parse("{\"HotKeys\":{\"nextTab\":3623},\"SnapButtonMoveCursor\":true}")
     let original = root.ToString()
     let view = ShortcutKeysView()
     use form = new Form(AutoScaleMode=AutoScaleMode.None, Size=Size(800,616), Location=Point(-20000,-20000))
     use tabs = new System.Windows.Forms.TabControl(Dock=DockStyle.Fill)
     use page = new TabPage()
     form.Controls.Add tabs
     tabs.TabPages.Add page
     let scroll = (view :> ISettingsView).control :?> Panel
     let panel = scroll.Controls.[0] :?> TableLayoutPanel
     page.Controls.Add scroll
     SettingsDpi.captureLayoutDesigns form
     SettingsDpi.applyScale form 1.0 scale
     form.Handle |> ignore
     tabs.Handle |> ignore
     page.Visible <- true
     SettingsDpi.reassertAfterShow form
     SettingsField.reassert form
     form.PerformLayout()
     check "opening the page preserves old settings" (root.ToString() = original)
     let groupAt row = panel.GetControlFromPosition(1,row) :?> TableLayoutPanel
     let switchGroup, snapGroup, moveGroup = groupAt 1, groupAt 4, groupAt 5
     let fields =
         [for n in 1..9 -> HotKeyPolicy.activateTabKey n, descendants panel |> Seq.find (fun c -> c.Name = HotKeyPolicy.activateTabKey n)] @
         [for key in [HotKeyPolicy.prevTabKey; HotKeyPolicy.nextTabKey; HotKeyPolicy.newTabRightKey; HotKeyPolicy.closeAllTabsKey;
                      HotKeyPolicy.stepSnapLeftKey; HotKeyPolicy.stepSnapRightKey; HotKeyPolicy.stepSnapUpKey; HotKeyPolicy.stepSnapDownKey;
                      HotKeyPolicy.snapMaximizeKey; HotKeyPolicy.snapTopLeftKey; HotKeyPolicy.snapTopRightKey;
                      HotKeyPolicy.snapBottomLeftKey; HotKeyPolicy.snapBottomRightKey] ->
              key, descendants panel |> Seq.find (fun c -> c.Name = key)]
     let expectedGroups =
         [1, "ShortcutSwitchTabs", switchGroup, [HotKeyPolicy.prevTabKey; HotKeyPolicy.nextTabKey]
          2, "NewTabRightOfActive", groupAt 2, [HotKeyPolicy.newTabRightKey]
          3, "CloseAllTabsOfGroup", groupAt 3, [HotKeyPolicy.closeAllTabsKey]
          4, "ShortcutSnap", snapGroup, [HotKeyPolicy.stepSnapLeftKey; HotKeyPolicy.stepSnapRightKey;
                                       HotKeyPolicy.stepSnapUpKey; HotKeyPolicy.stepSnapDownKey; HotKeyPolicy.snapMaximizeKey]
          5, "ShortcutMove", moveGroup, [HotKeyPolicy.snapTopLeftKey; HotKeyPolicy.snapTopRightKey;
                                       HotKeyPolicy.snapBottomLeftKey; HotKeyPolicy.snapBottomRightKey]]
     let referenceLeft = switchGroup.GetControlFromPosition(1,0).Left
     let referenceRight = switchGroup.GetControlFromPosition(3,0).Left
     let rowPitch = SettingsDpi.pxFor panel (max UIHelper.settingsRowHeightPx (SettingsField.heightPx + 2 * UIHelper.settingsRowMarginPx))
     for row, caption, group, keys in expectedGroups do
         check "one localized caption per group" (panel.GetControlFromPosition(0,row).Text = Localization.getString caption)
         check "nested groups use the standard row pitch" (group.GetRowHeights() |> Array.forall (fun h -> abs(h-rowPitch) <= 1))
         for index,key in List.indexed keys do
             let column, line = (index % 2)*2, index/2
             let editor = group.GetControlFromPosition(column+1,line)
             let label = group.GetControlFromPosition(column,line)
             check "paired shortcut order" (editor.Name = key)
             check "key columns align across all groups" (editor.Left = (if column=0 then referenceLeft else referenceRight))
             check "short label precedes its key box" (label.Right <= editor.Left)
             check "short label fits" (label.Width >= label.GetPreferredSize(Size.Empty).Width && label.Height >= label.GetPreferredSize(Size.Empty).Height)
             check "key box stays inside group" (editor.Right <= group.ClientSize.Width && editor.Bottom <= group.ClientSize.Height)
         check "group fits in page scroll extent" (group.Bottom <= panel.ClientSize.Height && panel.Height <= scroll.DisplayRectangle.Height)
     let firstBox (group: TableLayoutPanel) =
         let editor = group.GetControlFromPosition(1,0)
         group.Left + editor.Left, editor.Width
     let reference = firstBox switchGroup
     check "previous and left boxes have identical x and width" (firstBox snapGroup = reference)
     for row in [2;3] do
         let group = groupAt row
         check "single shortcut uses an empty short label" (group.GetControlFromPosition(0,0).Text = "")
         check "single shortcut leaves the second pair empty"
             (group.GetControlFromPosition(2,0) = null && group.GetControlFromPosition(3,0) = null)
         check "single shortcut x and width exactly match previous and left" (firstBox group = reference)
     let x, width = reference
     printfn "MEASURE: %s %g%% managed=%b previous/left/add/close x=%d width=%d px" language (scale*100.0) managed x width
     check "maximize occupies the last snap row alone" (snapGroup.GetControlFromPosition(3,2) = null)
     for key, control in fields |> List.skip 9 do
         let editor = control :?> Bemo.Win32.HotKeyControl
         check "missing key uses default" (editor.HotKey = HotKeyPolicy.defaultCode key)
         if HotKeyPolicy.allowsRepeat key then check "Win modifier is displayed" (editor.Text.Contains("Win"))
         check "native and policy Win flags agree" (HotKeyPolicy.HOTKEYF_WIN=HotKeyConstants.HOTKEYF_WIN && HotKeyPolicy.MOD_WIN=HotKeyConstants.MOD_WIN)
         let assigned = HotKeyPolicy.pack HotKeyPolicy.HOTKEYF_CONTROL (if key=HotKeyPolicy.stepSnapLeftKey then 0x25 else 0x27)
         editor.HotKey <- assigned
         typeof<Bemo.Win32.HotKeyControl>.GetMethod("OnTextChanged", flags).Invoke(editor, [| box EventArgs.Empty |]) |> ignore
         check "editor writes its own key" (root.getObject("HotKeys").Value.getInt32(key) = Some assigned)
         // Serialize and reload through the real Settings reader without touching a file.
         let saved = root.ToString()
         read saved |> ignore
         root <- settings.settingsJson
         view.refresh()
         check "assigned key survives reload and refresh" (editor.HotKey = assigned)
         editor.HotKey <- HotKeyPolicy.noKey
         typeof<Bemo.Win32.HotKeyControl>.GetMethod("OnTextChanged", flags).Invoke(editor, [| box EventArgs.Empty |]) |> ignore
         read (root.ToString()) |> ignore
         root <- settings.settingsJson
         view.refresh()
         check "cleared key survives reload" (editor.HotKey = HotKeyPolicy.noKey)
         if key <> HotKeyPolicy.nextTabKey then check "other shortcut preserved" (root.getObject("HotKeys").Value.getInt32("nextTab") = Some 3623)
         root.getObject("HotKeys").Value.setInt32("nextTab", 3623)
         check "cursor preference preserved" (TabEdgeSettings.snapButtonMoveCursor root)
     // Every shortcut field has the same reset menu, including unassigned defaults.
     for key,control in fields do
         let editor = control :?> Bemo.Win32.HotKeyControl
         let expected = HotKeyPolicy.defaultCode key
         check "reset menu is constructed offscreen" (not (isNull editor.ContextMenuStrip))
         let reset = editor.ContextMenuStrip.Items |> Seq.cast<ToolStripItem> |> Seq.find (fun item -> item.Text.StartsWith(Localization.getString "Reset" + ":"))
         let value = if expected=0 then Localization.getString "HotKeyNone" else Bemo.Win32.HotKeyControl.FormatMenuShortcut(expected,Bemo.Win32.HotKeyControl.UseManaged)
         check "menu shows the actual default" (reset.Text = Localization.getString "Reset" + ":" + value)
         editor.HotKey <- HotKeyPolicy.pack HotKeyPolicy.HOTKEYF_ALT 0x41
         reset.PerformClick()
         check "reset restores field and stored default" (editor.HotKey=expected && root.getObject("HotKeys").Value.getInt32(key)=Some expected)
         root <- Newtonsoft.Json.Linq.JObject.Parse(root.ToString())
         view.refresh()
         check "reset value survives reload" (editor.HotKey=expected)
     if managed && (language = "English" || language = "Japanese") then
         match Environment.GetEnvironmentVariable("WT_SHORTCUT_LAYOUT_IMAGES") with
         | null | "" -> ()
         | outputDirectory ->
             // Restore defaults after the persistence checks for representative previews.
             root <- Newtonsoft.Json.Linq.JObject.Parse("{}")
             view.refresh()
             use bitmap = new Bitmap(panel.Width, panel.Height)
             use graphics = Graphics.FromImage bitmap
             graphics.Clear panel.BackColor
             let rec draw (parent: Control) (origin: Point) =
                 for child in parent.Controls |> Seq.cast<Control> do
                     let at = Point(origin.X + child.Left, origin.Y + child.Top)
                     if child.Width > 0 && child.Height > 0 then
                         use tile = new Bitmap(child.Width, child.Height)
                         child.DrawToBitmap(tile, Rectangle(Point.Empty, tile.Size))
                         graphics.DrawImageUnscaled(tile, at)
                         draw child at
             draw panel Point.Empty
             Directory.CreateDirectory(outputDirectory) |> ignore
             bitmap.Save(Path.Combine(outputDirectory, sprintf "v2-shortcut-%s-%d.png" language (int (scale*100.0))), Imaging.ImageFormat.Png)
     check "host never shown" (not form.Visible)
     printfn "PASS: %s %g%% step defaults, explicit None, and all shortcut reset menus" language (scale*100.0)

for managed in [false;true] do
    Bemo.Win32.HotKeyControl.UseManaged <- managed
    use field = new Bemo.Win32.HotKeyControl(true)
    let mutable changes = 0
    field.HotKeyChanged.Add(fun _ -> changes <- changes+1)
    let input = typeof<Bemo.Win32.HotKeyControl>.GetMethod("SetKeyFromInput",flags)
    for value in [HotKeyPolicy.pack HotKeyPolicy.HOTKEYF_CONTROL 0x4B; HotKeyPolicy.pack (HotKeyPolicy.HOTKEYF_CONTROL ||| HotKeyPolicy.HOTKEYF_EXT) 0x4B; 0] do
        changes <- 0
        input.Invoke(field,[|box value|]) |> ignore
        check "one notification per input transition, including unchanged display text" (changes=1)
    changes <- 0
    field.HotKey <- HotKeyPolicy.pack HotKeyPolicy.HOTKEYF_ALT 0x41
    check "programmatic changes still notify" (changes=1)
printfn "PASS: one HotKeyChanged per input transition"

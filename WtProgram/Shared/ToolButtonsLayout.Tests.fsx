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
let keys = ["ToolButtonsGroupMenu";"ToolButtonsSettings";"ToolButtonsSnapLeft";"ToolButtonsSnapRight";"ToolButtonsSnapUp";"ToolButtonsSnapDown";"ToolButtonsSnapTopLeft";"ToolButtonsSnapTopRight";"ToolButtonsSnapBottomLeft";"ToolButtonsSnapBottomRight";"ToolButtonsSnapMaximize";"ToolButtonsCloseAll"]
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
    check "one twelve-choice list in the control column" (list.Items.Count=12 && content.GetColumnSpan(list)=1 && list.Left >= content.GetColumnWidths().[0])
    check "content fits page" (content.Right <= tabs.SelectedTab.ClientSize.Width && content.Bottom <= tabs.SelectedTab.ClientSize.Height)
    for index in 0..11 do
        list.TopIndex <- index
        let r = list.choiceBounds index
        check "each choice is reachable by scrolling" (r.Top>=0 && r.Bottom<=list.ClientSize.Height)
        check "localized item name" (string list.Items.[index]=Localization.getString keys.[index])
        let size = TextRenderer.MeasureText(string list.Items.[index],list.Font)
        check "item text fits without clipping" (size.Width + SettingsDpi.px 64 <= r.Width && size.Height <= r.Height)
    list.TopIndex <- 9
    let last = list.choiceBounds 11
    let previous = list.choiceBounds 10
    check "separator has its own space" (last.Top-previous.Bottom=SettingsDpi.px 8)
    let beforeSeparator = root.ToString()
    let selected = list.SelectedIndex
    let separatorY = previous.Bottom+SettingsDpi.px 4
    Bemo.WinUserApi.SendMessage(list.Handle,0x0201,IntPtr(1),IntPtr((separatorY <<< 16) ||| 10)) |> ignore
    check "separator cannot select or toggle" (root.ToString()=beforeSeparator && list.SelectedIndex=selected)
    // Tab-style entry selects the first enabled row; Space acts immediately.
    list.SelectedIndex <- -1
    typeof<ToolButtonCheckList>.GetMethod("OnEnter", flags ||| BindingFlags.Public).Invoke(list,[|box EventArgs.Empty|]) |> ignore
    let first = [0..11] |> List.find (fun i -> list.choiceEnabled i)
    check "keyboard entry selects first enabled item" (list.SelectedIndex=first)
    let checkedBefore = list.choiceChecked first
    space list
    check "space works immediately on entry" (list.choiceChecked first <> checkedBefore)
    let accessible = list.AccessibilityObject.GetChild first
    check "accessible checkbox name and role" (accessible.Name=Localization.getString keys.[first] && accessible.Role=AccessibleRole.CheckButton)
    check "accessible checked state" (((accessible.State &&& AccessibleStates.Checked) <> AccessibleStates.None)=list.choiceChecked first)
    space list
    // A click anywhere in the item toggles immediately, even when first selecting it.
    clickRow list 2
    check "single click toggles left snap" (TabEdgeSettings.toolButtons root).snapLeftButton
    list.SelectedIndex <- 3
    space list
    check "space toggles right snap" (TabEdgeSettings.toolButtons root).snapRightButton
    list.SelectedIndex <- 10
    Bemo.WinUserApi.SendMessage(list.Handle,0x100,IntPtr(int Keys.Down),IntPtr.Zero) |> ignore
    check "down crosses separator to close item" (list.SelectedIndex=11)
    Bemo.WinUserApi.SendMessage(list.Handle,0x100,IntPtr(int Keys.Up),IntPtr.Zero) |> ignore
    check "up crosses separator to maximize snap item" (list.SelectedIndex=10)
    // All twelve options obey the same minimum-one rule and persist independently.
    for keep in 0..11 do
        if not (list.choiceChecked keep) then clickRow list keep
        for index in 0..11 do
            if index<>keep && list.choiceChecked index then clickRow list index
        check "only the last checked option is locked" ([0..11] |> List.forall (fun i -> list.choiceEnabled i = (i<>keep)))
        let before = root.ToString()
        clickRow list keep
        list.SelectedIndex <- keep
        space list
        check "last checked option cannot be cleared" (root.ToString()=before && list.choiceChecked keep)
        root <- Newtonsoft.Json.Linq.JObject.Parse(root.ToString())
        view.refresh()
        check "twelve choices reload independently" ([0..11] |> List.forall (fun i -> list.choiceChecked i = (i=keep)))
    let position = content.GetControlFromPosition(1,0) :?> ComboBox
    position.SelectedIndex <- 0
    let hidden = root.ToString()
    clickRow list 0
    space list
    check "hidden choices cannot change" (not list.Enabled && root.ToString()=hidden)
    position.SelectedIndex <- 1
    check "show restores saved selection" (list.choiceChecked 11 && not (list.choiceEnabled 11))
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
    clickRow list 2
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
     for row, key, caption in [5, HotKeyPolicy.stepSnapLeftKey, "StepSnapLeft"; 6, HotKeyPolicy.stepSnapRightKey, "StepSnapRight"; 7, HotKeyPolicy.stepSnapUpKey, "StepSnapUp"; 8, HotKeyPolicy.stepSnapDownKey, "StepSnapDown"; 9, HotKeyPolicy.snapTopLeftKey, "SnapTopLeft"; 10, HotKeyPolicy.snapTopRightKey, "SnapTopRight"; 11, HotKeyPolicy.snapBottomLeftKey, "SnapBottomLeft"; 12, HotKeyPolicy.snapBottomRightKey, "SnapBottomRight"] do
         let label = panel.GetControlFromPosition(0,row)
         let editor = panel.GetControlFromPosition(1,row) :?> Bemo.Win32.HotKeyControl
         check "localized step snap caption" (label.Text = Localization.getString caption)
         check "caption fits" (label.Width >= label.GetPreferredSize(Size.Empty).Width && label.Height >= label.GetPreferredSize(Size.Empty).Height)
         check "scroll extent includes every complete row"
             (scroll.AutoScroll && panel.Height <= scroll.DisplayRectangle.Height &&
              label.Bottom <= panel.ClientSize.Height && editor.Bottom <= panel.ClientSize.Height && editor.Right <= panel.ClientSize.Width)
         check "missing key uses default" (editor.HotKey = HotKeyPolicy.defaultCode key)
         if row <= 8 then check "Win modifier is displayed" (editor.Text.Contains("Win"))
         check "native and policy Win flags agree" (HotKeyPolicy.HOTKEYF_WIN=HotKeyConstants.HOTKEYF_WIN && HotKeyPolicy.MOD_WIN=HotKeyConstants.MOD_WIN)
         let assigned = HotKeyPolicy.pack HotKeyPolicy.HOTKEYF_CONTROL (if row=5 then 0x25 else 0x27)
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
         check "existing shortcut preserved" (root.getObject("HotKeys").Value.getInt32("nextTab") = Some 3623)
         check "cursor preference preserved" (TabEdgeSettings.snapButtonMoveCursor root)
     // Every shortcut field has the same reset menu, including unassigned defaults.
     let numbers = panel.GetControlFromPosition(1,0) :?> TableLayoutPanel
     let fields =
         [for n in 1..9 -> HotKeyPolicy.activateTabKey n, numbers.GetControlFromPosition(((n-1)%3)*2+1,(n-1)/3)] @
         [for row,key in [1,HotKeyPolicy.nextTabKey;2,HotKeyPolicy.prevTabKey;3,HotKeyPolicy.newTabRightKey;4,HotKeyPolicy.closeAllTabsKey;5,HotKeyPolicy.stepSnapLeftKey;6,HotKeyPolicy.stepSnapRightKey;7,HotKeyPolicy.stepSnapUpKey;8,HotKeyPolicy.stepSnapDownKey;9,HotKeyPolicy.snapTopLeftKey;10,HotKeyPolicy.snapTopRightKey;11,HotKeyPolicy.snapBottomLeftKey;12,HotKeyPolicy.snapBottomRightKey] -> key,panel.GetControlFromPosition(1,row)]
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

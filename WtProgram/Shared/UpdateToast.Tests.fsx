// TestRuntime: Framework
// Construct hidden forms only. Never call UpdateToast.show or any update action.
#r "System.Drawing"
#r "System.Windows.Forms"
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
open Newtonsoft.Json.Linq
open Bemo
let check name value = if not value then failwith name
// Synthetic monitor coordinates only; no screen enumeration or visible popup.
let popupBounds anchor direction (size: Size) =
    let point: Point = anchor
    let top = if direction = ToolStripDropDownDirection.BelowLeft then point.Y else point.Y - size.Height
    Rectangle(point.X - size.Width, top, size.Width, size.Height)
for origin in [Point(0, 0); Point(-1600, -900); Point(1600, 200)] do
    let work = Rectangle(origin, Size(1600, 900))
    for size in [Size(300, 40); Size(900, 100); Size(1200, 300); work.Size] do
        for offset in [Point(1500, 650); Point(1500, 870); Point(10, 10); Point(10, 870)] do
            let button = Rectangle(origin.X + offset.X, origin.Y + offset.Y, 28, 28)
            let anchor, direction = UpdateToast.menuPlacement work button size
            check "popup remains on toast monitor" (work.Contains(popupBounds anchor direction size))
let work = Rectangle(0, 0, 1600, 900)
let belowButton = Rectangle(1500, 650, 28, 28)
let anchor, direction = UpdateToast.menuPlacement work belowButton (Size(500, 40))
check "bottom right anchors menu top right" (anchor = Point(belowButton.Right, belowButton.Bottom) && direction = ToolStripDropDownDirection.BelowLeft)
let aboveButton = Rectangle(1500, 870, 28, 28)
let anchorAbove, directionAbove = UpdateToast.menuPlacement work aboveButton (Size(500, 40))
check "top right anchors menu bottom right" (anchorAbove = Point(aboveButton.Right, aboveButton.Top) && directionAbove = ToolStripDropDownDirection.AboveLeft)
let keys = ["OpenAutoUpdateSettingFormat"; "AutoCheckForUpdates"; "AutoUpdateTitle"; "AutoUpdateAvailableFormat"; "UpdateNow"; "UpdateTomorrow"]
let languages = Directory.GetFiles(Path.Combine(__SOURCE_DIRECTORY__, "../Settings/Language"), "*.json") |> Array.filter (fun p -> Path.GetFileNameWithoutExtension p <> "FileList")
check "35 languages" (languages.Length = 35)
let flags = BindingFlags.Instance ||| BindingFlags.NonPublic ||| BindingFlags.Public
// Inspect owned menus without showing them or activating a native window.
let ownedMenu (form: UpdateToastForm) =
    typeof<UpdateToastForm>.GetFields(flags)
    |> Array.collect (fun field ->
        match field.GetValue(form) with
        | :? ResizeArray<IDisposable> as resources -> resources.ToArray()
        | _ -> [||])
    |> Array.pick (function :? ContextMenuStrip as menu -> Some menu | _ -> None)
let opening (menu: ContextMenuStrip) =
    typeof<ToolStripDropDown>.GetMethod("OnOpening", flags).Invoke(menu, [| box (new System.ComponentModel.CancelEventArgs()) |]) |> ignore
let mutable forms = 0
let icon = new Icon(Path.Combine(__SOURCE_DIRECTORY__, "../Resources/Bemo.ico"))
for path in languages do
    let json = JObject.Parse(File.ReadAllText path)
    for key in keys do check ("translation: " + key) (not (isNull json.[key]) && not (String.IsNullOrWhiteSpace(string json.[key])))
    for scale in [1.0; 1.25; 1.5; 2.0] do
        for dark in [false; true] do
            let previous = SettingsDpi.current()
            let message = String.Format(string json.["AutoUpdateAvailableFormat"], "ss_2000.01.02", "ss_2000.01.01")
            let settingsText = String.Format(string json.["OpenAutoUpdateSettingFormat"], string json.["AutoCheckForUpdates"])
            let mutable settingsOpened = 0
            let mutable disabled = false
            let canOpenSettings () = DialogState.canOpenSettings disabled
            check "setting name embedded" (settingsText.Contains(string json.["AutoCheckForUpdates"]))
            check "title omits product" (not ((string json.["AutoUpdateTitle"]).Contains("WindowTabs")))
            check "two version lines" (message.Split('\n').Length = 2)
            use form = UpdateToast.build scale dark icon (string json.["AutoUpdateTitle"]) message (string json.["UpdateNow"]) (string json.["UpdateTomorrow"]) settingsText (string json.["Settings"]) canOpenSettings (fun () -> settingsOpened <- settingsOpened + 1) (fun () -> false) (fun () -> failwith "unexpected update") (fun () -> failwith "unexpected defer")
            check "hidden construction" (not form.Visible && not form.IsHandleCreated)
            check "no title bar" (form.FormBorderStyle = FormBorderStyle.None && not form.ControlBox)
            check "no taskbar" (not form.ShowInTaskbar)
            let cp = typeof<UpdateToastForm>.GetProperty("CreateParams", flags).GetValue(form, null) :?> CreateParams
            check "nonactivating tool window on top" (cp.ExStyle &&& 0x08000088 = 0x08000088)
            check "show without activation" (unbox<bool>(typeof<UpdateToastForm>.GetProperty("ShowWithoutActivation", flags).GetValue(form, null)))
            let buttons = form.Controls |> Seq.cast<Control> |> Seq.choose (function :? Button as b -> Some b | _ -> None) |> Seq.toArray
            check "two actions, settings and close" (buttons.Length = 4)
            let close = form.Controls.["Close"] :?> Button
            let settings = form.Controls.["Settings"] :?> Button
            check "gear left of close" (settings.Right + Dpi.px scale 8 = close.Left && settings.Top = close.Top && settings.Size = close.Size)
            check "app name clear of gear" (form.Controls.["AppName"].Right < settings.Left)
            check "settings accessible name" (settings.AccessibleName = string json.["Settings"])
            check "settings menu role" (settings.AccessibleRole = AccessibleRole.ButtonMenu)
            check "no right click menu" (isNull settings.ContextMenuStrip)
            let menu = ownedMenu form
            menu.MaximumSize <- Size(200, 100)
            let constrainedSize = menu.GetPreferredSize(Size.Empty)
            check "menu measurement respects work area limit" (constrainedSize.Width <= 200 && constrainedSize.Height <= 100)
            menu.MaximumSize <- Size.Empty
            check "single settings item" (menu.Items.Count = 1 && menu.Items.[0].Text = settingsText)
            check "menu matches font" (menu.Font = form.Font)
            if dark then check "dark menu" (menu.BackColor = DarkMode.darkPanel && menu.Items.[0].ForeColor = DarkMode.darkText)
            disabled <- true
            opening menu
            check "disabled program blocks settings" (not menu.Items.[0].Enabled)
            disabled <- false
            let session = DialogState.tryAcquire() |> Option.get
            try
                opening menu
                check "busy dialog blocks settings" (not menu.Items.[0].Enabled)
            finally session.Dispose()
            opening menu
            check "released dialog enables settings" menu.Items.[0].Enabled
            check "opening stays hidden" (not menu.Visible && not form.Visible && not form.IsHandleCreated)
            menu.Items.[0].PerformClick()
            check "settings keeps toast" (settingsOpened = 1 && not form.IsDisposed)
            let update = form.Controls.["Update"] :?> Button
            let defer = form.Controls.["Defer"] :?> Button
            check "tab order" ([settings.TabIndex; close.TabIndex; update.TabIndex; defer.TabIndex] = [0; 1; 2; 3])
            check "close glyph" (close.Text = "×")
            check "equal width side by side" (update.Width = defer.Width && update.Top = defer.Top && update.Right < defer.Left)
            let heading = form.Controls.["Title"]
            let body = form.Controls.["Message"]
            use taller = UpdateToast.build scale dark icon (string json.["AutoUpdateTitle"]) ("Introduction.\n" + message) (string json.["UpdateNow"]) (string json.["UpdateTomorrow"]) settingsText (string json.["Settings"]) canOpenSettings ignore (fun () -> false) ignore ignore
            let measure text = TextRenderer.MeasureText(text, body.Font, Size(body.Width, Int32.MaxValue), TextFormatFlags.WordBreak ||| TextFormatFlags.NoPrefix).Height
            let removedHeight = measure ("Introduction.\n" + message) - measure message
            check "height follows scaled removed line" (removedHeight > 0 && taller.Height - form.Height = removedHeight)
            check "bold title" (heading.Font.Bold && heading.Text = string json.["AutoUpdateTitle"])
            check "vertical order" (close.Bottom < heading.Top && heading.Bottom < body.Top && body.Bottom < update.Top)
            check "app identity" (form.Controls.["AppName"].Text = "WindowTabs" && not (isNull ((form.Controls.["AppIcon"] :?> PictureBox).Image)))
            check "Segoe UI" (form.Font.Name = "Segoe UI")
            for label in [heading; body; form.Controls.["AppName"]] do
                let measured = TextRenderer.MeasureText(label.Text, label.Font, Size(label.Width, Int32.MaxValue), TextFormatFlags.WordBreak ||| TextFormatFlags.NoPrefix)
                check "label text fits" (measured.Height <= label.Height)
                check "label within card" (form.ClientRectangle.Contains label.Bounds)
            check "theme" (form.BackColor = (if dark then DarkMode.darkPanel else Color.FromArgb(243, 243, 243)))
            check "scaled width" (form.Width >= Dpi.px scale 364 - 1)
            check "rounded card" (not (isNull form.Region))
            for button in buttons do
                let measured = TextRenderer.MeasureText(button.Text, button.Font, Size(Int32.MaxValue, Int32.MaxValue), TextFormatFlags.SingleLine ||| TextFormatFlags.NoPrefix)
                check "button text fits" (measured.Width < button.Width - 8 && measured.Height < button.Height - 4)
                check "button within card" (form.ClientRectangle.Contains button.Bounds)
                check "rounded button" (not (isNull button.Region))
                let normal = button.BackColor
                typeof<Control>.GetMethod("OnMouseEnter", flags).Invoke(button, [| box EventArgs.Empty |]) |> ignore
                check "hover color changes" (button.BackColor <> normal)
                typeof<Control>.GetMethod("OnMouseLeave", flags).Invoke(button, [| box EventArgs.Empty |]) |> ignore
                check "hover color restores" (button.BackColor = normal)
            // Create native handles without making the form visible.
            let hwnd = form.Handle
            check "hidden handle" (hwnd <> IntPtr.Zero && not form.Visible)
            let args = [| box (Message.Create(hwnd, 0x21, IntPtr.Zero, IntPtr.Zero)) |]
            typeof<UpdateToastForm>.GetMethod("WndProc", flags).Invoke(form, args) |> ignore
            check "mouse does not activate" ((unbox<Message> args.[0]).Result = nativeint 3)
            check "shared DPI state unchanged" (SettingsDpi.current() = previous)
            // A busy dialog rejects Update without closing the card or invoking actions.
            typeof<Control>.GetMethod("OnClick", flags).Invoke(update, [| box EventArgs.Empty |]) |> ignore
            check "blocked update keeps notification" (not form.IsDisposed)
            // Invoke the hidden close control without making a visible window.
            typeof<Control>.GetMethod("OnClick", flags).Invoke(close, [| box EventArgs.Empty |]) |> ignore
            check "close disposes without update or defer" form.IsDisposed
            check "owned menu disposed" menu.IsDisposed
            forms <- forms + 1
check "existing newer comparison" (UpdateChecker.isNewer "ss_2000.01.01" "ss_2000.01.02")
check "existing equal comparison" (not (UpdateChecker.isNewer "ss_2000.01.01" "ss_2000.01.01"))
check "existing invalid comparison" (not (UpdateChecker.isNewer "invalid" "ss_2000.01.02"))
let mutable updates = 0
let guarded = UpdateToast.build 1.0 false icon "title-1" "message-1" "update" "defer" "settings" "settings-name" (fun () -> true) ignore
                  (fun () -> AutoUpdate.canStartUpdate (DialogState.isBusy()) false)
                  (fun () -> updates <- updates + 1) (fun () -> failwith "unexpected defer")
try
    guarded.Handle |> ignore
    let clickUpdate () =
        typeof<Control>.GetMethod("OnClick", flags).Invoke(guarded.Controls.["Update"], [| box EventArgs.Empty |]) |> ignore
    let session = DialogState.tryAcquire() |> Option.get
    try
        clickUpdate()
        check "real dialog gate keeps toast" (not guarded.IsDisposed && updates = 0)
    finally session.Dispose()
    clickUpdate()
    check "released gate closes and updates once" (guarded.IsDisposed && updates = 1)
finally guarded.Dispose()
let mutable releases = 0
let owner = new UpdateToastForm()
owner.Own({ new IDisposable with member _.Dispose() = releases <- releases + 1 }) |> ignore
let child = new Button()
owner.Controls.Add(child)
let region = new Region(Rectangle(0, 0, 10, 10))
child.Region <- region
owner.Dispose()
owner.Dispose()
check "resources disposed once" (releases = 1 && child.IsDisposed)
let regionDisposed =
    try region.Clone() |> ignore; false
    with :? ArgumentException -> true
check "owned region disposed" regionDisposed
let mutable constructionFailed = false
try
    use unexpected = UpdateToast.build 1.0 false null "title-1" "message-1" "update" "defer" "settings" "settings-name" (fun () -> true) ignore (fun () -> true) ignore ignore
    ()
with :? NullReferenceException -> constructionFailed <- true
check "construction failure propagated" constructionFailed
icon.Dispose()
printfn "Hidden toast construction and language keys: PASS (%d forms)" forms

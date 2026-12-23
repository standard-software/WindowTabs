namespace Bemo
open System
open System.Drawing
open System.Windows.Forms

// Shared system-message-box layout for dialogs and toast notifications.
module DialogClipboard =
    let format title message buttons =
        let rule = String('-', 27)
        let captions = buttons |> List.map (fun caption -> caption + "   ") |> String.concat ""
        // Toasts without buttons leave out the button block instead of an empty one.
        if List.isEmpty buttons then String.Join("\r\n", [| rule; title; rule; message; rule; "" |])
        else String.Join("\r\n", [| rule; title; rule; message; rule; captions; rule; "" |])

// The one way WindowTabs puts a message in front of the user.
//
// The system MessageBox came up BEHIND the settings dialog, which is always
// on top, and still took the focus: the dialog could not be used and the
// message could not be seen. This form follows the dark-mode setting, sits
// on top, is laid out for the monitor it opens on, copies itself with
// Ctrl+C in the system box's layout. Existing dialogs are never dismissed
// to make room for a new request.
module AppDialog =
    let private pending = System.Collections.Generic.Queue<string * string>()
    let mutable private dispatch: ((unit -> unit) -> unit) option = None

    type Buttons =
        | OkOnly
        | OkCancel
        | YesNo

    type DefaultButton =
        | DefaultOk
        | DefaultCancel

    let private darkOn() =
        try
            match Services.settings.root.getBool("EnableDarkMode") with
            | Some(v) -> v
            | None -> false
        with _ -> false

    let private build (owner: IWin32Window option) (placement: (Rectangle * Rectangle * float) option)
                      (title: string) (message: string)
                      (buttons: Buttons) (defaultButton: DefaultButton) (englishButtons: bool) =
        let form = new DpiAwareDialog()
        form.Text <- title
        form.FormBorderStyle <- FormBorderStyle.FixedDialog
        form.MaximizeBox <- false
        form.MinimizeBox <- false
        form.StartPosition <- (if owner.IsSome then FormStartPosition.CenterParent else FormStartPosition.CenterScreen)
        form.TopMost <- true
        form.ShowInTaskbar <- false
        form.KeyPreview <- true

        let label = new Label()
        label.Text <- message
        label.Location <- Point(30, 30)
        label.AutoSize <- true
        form.Controls.Add(label)

        let okBtn = new Button()
        okBtn.Text <- if buttons = YesNo then Localization.getString("Yes") elif englishButtons then "OK" else Localization.getString("OK")
        okBtn.DialogResult <- if buttons = YesNo then DialogResult.Yes else DialogResult.OK
        okBtn.Size <- Size(80, 30)
        form.Controls.Add(okBtn)

        let cancelBtn =
            match buttons with
            | OkCancel | YesNo ->
                let b = new Button()
                b.Text <- if buttons = YesNo then Localization.getString("No") elif englishButtons then "Cancel" else Localization.getString("Cancel")
                b.DialogResult <- if buttons = YesNo then DialogResult.No else DialogResult.Cancel
                b.Size <- Size(80, 30)
                form.Controls.Add(b)
                Some(b)
            | OkOnly -> None

        // Enter takes the default button, Escape the cancelling one (OK when
        // there is only OK, so Escape still closes the box).
        let defaultBtn =
            match defaultButton, cancelBtn with
            | DefaultCancel, Some(c) -> c
            | _ -> okBtn
        form.AcceptButton <- defaultBtn
        form.CancelButton <- (match cancelBtn with Some(c) -> c | None -> okBtn)

        // Ctrl+C copies the box in the system message box's own layout -
        // title, message and button captions between rules of 27 dashes,
        // each caption followed by three spaces, CRLF line ends - so what
        // lands in a bug report looks like what people are used to.
        let clipboardText() =
            let captions = okBtn.Text :: (match cancelBtn with Some(c) -> [c.Text] | None -> [])
            DialogClipboard.format title message captions
        form.KeyDown.Add(fun e ->
            if e.Control && e.KeyCode = Keys.C then
                (try Clipboard.SetText(clipboardText()) with _ -> ())
                e.Handled <- true
                e.SuppressKeyPress <- true)

        // Use the target monitor's scale before the Load handler sizes the box.
        match placement, owner with
        | Some(bounds, _, scale), _ ->
            form.StartPosition <- FormStartPosition.Manual
            form.Location <- bounds.Location
            form.InitializeDpi(scale)
        | None, Some(_) -> form.InitializeDpi(SettingsDpi.current())
        | None, None -> form.InitializeDpi(SettingsDpi.forCursor())

        form.Load.Add(fun _ ->
            // Size the form around the label so multi-byte strings (Japanese,
            // Chinese) fit comfortably, and the buttons under it.
            let margin = SettingsDpi.px 30
            let gap = SettingsDpi.px 10
            let buttonsWidth =
                okBtn.Width + (match cancelBtn with Some(c) -> gap + c.Width | None -> 0)
            let cw = max (max (label.Right + margin) (SettingsDpi.px 360)) (buttonsWidth + 2 * margin)
            let ch = label.Bottom + margin + okBtn.Height + margin
            form.ClientSize <- Size(cw, ch)
            let left = (cw - buttonsWidth) / 2
            let top = label.Bottom + margin
            okBtn.Location <- Point(left, top)
            cancelBtn |> Option.iter (fun c -> c.Location <- Point(left + okBtn.Width + gap, top))
            defaultBtn.Select()
            placement |> Option.iter (fun (bounds, workArea, _) ->
                if form.Width > workArea.Width || form.Height > workArea.Height then
                    form.AutoScroll <- true
                    form.Size <- Size(min form.Width workArea.Width, min form.Height workArea.Height)
                let x = bounds.Left + (bounds.Width - form.Width) / 2
                let y = bounds.Top + (bounds.Height - form.Height) / 2
                form.Location <- Point(
                    max workArea.Left (min x (workArea.Right - form.Width)),
                    max workArea.Top (min y (workArea.Bottom - form.Height)))))

        if darkOn() then
            DarkMode.applyDarkColorsBeforeShow form
            form.HandleCreated.Add(fun _ ->
                try DarkMode.applyDarkThemeBranch15ToForm form true
                with _ -> ())
        form

    let private run (owner: IWin32Window option) title message buttons defaultButton : DialogResult =
        use form = build owner None title message buttons defaultButton false
        match owner with
        | Some(o) -> form.ShowDialog(o)
        | None -> form.ShowDialog()

    /// Used by an update check that already owns a dialog session.
    let showReserved title message buttons defaultButton =
        run None title message buttons defaultButton

    /// Language prompts must remain readable regardless of selection.
    let showReservedEnglishWithButtons title message buttons defaultButton =
        use form = build None None title message buttons defaultButton true
        form.ShowDialog()

    let showReservedEnglish title message =
        showReservedEnglishWithButtons title message OkOnly DefaultOk

    /// A new top-level request is rejected while another dialog is open.
    let show (title: string) (message: string) (buttons: Buttons) (defaultButton: DefaultButton) : DialogResult =
        match DialogState.tryAcquire() with
        | None -> DialogResult.Cancel
        | Some session ->
            use lifetime = session
            run None title message buttons defaultButton

    let private hasPending() = lock pending (fun () -> pending.Count > 0)

    let private drain() =
        if hasPending() then
            match DialogState.tryAcquire() with
            | None -> ()
            | Some session ->
                use lifetime = session
                let title, message = lock pending (fun () -> pending.Dequeue())
                run None title message OkOnly DefaultOk |> ignore

    let private requestDrain() =
        if hasPending() && not (DialogState.isBusy()) then
            let scheduler = lock pending (fun () -> dispatch)
            scheduler |> Option.iter (fun post ->
                try post drain
                with :? InvalidOperationException -> ())

    /// Bind deferred notifications to the main UI thread, not a tab-group
    /// thread that may disappear before the settings dialog is closed.
    let initialize() =
        let invoker = InvokerService.invoker
        let first = lock pending (fun () ->
            if dispatch.IsSome then false
            else
                dispatch <- Some(fun action -> invoker.asyncInvoke action)
                true)
        if first then DialogState.available.Add(fun () -> requestDrain())
        requestDrain()

    /// Preserve informational/error messages until existing dialogs close.
    /// Confirmations are never queued: a delayed restart or exit is unsafe.
    let info (title: string) (message: string) =
        lock pending (fun () -> pending.Enqueue(title, message))
        requestDrain()

    /// A question with OK and Cancel, from the tray menu or a tab strip.
    /// Cancel is the default, so an accidental Enter does nothing.
    let confirm (title: string) (message: string) : bool =
        show title message OkCancel DefaultCancel = DialogResult.OK

    /// A message from INSIDE the settings dialog: owned by it and centred on
    /// it, so it comes up in front and the dialog stays open behind it.
    let showOwned (owner: IWin32Window) (title: string) (message: string) =
        // Owned messages are part of the settings session. ShowDialog disables
        // the parent while the child is open; external entry points stay gated.
        run (Some owner) title message OkOnly DefaultOk |> ignore

    /// A group-button question is ownerless, centred on the supplied bounds.
    /// The dialog gate prevents repeated clicks from queuing another question.
    let confirmAt (bounds: Rectangle) (workArea: Rectangle) (scale: float)
                  (title: string) (message: string) : bool =
        match DialogState.tryAcquire() with
        | None -> false
        | Some session ->
            use lifetime = session
            use form = build None (Some(bounds, workArea, scale)) title message YesNo DefaultCancel false
            form.ShowDialog() = DialogResult.Yes

    /// The owning group stores the form before showing it and handles completion.
    let selectTabsAt bounds workArea scale names edges selected initialChecks anchor anchorEdge onCloseAllButton =
        new CloseTabsDialog(names, bounds, workArea, scale, darkOn(), Localization.getString, edges, selected, initialChecks = initialChecks, ?anchor = anchor, ?anchorEdge = anchorEdge, onCloseAllButton = onCloseAllButton)

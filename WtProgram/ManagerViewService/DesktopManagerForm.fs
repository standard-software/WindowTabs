namespace Bemo
open System
open System.Drawing
open System.IO
open System.Windows.Forms
open System.Threading
open Bemo.Win32.Forms

module DesktopManagerFormState =
    let mutable selectedView = SettingsViewType.ProgramSettings
    let mutable currentForm : Form option = None
    let mutable mutex : Mutex option = None
    let log = SettingsTrace.log

// The settings window is a Form subclass for one reason: WM_DPICHANGED.
//
// The process is Per-Monitor-V2, so when the user drags the dialog onto a
// monitor with a different scale Windows sends WM_DPICHANGED with the new DPI
// and a suggested rectangle, and expects the window to re-lay itself out and
// move there. Nothing does that by default here: .NET Framework 4.7's own
// WinForms high-DPI support is deliberately left switched off (App.config
// declares no System.Windows.Forms.ApplicationConfigurationSection, because
// enabling it would let WinForms scale this dialog a second time on top of
// SettingsDpi, off the system DPI rather than the monitor's). Without this
// handler the window would keep its old physical size - still sharp, but a
// third too small or too large for the monitor it moved to.
//
// The re-scale is applied as a RELATIVE factor (new/old) so a column the user
// has dragged wider keeps its proportion; the metrics SettingsDpi owns
// outright are recomputed absolutely from the new scale, so repeated crossings
// cannot accumulate rounding in them.
type SettingsDialogWindow(initialScale: float) =
    inherit Form()

    let WM_DPICHANGED = 0x02E0
    // Sent only while the user is dragging a border or corner (and by the
    // keyboard Size command), never for a move and never for a size this class
    // assigns itself - which is exactly the distinction the design size needs.
    let WM_SIZING = 0x0214
    let mutable scale = initialScale
    // WM_DPICHANGED arrives again while we move the window into the suggested
    // rectangle if that move crosses a monitor boundary. Re-entering here
    // would scale twice for one physical change.
    let mutable rescaling = false
    let mutable userSizing = false

    member private this.rescale(newScale: float, suggested: Rect) =
        if newScale > 0.0 && newScale <> scale && not rescaling then
#if DEBUG
            let clock = System.Diagnostics.Stopwatch.StartNew()
            let previousScale = scale
#endif
            rescaling <- true
            this.SuspendLayout()
            try
                try
                    SettingsDpi.applyScale this scale newScale
                    scale <- newScale
                with _ -> ()
            finally
                this.ResumeLayout(true)
            // The SIZE is recomputed from the 96-dpi design at the new scale
            // rather than taken from the rectangle Windows suggests. The
            // suggested rectangle is this window's CURRENT size multiplied by
            // the DPI ratio, so it carries any working-area clamp with it:
            // a dialog opened at 175%, where 1400 x 1050 does not fit and is
            // shown as 1400 x 996, became 1000 x 711 at 125% instead of
            // 1000 x 750 and stayed that shape for the rest of its life. See
            // SettingsDpi.setWindowDesign.
            //
            // The suggested POSITION is kept - that is where Windows wants the
            // window, and it is what keeps it under the pointer during a drag -
            // and placeWindow clamps the result back into the monitor, so a
            // size that does not fit the new monitor is still shown whole.
            try SettingsDpi.placeWindow this (Rect(suggested.TL, SettingsDpi.windowSizeAt this newScale))
            with _ -> ()
            rescaling <- false
            // Reassert also queues a pass after WM_DPICHANGED and native layout
            // finish, including fields whose final size did not change.
            SettingsField.reassert this
#if DEBUG
            DesktopManagerFormState.log (sprintf "settings DPI rescale %.2f->%.2f ms=%.1f" previousScale newScale clock.Elapsed.TotalMilliseconds)
#endif

    // A size the user dragged the border to REPLACES the design size, so their
    // choice survives the move to another monitor exactly the way the original
    // design size does. Gated on WM_SIZING so that neither a plain move nor the
    // re-size above can be mistaken for one, and skipped while maximised,
    // where the size is the monitor's rather than one anybody chose.
    override this.OnResizeEnd(e: EventArgs) =
        base.OnResizeEnd(e)
        if userSizing then
            userSizing <- false
            if not rescaling && this.WindowState = FormWindowState.Normal then
                SettingsDpi.adoptWindowSize this scale

    member this.prepareAtCursor() =
        let targetScale = SettingsDpi.forCursor()
        let bounds = SettingsDpi.centeredAt Control.MousePosition.Pt (SettingsDpi.windowSizeAt this targetScale)
        this.rescale(targetScale, bounds)
        SettingsDpi.setCurrent(targetScale)
        SettingsDpi.placeWindow this bounds

    override this.WndProc(m: byref<Message>) =
        if m.Msg = WM_SIZING && not rescaling then userSizing <- true
        if m.Msg = WM_DPICHANGED then
            try
                // wParam packs the new DPI into both halves; lParam points at
                // the rectangle Windows wants the window moved to.
                let dpi = float (int (m.WParam.ToInt64() &&& 0xFFFFL))
                let suggested =
                    if m.LParam = IntPtr.Zero then this.Bounds.Rect
                    else (Runtime.InteropServices.Marshal.PtrToStructure(m.LParam, typeof<RECT>) :?> RECT).Rect
                this.rescale(dpi / Dpi.BaseDpi, suggested)
            with _ -> ()
        base.WndProc(&m)

type DesktopManagerForm() =
    // Compare the saved value at close with the colors this instance was born with.
    let presentationDark = Services.settings.root.getBool("EnableDarkMode").def(false)
    let mutable closePending = false
    let mutable dialogSession: IDisposable option = None
    let releaseSession() =
        let session = dialogSession
        dialogSession <- None
        // A hidden replacement never owns the visible form's session or mutex.
        if session.IsSome then
            DesktopManagerFormState.currentForm <- None
            match DesktopManagerFormState.mutex with
            | Some mutex ->
                DesktopManagerFormState.mutex <- None
                try mutex.ReleaseMutex() with _ -> ()
                mutex.Dispose()
            | None -> ()
        session |> Option.iter (fun value -> value.Dispose())
    // Flip code-path flags BEFORE the views are constructed so child
    // controls are born in their dark-aware variants:
    //  - HotKeyControl: managed (TextBox-based) path instead of comctl32
    //    "msctls_hotkey32" common control.
    //  - DropdownButton: ContextMenuStrip auto-themed with the dark renderer.
    //  - DarkMode.darkModeEnabled: read by DarkModeFactory.makeNodeCheckBox so
    //    NodeCheckBox columns in the Programs tab use the dark variant.
    do
        try
            let darkOn =
                match Services.settings.root.getBool("EnableDarkMode") with
                | Some(value) -> value
                | None -> false
            Bemo.Win32.HotKeyControl.UseManaged <- darkOn
            Bemo.DropdownButton.UseDarkMode <- darkOn
            Bemo.DarkMode.darkModeEnabled <- darkOn
            // Localized "no hotkey set" label. Read here so newly-constructed
            // HotKeyControls use the current language. Localization.getString
            // falls back to the English default "None" when the key is missing.
            Bemo.Win32.HotKeyControl.NoneLabel <- Localization.getString("HotKeyNone")
        with _ -> ()

    // Probe for the monitor the dialog will open on, taken BEFORE the views
    // are built so everything constructed below already sees the right scale.
    //
    // FormStartPosition.CenterScreen used to choose that monitor: for a form
    // with no owner, Form.CenterToScreen centres on the screen under the mouse
    // pointer, which is why the dialog already appears where the tray icon or
    // the tab context menu was clicked. The same probe is used here, and the
    // window is then positioned explicitly - which is also what makes the
    // working-area clamp further down possible.
    let openProbe = Control.MousePosition.Pt
    let openScale = SettingsDpi.forCursor()
    do SettingsDpi.setCurrent(openScale)

    let title = sprintf "WindowTabs Settings (version %s)"  (Services.program.version)
    // Construct every page before the first DPI design snapshot. Mixing
    // controls captured with the form and controls added after Show made a
    // monitor crossing depend on which path had created each page.
#if DEBUG
    let constructionClock = System.Diagnostics.Stopwatch.StartNew()
#endif
    let programView = ProgramView()
    let appearanceView = AppearanceView()
    let tabs = List2([
        programView :> ISettingsView
        appearanceView :> ISettingsView
        appearanceView.colorView
        InteractionView() :> ISettingsView
        GeneralView() :> ISettingsView
        ShortcutKeysView() :> ISettingsView
        WorkspaceView() :> ISettingsView
        SystemView() :> ISettingsView
        ])
    do tabs.iter (fun view -> UIHelper.centerSettingsRows view.control)
#if DEBUG
    do DesktopManagerFormState.log (sprintf "settings pages ms=%.1f" constructionClock.Elapsed.TotalMilliseconds)
#endif
    let tabControl : TabControl = {
        new TabControl() with
            override this.OnKeyDown(e:KeyEventArgs) =
                if (e.KeyData = (Keys.Control ||| Keys.PageDown) ||
                    e.KeyData = (Keys.Control  ||| Keys.PageUp)) then
                    ()
                else
                    base.OnKeyDown(e)
        }

    let isDarkModeEnabled() =
        try
            match Services.settings.root.getBool("EnableDarkMode") with
            | Some(value) -> value
            | None -> false
        with _ -> false

    let form =
        // Held as a plain Form from here on: the subclass exists only to catch
        // WM_DPICHANGED, which is virtual dispatch and needs no cooperation
        // from this side.
        let form = (new SettingsDialogWindow(openScale)) :> Form
        // The window's size in 96-dpi design units. Used twice below - to build
        // the window in design units, and to register what every later scale is
        // computed from - so the two cannot drift apart.
        let designSize = Sz(800, 616)
        tabs.iter <| fun view ->
            let page = TabPage(view.title)
            let control = view.control
            control.Dock <- DockStyle.Fill
            page.Controls.Add(control)
            page.Dock <- DockStyle.Fill
            tabControl.TabPages.Add(page)
        let refreshSystem () =
            if form.Visible && tabControl.SelectedIndex >= 0 then
                tabs.iteri(fun index view ->
                    if index = tabControl.SelectedIndex then
                        match view with
                        | :? SystemView as system -> system.refresh()
                        | _ -> ())
        tabControl.SelectedIndex <- tabs.findIndex(fun tab -> tab.key = DesktopManagerFormState.selectedView)
        tabControl.SelectedIndexChanged.Add(fun _ ->
            if not form.Disposing && not form.IsDisposed && not tabControl.Disposing then
                tabs.iteri(fun index view ->
                    if index = tabControl.SelectedIndex then DesktopManagerFormState.selectedView <- view.key)
            refreshSystem())
        form.VisibleChanged.Add(fun _ -> refreshSystem())
        tabControl.Dock <- DockStyle.Fill
        form.Controls.Add(tabControl)
        form.FormBorderStyle <- FormBorderStyle.SizableToolWindow
        form.Size <- designSize.Size
        form.Text <- title
        form.Icon <- Services.openIcon("Bemo.ico")
        form.TopMost <- true
        // The same size grip as the edit dialogs, drawn over the tab
        // control's corner (SizeGripOverlay in UIHelper). Added before the
        // design snapshot below, so it scales with the rest.
        SizeGripOverlay.attach form
        // Turn the 96-dpi design into device pixels for the monitor the dialog
        // is opening on. Everything the window contains exists by now.
        //
        // It has NOT been laid out, though - the size assignment above only
        // marks the tree dirty, and a TabControl lays out one page anyway - so
        // applyScale starts by laying the window out itself. The second
        // generation left that to WinForms on the grounds that this is the
        // point at which a form auto-scales; it is not, PerformAutoScale runs
        // from OnLayout and handle creation, and the missing layout pass is
        // what turned the dark-mode check box into a 1-px line at 125% and
        // above. See SettingsDpi.settleLayout for the measurements.
        // Snapshot every control's layout constraints as the 96-dpi design
        // NOW - the whole tree was just built from constants and nothing has
        // laid it out, created a handle or scaled it yet. On a machine that
        // signed in on a scaled primary monitor, WinForms runs scaling walks
        // of its own later; a snapshot taken after them read the multiplied
        // values as "design" and every later re-assertion doubled them (the
        // 106-px rows reported from the 175%-primary laptop).
#if DEBUG
        let scaleClock = System.Diagnostics.Stopwatch.StartNew()
#endif
        SettingsDpi.captureLayoutDesigns form
        SettingsDpi.applyScale form 1.0 openScale
#if DEBUG
        DesktopManagerFormState.log (sprintf "settings initial DPI scale=%.2f ms=%.1f" openScale scaleClock.Elapsed.TotalMilliseconds)
#endif
        // Place the window by hand instead of leaving it to CenterScreen.
        //
        // Two reasons. The size has to be CLAMPED to the monitor first -
        // against the FULL monitor rectangle, not the working area: the user
        // accepts the bottom edge lying over the taskbar, and clamping to the
        // ~996-px working area is what cut the 175% dialog to 1400 x 996 and
        // put a scrollbar on every tab. 800 x 616 at 175% is 1400 x 1078,
        // which fits the 1920 x 1080 monitor whole. And Control.Scale sized
        // the frame through AdjustWindowRectEx, which answers for the system
        // DPI rather than the target monitor's, so the exact design size is
        // set here instead. Content that no longer fits a smaller monitor
        // still scrolls: every tab is either an AutoScroll TableLayoutPanel
        // or a TreeViewAdv.
        //
        // The default size is registered as the window's design size BEFORE the
        // clamp, and it is the design size - not the clamped result - that
        // every later monitor change is computed from. Without that, opening
        // on a monitor too short for the dialog left it permanently short on
        // the roomier ones as well.
        form.StartPosition <- FormStartPosition.Manual
        SettingsDpi.setWindowDesign form designSize
        SettingsDpi.placeWindow form
            (SettingsDpi.centeredAt openProbe (SettingsDpi.windowSizeAt form openScale))
        // Branch 16 (dark-mode-16): apply colors during construction so the
        // form is born dark. The full theme (handle-dependent subclasses
        // etc.) is applied just before form.Show() in member this.show()
        // — see below — so the dialog never paints in system colors.
        if isDarkModeEnabled() then
            DarkMode.applyDarkColorsBeforeShow form
        else
            ScaledChoiceGlyph.applyLight form
        FlatDisabledLabel.apply form
        form.FormClosing.Add(fun e ->
            if e.CloseReason = CloseReason.UserClosing && not Services.program.isShuttingDown then
                e.Cancel <- true
                if not closePending then
                    let changed = Services.settings.root.getBool("EnableDarkMode").def(false) <> presentationDark
                    form.Hide()
                    if changed && dialogSession.IsSome then
                        closePending <- true
                        try
                            // Keep the dialog gate until the deferred callback takes
                            // the switch gate. No reopen can race the hidden rebuild.
                            form.BeginInvoke(MethodInvoker(fun () ->
                                try
                                    if not form.IsDisposed && not Services.program.isShuttingDown then
                                        let targetDark = Services.settings.root.getBool("EnableDarkMode").def(false)
                                        let finish = ToastHost.beginChange presentationDark targetDark
                                        try
                                            use _busy = Watchdog.expectBusy 60000
                                            releaseSession()
                                            Services.managerView.preparePresentation()
                                            finish true
                                        with _ -> finish false
                                finally
                                    closePending <- false
                                    releaseSession())) |> ignore
                        with _ ->
                            closePending <- false
                            releaseSession()
                            reraise()
                    else releaseSession())
        form.FormClosed.Add(fun _ -> releaseSession())
        form.Disposed.Add(fun _ -> releaseSession())
        form

    let desktopPin = new SettingsDesktopPin(form, Action<string>(DesktopManagerFormState.log))

    // Acquire the single-instance mutex. If the named mutex already exists
    // (mutexCreated=false), DISPOSE the just-created non-owning handle
    // immediately and leave State.mutex untouched — overwriting it would
    // orphan any existing M1 ownership and re-introduce the already-fixed
    // "dialog won't reopen" class of bugs. Returns true when ownership is
    // successfully acquired and stored.
    let tryAcquireSingleInstanceMutex () =
        let mutexCreated = ref false
        try
            let m = new Mutex(true, "WindowTabsSettingsDialog", mutexCreated)
            if !mutexCreated then
                DesktopManagerFormState.mutex <- Some(m)
                true
            else
                // Another holder exists: don't leak the handle, don't clobber
                // State.mutex.
                try m.Dispose() with _ -> ()
                false
        with _ ->
            // Mutex construction itself failed — fall through to "show
            // anyway" rather than leaving the user with no dialog.
            true

    let mutable prepared = false
    let prepareHidden() =
        if not prepared then
            // Create native controls and theme them without ever showing or
            // activating the top-level window, including at application startup.
            let rec createHandles (control: Control) =
                control.Handle |> ignore
                for child in control.Controls do createHandles child
#if DEBUG
            let clock = System.Diagnostics.Stopwatch.StartNew()
#endif
            createHandles form
#if DEBUG
            DesktopManagerFormState.log (sprintf "settings native handles ms=%.1f" clock.Elapsed.TotalMilliseconds)
            clock.Restart()
#endif
            if isDarkModeEnabled() then DarkMode.applyDarkThemeBranch15ToForm form true
#if DEBUG
            DesktopManagerFormState.log (sprintf "settings native theme ms=%.1f" clock.Elapsed.TotalMilliseconds)
            clock.Restart()
#endif
            SettingsDpi.reassertAfterShow form
            SettingsField.reassert form
#if DEBUG
            DesktopManagerFormState.log (sprintf "settings hidden DPI/fields reassert ms=%.1f" clock.Elapsed.TotalMilliseconds)
#endif
            prepared <- true

    let showFormCommon () =
        // The native controls and theme already exist. Keep the initial
        // WinForms Show-time scaling invisible until metrics are reasserted.
#if DEBUG
        let showClock = System.Diagnostics.Stopwatch.StartNew()
#endif
        prepareHidden()
        tabs.iter(fun view ->
            match view with
            | :? WorkspaceView as workspaces -> workspaces.beginSettingsSession()
            | :? AppearanceView as appearance -> appearance.refresh()
            | :? InteractionView as interaction -> interaction.refresh()
            | :? GeneralView as general -> general.refresh()
            | :? ShortcutKeysView as shortcuts -> shortcuts.refresh()
            | _ -> ())
#if DEBUG
        DesktopManagerFormState.log (sprintf "settings show refresh ms=%.1f" showClock.Elapsed.TotalMilliseconds)
        showClock.Restart()
#endif
        (form :?> SettingsDialogWindow).prepareAtCursor()
#if DEBUG
        DesktopManagerFormState.log (sprintf "settings show cursor DPI/place ms=%.1f" showClock.Elapsed.TotalMilliseconds)
        showClock.Restart()
#endif
        form.Opacity <- 0.0
        try
            form.Show()
            SettingsDpi.reassertAfterShow form
            SettingsField.reassert form
        finally
            if not form.IsDisposed then form.Opacity <- 1.0
#if DEBUG
        DesktopManagerFormState.log (sprintf "settings Show and DPI/fields reassert ms=%.1f" showClock.Elapsed.TotalMilliseconds)
#endif
        form.Activate()
        form.BeginInvoke(MethodInvoker(fun () ->
            if not form.IsDisposed && form.Visible then
                tabs.iter(fun view ->
                    match view with
                    | :? ProgramView as programs -> programs.refresh()
                    | :? WorkspaceView as workspaces -> workspaces.refresh()
                    | _ -> ()))) |> ignore

    member this.preload() = prepareHidden()
    member this.dispose() = form.Dispose()
    member this.isDisposed = form.IsDisposed
    member this.isVisible = form.Visible

    member this.show(session: IDisposable) =
        DesktopManagerFormState.log("show requested")
        if tryAcquireSingleInstanceMutex() then
            dialogSession <- Some session
            DesktopManagerFormState.currentForm <- Some(form)
            try
                showFormCommon()
                DesktopManagerFormState.log(sprintf "show completed visible=%b opacity=%.2f" form.Visible form.Opacity)
            with ex ->
                DesktopManagerFormState.log(sprintf "show failed: %O" ex)
                reraise()

    member this.showView(view, session: IDisposable) =
        if tryAcquireSingleInstanceMutex() then
            dialogSession <- Some session
            let tabIndex = tabs.findIndex(fun tab -> tab.key = view)
            tabControl.SelectedIndex <- tabIndex
            DesktopManagerFormState.currentForm <- Some(form)
            showFormCommon()


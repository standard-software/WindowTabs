namespace Bemo

open System.Windows.Forms

type ManagerViewService() =
    let presentationKey() =
        let root = Services.settings.root
        // Ordinary settings are reloaded into the existing controls before Show.
        // Language and dark mode affect captions and native control types.
        sprintf "%s|%b" Localization.currentLanguage (root.getBool("EnableDarkMode").def(false))

    let mutable cached: (string * DesktopManagerForm) option = None
    let mutable preparing = false
    let getForm() =
        let key = presentationKey()
        match cached with
        | Some(oldKey, form) when oldKey = key && not form.isDisposed ->
#if DEBUG
            DesktopManagerFormState.log "settings cache hit"
#endif
            form
        | old ->
            preparing <- true
            try
#if DEBUG
                let clock = System.Diagnostics.Stopwatch.StartNew()
                DesktopManagerFormState.log "settings cache miss: preparation begin"
#endif
                // Theme changes run after the closing event has returned.
                // Never replace a form while it still owns a visible session.
                if old |> Option.exists(fun (_, form) -> form.isVisible) then
                    invalidOp "Cannot prepare settings while the old form is visible."
                let form = DesktopManagerForm()
                try
#if DEBUG
                    DesktopManagerFormState.log (sprintf "settings construction ms=%.1f" clock.Elapsed.TotalMilliseconds)
                    clock.Restart()
#endif
                    form.preload()
#if DEBUG
                    DesktopManagerFormState.log (sprintf "settings hidden preparation ms=%.1f" clock.Elapsed.TotalMilliseconds)
                    clock.Restart()
#endif
                    // Keep the old hidden form until the replacement is ready.
                    old |> Option.iter(fun (_, previous) -> previous.dispose())
#if DEBUG
                    DesktopManagerFormState.log (sprintf "settings dispose old ms=%.1f" clock.Elapsed.TotalMilliseconds)
#endif
                    cached <- Some(key, form)
                    form
                with _ ->
                    form.dispose()
                    reraise()
            finally
                preparing <- false

    // The thread this service - and with it the settings form it caches - was
    // created on. ApplicationExit is process-wide and fires on whichever
    // thread's message loop is ending, and WindowTabs runs several: one per tab
    // group (Invoker) and one for the caption-drag hook. Disposing the form
    // from any of those destroys a window from a foreign thread, which throws
    // "Cross-thread operation not valid" under a debugger and is invalid even
    // when the check is off. The owner handles this event when possible;
    // Program.run also disposes explicitly, since the last loop can belong
    // to the caption worker and ApplicationExit is not an owner-thread signal.
    let ownerThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId

    do Application.ApplicationExit.Add(fun _ ->
      if System.Threading.Thread.CurrentThread.ManagedThreadId = ownerThreadId then
#if DEBUG
        DesktopManagerFormState.log "shutdown: cached settings disposal begin"
#endif
        cached |> Option.iter(fun (_, form) -> form.dispose())
        cached <- None
#if DEBUG
        DesktopManagerFormState.log "shutdown: cached settings disposal complete"
#endif
        ())

    let showSettings show =
        if not preparing && not Services.program.isDisabled then
#if DEBUG
            let gateClock = System.Diagnostics.Stopwatch.StartNew()
#endif
            let session = DialogState.tryAcquire()
#if DEBUG
            DesktopManagerFormState.log (sprintf "settings gate ms=%.1f acquired=%b" gateClock.Elapsed.TotalMilliseconds session.IsSome)
#endif
            match session with
            | None -> ()
            | Some session ->
                try
#if DEBUG
                    let timing = SettingsTiming.beginRun Services.program.version
#endif
                    let form = getForm()
#if DEBUG
                    timing.Mark("constructed")
#endif
                    show form session
#if DEBUG
                    timing.Mark("shown")
                    timing.Mark(sprintf "dpi=%.2f" (SettingsDpi.current()))
                    timing.Flush()
                    match DesktopManagerFormState.currentForm with
                    | Some visibleForm ->
                        if SettingsTiming.enabled() then visibleForm.Update()
                        timing.Mark("form-painted")
                        visibleForm.BeginInvoke(MethodInvoker(fun () ->
                            timing.Mark("ui-callback-after-show")
                            timing.Flush())) |> ignore
                    | None -> ()
#endif
                    if DesktopManagerFormState.currentForm.IsNone then session.Dispose()
                with _ ->
                    cached |> Option.iter(fun (_, form) -> form.dispose())
                    cached <- None
                    session.Dispose()
                    reraise()

    member _.dispose() =
        cached |> Option.iter(fun (_, form) -> form.dispose())
        cached <- None

    member this.preload() =
#if DEBUG
        let clock = System.Diagnostics.Stopwatch.StartNew()
        use process = System.Diagnostics.Process.GetCurrentProcess()
        let initialBytes = process.PrivateMemorySize64
        let initialHandles = process.HandleCount
#endif
        try
            getForm() |> ignore
            DesktopManagerFormState.log "settings preloaded hidden"
#if DEBUG
            process.Refresh()
            DesktopManagerFormState.log (sprintf "preload ms=%.1f privateBytesDelta=%d handlesDelta=%d gateBusy=%b"
                clock.Elapsed.TotalMilliseconds (process.PrivateMemorySize64 - initialBytes)
                (process.HandleCount - initialHandles) (DialogState.isBusy()))
#endif
        with ex ->
            DesktopManagerFormState.log (sprintf "settings preload failed: %O" ex)

    // The settings dialog used to be built inside Dpi.withUnawareContext,
    // which made Windows lay it out in 96-dpi units and bitmap-stretch the
    // whole window on a scaled monitor. Sizes stayed consistent that way, at
    // the price of the blur this version removes.
    //
    // It is now built on the process's ordinary Per-Monitor-V2 thread and
    // scaled explicitly by SettingsDpi (Shared/Dpi.fs), so it renders on the
    // monitor's own pixel grid. The two failures the old comment warned about
    // - clipped labels, overlapping columns - come from scaling the FONT
    // without scaling the layout; SettingsDpi scales both by the same factor,
    // plus the metrics WinForms' own scaling walk cannot reach (the TreeViewAdv
    // font and geometry, ToolStrip image sizes, owner-drawn item heights).
    //
    // The one thing that must NOT move to the aware coordinate space is the
    // workspace save / restore, whose rectangles are persisted to settings.json
    // and have to stay comparable with what earlier versions wrote. That is now
    // a two-call unaware island inside WorkspaceModel rather than a
    // dialog-wide one - see WorkspaceModel.createWorkspace / restoreWorkspace.
    interface IManagerView with
        member x.preparePresentation() =
            // Language changes own the dialog gate. Theme changes own the switch
            // gate and run after the old settings form has finished closing.
            // Hidden preparation must not acquire the gate again.
            if not preparing then getForm() |> ignore

        member x.show() =
            DesktopManagerFormState.log("manager show requested")
            showSettings (fun form session -> form.show(session))

        member x.show(view) =
            showSettings (fun form session -> form.showView(view, session))

        // User close hides the cached form and releases its visible session.
        member x.close() =
            match DesktopManagerFormState.currentForm with
            | Some form -> (try form.Close() with _ -> ())
            | None -> ()

        member x.toggle() =
            match DesktopManagerFormState.currentForm with
            | Some form when form.Visible -> (x :> IManagerView).close()
            | _ -> (x :> IManagerView).show()

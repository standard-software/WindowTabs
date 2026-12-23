namespace Bemo
open System
#if DEBUG
#nowarn "0044" // Obsolete thread suspension APIs are used only for freeze diagnostics.
#endif
open System.Windows.Forms
open System.Reflection
open Newtonsoft.Json.Linq
open System.Diagnostics
open System.IO
open System.Net
open System.Threading
open Microsoft.Win32

// Auto-update: checks the GitHub releases of this repository and installs a
// newer release on request. The MSI install is detected by comparing the exe
// folder with the InstallPath the installer writes to HKCU; anything else
// (the portable zip, dev builds) uses the zip overwrite flow.
module UpdateChecker =
    let private releaseApiUrl = "https://api.github.com/repos/standard-software/WindowTabs/releases/latest"

    type ReleaseInfo = {
        tag: string
        msiUrl: string option
        zipUrl: string option
    }

    let isNewer = UpdateVersion.isNewer

    let private newWebClient() =
        // GitHub requires TLS 1.2+, which .NET Framework does not enable by default
        ServicePointManager.SecurityProtocol <- ServicePointManager.SecurityProtocol ||| SecurityProtocolType.Tls12
        let wc = new WebClient()
        wc.Headers.Add("User-Agent", "WindowTabs")
        wc

    let waitForResponse timeoutMs (response: System.Threading.Tasks.Task<string>) =
        if not (response.Wait(timeoutMs: int)) then
            raise (TimeoutException("Update check response timed out."))
        response.Result

    let fetchLatestRelease() =
        use wc = newWebClient()
        // Bound the entire response, including a stalled or trickling body.
        // Waiting happens on the worker thread, never on the UI thread.
        let response = wc.DownloadStringTaskAsync(Uri(releaseApiUrl))
        let body =
            try waitForResponse 15000 response
            with :? TimeoutException ->
                wc.CancelAsync()
                reraise()
        let json = JObject.Parse(body)
        let assetUrl (name: string) =
            match json.["assets"] with
            | :? JArray as assets ->
                assets
                |> Seq.tryPick (fun a ->
                    let o = a :?> JObject
                    if String.Equals(o.["name"].ToString(), name, StringComparison.OrdinalIgnoreCase)
                    then Some(o.["browser_download_url"].ToString())
                    else None)
            | _ -> None
        {
            tag = json.["tag_name"].ToString()
            msiUrl = assetUrl "WtSetup.msi"
            zipUrl = assetUrl "WindowTabs.zip"
        }

    let appDir() = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)

    let isMsiInstall() =
        try
            use key = Registry.CurrentUser.OpenSubKey(@"Software\WindowTabs")
            match key with
            | null -> false
            | key ->
                match key.GetValue("InstallPath") with
                | :? string as installPath when installPath <> "" ->
                    let norm (p: string) = p.Trim().TrimEnd('\\').ToLowerInvariant()
                    norm installPath = norm (appDir())
                | _ -> false
        with _ -> false

    let download (url: string) =
        let dest = Path.Combine(Path.GetTempPath(), "WindowTabsUpdate_" + Path.GetFileName(Uri(url).LocalPath))
        use wc = newWebClient()
        wc.DownloadFile(url, dest)
        dest

    // The installer closes the running WindowTabs itself (util:CloseApplication)
    // and offers to relaunch it when done.
    let installMsi (msiPath: string) =
        Process.Start("msiexec.exe", sprintf "/i \"%s\"" msiPath) |> ignore

    // Overwrite-in-place update for the portable zip: a detached PowerShell
    // waits for this process to exit, extracts the zip over the app folder
    // and restarts WindowTabs.
    let installZipAndExit (zipPath: string) =
        let extractDir = zipPath + ".extracted"
        let exePath = Path.Combine(appDir(), "WindowTabs.exe")
        let pid = Process.GetCurrentProcess().Id
        let command =
            sprintf "Wait-Process -Id %d -ErrorAction SilentlyContinue; Start-Sleep -Seconds 1; Expand-Archive -LiteralPath '%s' -DestinationPath '%s' -Force; Copy-Item -Path '%s\\*' -Destination '%s' -Recurse -Force; Start-Process -FilePath '%s'"
                pid zipPath extractDir extractDir (appDir()) exePath
        let psi = ProcessStartInfo()
        psi.FileName <- "powershell.exe"
        psi.Arguments <- sprintf "-NoProfile -ExecutionPolicy Bypass -Command \"%s\"" command
        psi.WindowStyle <- ProcessWindowStyle.Hidden
        psi.CreateNoWindow <- true
        Process.Start(psi) |> ignore
        Services.program.shutdown()

type NotifyIconPlugin() as this =
    let Cell = CellScope()
    let updateTimer = new System.Windows.Forms.Timer()
    let random = Random()
    let mutable updateToast: Guid option = None
#if DEBUG
    let mutable fakeUpdateChecked = false
#endif
    let mutable checking = false
    let mutable updating = false
    let mutable disposed = false

    member private this.closeUpdateToast() =
        let toast = updateToast
        updateToast <- None
        toast |> Option.iter ToastHost.close

    member private this.autoCheckForUpdates() =
        try
            let settings = Services.settings.root
            let enabled = settings.getBool("AutoCheckForUpdates") |> Option.defaultValue true
            if not enabled then this.closeUpdateToast()
            let deferred = settings.getString("UpdateDeferredDate") |> Option.defaultValue ""
            let mutable current = Services.program.version
            let mutable roll = random.Next(10)
            let mutable forceFake = false
#if DEBUG
            let fakeTag = Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_FAKE_UPDATE_TAG")
            forceFake <- not fakeUpdateChecked && not (String.IsNullOrWhiteSpace fakeTag)
            let version = Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_UPDATE_VERSION")
            if not (String.IsNullOrWhiteSpace version) then current <- version
            if Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_UPDATE_ALWAYS") = "1" then roll <- 0
#endif
            if not disposed && not checking && AutoUpdate.canRunAutomatic updating && ((forceFake && updateToast.IsNone) || AutoUpdate.shouldCheck enabled deferred DateTime.Now current updateToast.IsSome roll) then
#if DEBUG
                if forceFake then fakeUpdateChecked <- true
#endif
                checking <- true
                try
                    let invoker = InvokerService.invoker
                    ThreadHelper.queueBackground <| fun () ->
                        let release =
                            try
#if DEBUG
                                let path = Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_UPDATE_JSON")
                                if forceFake then
                                    Some ({ tag = fakeTag; msiUrl = None; zipUrl = None }: UpdateChecker.ReleaseInfo)
                                else
                                  if not (String.IsNullOrWhiteSpace path) then
                                    let json = JObject.Parse(File.ReadAllText(path))
                                    let asset name =
                                        match json.["assets"] with
                                        | :? JArray as assets ->
                                            assets |> Seq.tryPick (fun item ->
                                                if String.Equals(string item.["name"], name, StringComparison.OrdinalIgnoreCase) then
                                                    Some(string item.["browser_download_url"])
                                                else None)
                                        | _ -> None
                                    Some ({ tag = json.["tag_name"].ToString(); msiUrl = asset "WtSetup.msi"; zipUrl = asset "WindowTabs.zip" }: UpdateChecker.ReleaseInfo)
                                  else
#endif
                                    Some(UpdateChecker.fetchLatestRelease())
                            with _ -> None
                        invoker.asyncInvoke <| fun () ->
                            checking <- false
                            try
                                if not disposed && AutoUpdate.canRunAutomatic updating then
                                    // Recheck after the worker finishes: settings or the local date may have changed.
                                    let latestSettings = Services.settings.root
                                    let enabled = latestSettings.getBool("AutoCheckForUpdates") |> Option.defaultValue true
                                    let deferred = latestSettings.getString("UpdateDeferredDate") |> Option.defaultValue ""
                                    match release with
                                    | Some info when (forceFake && updateToast.IsNone) || AutoUpdate.shouldNotify UpdateChecker.isNewer enabled deferred DateTime.Now current updateToast.IsSome info.tag ->
                                        let dark = latestSettings.getBool("EnableDarkMode") |> Option.defaultValue false
                                        let screen = Screen.PrimaryScreen
                                        let scale = Dpi.scaleForPoint(Pt(screen.Bounds.Left, screen.Bounds.Top))
                                        let update () =
#if DEBUG
                                            if Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_UPDATE_NOOP") = "1" then
                                                DesktopManagerFormState.log "auto update: debug update action suppressed"
                                            else
#endif
                                                this.startUpdate info
                                        let defer () =
                                            let json = Services.settings.root
                                            json.setString("UpdateDeferredDate", AutoUpdate.dateKey DateTime.Now)
                                            Services.settings.root <- json
                                        let message = String.Format(Localization.getString("AutoUpdateAvailableFormat"), info.tag, current)
                                        let title = Localization.getString("AutoUpdateTitle")
                                        let updateText, deferText = Localization.getString("UpdateNow"), Localization.getString("UpdateTomorrow")
                                        let settingsText = String.Format(Localization.getString("OpenAutoUpdateSettingFormat"), Localization.getString("AutoCheckForUpdates"))
                                        let settingsName = Localization.getString("Settings")
                                        let copyText, moreOptions = Localization.getString("CopyText"), Localization.getString("MoreOptions")
                                        let invoke action () = invoker.tryAsyncInvoke(fun () -> if not disposed && not (DialogState.isSwitching()) then action()) |> ignore
                                        let toastId = Guid.NewGuid()
                                        let ended() = invoker.tryAsyncInvoke(fun () -> if updateToast = Some toastId then updateToast <- None) |> ignore
                                        let build() =
                                            use icon = Services.openIcon("Bemo.ico")
                                            let canUpdate() = AutoUpdate.canStartUpdate (DialogState.isBusy()) (System.Threading.Volatile.Read(&updating))
                                            let canOpenSettings() = DialogState.canOpenSettings Services.program.isDisabled
                                            let openSettings() =
                                                if canOpenSettings() then Services.managerView.show(SettingsViewType.GeneralSettings)
                                            let form = UpdateToast.build scale dark icon title message updateText deferText settingsText settingsName copyText moreOptions canOpenSettings (invoke openSettings) canUpdate (invoke update) (invoke defer)
                                            form
                                        updateToast <- ToastHost.show toastId build screen.WorkingArea scale ended
                                    | _ -> ()
                            with _ -> ()
                with _ -> checking <- false
        with _ -> ()

    member private this.startAutoUpdateTimer() =
        let mutable interval = 3600000
#if DEBUG
        match Int32.TryParse(Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_UPDATE_INTERVAL_SECONDS")) with
        | true, seconds when seconds > 0 && seconds <= Int32.MaxValue / 1000 -> interval <- seconds * 1000
        | _ -> ()
#endif
#if DEBUG
        let recurringInterval = interval
        if not (String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_FAKE_UPDATE_TAG"))) then interval <- 10000
#else
        let recurringInterval = interval
#endif
        updateTimer.Interval <- interval
        updateTimer.Tick.Add(fun _ -> updateTimer.Interval <- recurringInterval; this.autoCheckForUpdates())
        updateTimer.Start()

    member this.icon = Cell.cacheProp this <| fun() ->
        let notifyIcon = new NotifyIcon()
        notifyIcon.Visible <- true
        notifyIcon.Text <- "WindowTabs version " + Services.program.version
        notifyIcon.Icon <- Services.openIcon("Bemo.ico")
        let contextMenu = new ContextMenu()

        // Apply dark mode setting and update menu texts when menu is about to be shown
        contextMenu.Popup.Add <| fun _ ->
            let dialogBusy = DialogState.isBusy()
            let darkModeEnabled =
                try
                    let json = Services.settings.root
                    match json.getBool("EnableDarkMode") with
                    | Some(value) -> value
                    | None -> false
                with | _ -> false
            DarkMode.setDarkModeForMenus(darkModeEnabled)

            // Update all menu item texts by checking their Tags
            for i in 0 .. contextMenu.MenuItems.Count - 1 do
                let menuItem = contextMenu.MenuItems.[i]
                match menuItem.Tag with
                | :? string as tag ->
                    match tag with
                    | "Settings" -> menuItem.Text <- Localization.getString("Settings")
                    | "CheckForUpdates" -> menuItem.Text <- Localization.getString("CheckForUpdates")
                    | "Language" ->
                        menuItem.Text <- Localization.getString("Language")
                        // Update language menu checkmarks using current language from Localization module
                        let currentLanguage = Localization.currentLanguage

                        for j in 0 .. menuItem.MenuItems.Count - 1 do
                            let langItem = menuItem.MenuItems.[j]
                            // Get language name from Tag (stored without .json extension)
                            match langItem.Tag with
                            | :? string as langName ->
                                langItem.Checked <- (currentLanguage = langName)
                                langItem.Enabled <- not dialogBusy && not (currentLanguage = langName)
                            | _ -> ()
                    | "Disable" ->
                        menuItem.Text <- Localization.getString("Disable")
                        // Update checkbox state
                        menuItem.Checked <- Services.program.isDisabled
                    | "RestartWindowTabs" -> menuItem.Text <- Localization.getString("RestartWindowTabs")
                    | "CloseWindowTabs" -> menuItem.Text <- Localization.getString("CloseWindowTabs")
                    | _ -> ()
                | _ -> ()

            // Block all tray commands while a dialog session is active.
            for i in 0 .. contextMenu.MenuItems.Count - 1 do
                let menuItem = contextMenu.MenuItems.[i]
                match menuItem.Tag with
                | :? string as tag ->
                    menuItem.Enabled <- DialogState.canUseTrayCommand tag Services.program.isDisabled
                | _ -> ()

        notifyIcon.ContextMenu <- contextMenu
        notifyIcon.DoubleClick.Add <| fun _ ->
            if not (DialogState.isBusy()) then Services.managerView.show()
        notifyIcon

    member this.contextMenuItems = this.icon.ContextMenu.MenuItems

    member this.addItem(text, handler) =
        this.contextMenuItems.Add(text, EventHandler(fun obj (e:EventArgs) -> handler())) |> ignore

    member this.onNewVersion() =
        this.icon.ShowBalloonTip(
            1000,
            "A new version is available.",
            "Please visit windowtabs.com to download the latest version.",
            ToolTipIcon.Info
        )

    // Check the latest GitHub release and report the result. Only invoked
    // from the tray-menu item; automatic checks use the same release reader.
    member this.checkForUpdates() =
        match DialogState.tryAcquire() with
        | None -> ()
        | Some session ->
            try
                let show message buttons defaultButton =
                    AppDialog.showReserved "WindowTabs" message buttons defaultButton
                let invoker = InvokerService.invoker
                let currentVersion = Services.program.version
                ThreadHelper.queueBackground <| fun() ->
                    let release = try Some(UpdateChecker.fetchLatestRelease()) with _ -> None
                    invoker.asyncInvoke <| fun() ->
                        let mutable install = None
                        try
                            match release with
                            | None ->
                                show (Localization.getString("UpdateCheckFailed")) AppDialog.OkOnly AppDialog.DefaultOk |> ignore
                            | Some(release) ->
                                if UpdateChecker.isNewer currentVersion release.tag then
                                    let message = String.Format(Localization.getString("UpdateAvailableFormat"), release.tag)
                                    if show message AppDialog.OkCancel AppDialog.DefaultCancel = DialogResult.OK then
                                        install <- Some release
                                else
                                    show (String.Format(Localization.getString("UpdateUpToDateFormat"), currentVersion)) AppDialog.OkOnly AppDialog.DefaultOk |> ignore
                        finally
                            session.Dispose()
                        install |> Option.iter this.startUpdate
            with _ ->
                session.Dispose()
                reraise()

    member this.startUpdate(release: UpdateChecker.ReleaseInfo) =
        if not updating then
            updating <- true
            try
                // Dismiss on the toast owner; preserve an exit already in progress.
                updateToast |> Option.iter ToastHost.dismiss
                let invoker = InvokerService.invoker
                let finish = ToastHost.beginDownload release.tag
                let download() =
                  let useMsi = UpdateChecker.isMsiInstall()
                  match (if useMsi then release.msiUrl else release.zipUrl) with
                  | None ->
                      updating <- false
                      finish false
                  | Some(url) ->
                      ThreadHelper.queueBackground <| fun() ->
                          let downloaded = try Some(UpdateChecker.download url) with _ -> None
                          invoker.asyncInvoke <| fun() ->
                              try
                                  match downloaded with
                                  | None ->
                                      updating <- false
                                      finish false
                                  | Some(path) ->
                                      if useMsi then
                                          UpdateChecker.installMsi path
                                          // The wizard can be cancelled; allow another attempt.
                                          updating <- false
                                      else UpdateChecker.installZipAndExit path
                                      finish true
                              with _ ->
                                  updating <- false
                                  finish false
                                  reraise()
#if DEBUG
                let fakeTag = Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_FAKE_UPDATE_TAG")
                let fake = not (String.IsNullOrWhiteSpace fakeTag) && release.tag = fakeTag && release.msiUrl.IsNone && release.zipUrl.IsNone
                if fake then
                    ThreadHelper.queueBackground <| fun () ->
                        Threading.Thread.Sleep(3000)
                        let success = Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_FAKE_DOWNLOAD") <> "fail"
                        invoker.asyncInvoke <| fun () ->
                            finish success
                            updating <- false
                else download()
#else
                download()
#endif
            with _ -> updating <- false; reraise()

    // Restart application using normal shutdown
    member this.restartApplication() =
        let exePath = Assembly.GetExecutingAssembly().Location
        // The replacement waits for this process to finish native cleanup.
        use current = Process.GetCurrentProcess()
        let startInfo = ProcessStartInfo(exePath)
        startInfo.UseShellExecute <- false
        startInfo.WorkingDirectory <- Path.GetDirectoryName(exePath)
        startInfo.Arguments <- Watchdog.shutdownRestartArguments current.Id (current.StartTime.ToUniversalTime().Ticks)
#if DEBUG
        startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_SHUTDOWN_AFTER_MS")
        startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_SHUTDOWN_STALL_MS")
        startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_SETTINGS_PIN_BLOCK_MS")
        startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_FAKE_UPDATE_TAG")
        startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_FAKE_DOWNLOAD")
        startInfo.EnvironmentVariables.Remove("WINDOWTABS_DEBUG_FAKE_WRITE_FAIL")
#endif
        try
            Process.Start(startInfo) |> ignore
            Services.program.shutdown()
        with
        | ex -> AppDialog.info "Error" ex.Message

    // Returns list of (displayName, fileName) tuples (supports JSONC format with comments).
    //
    // The list says which languages the menu shows. The shipped one is under
    // <exe>\Settings\Language; a FileList.json under
    // %APPDATA%\WindowTabs\Settings\Language replaces it whole, which is how a
    // user shows only the languages they want as much as how they add one.
    // An entry whose file exists in neither place is left out: a menu item
    // that does nothing is worse than no item.
    member this.getLanguageListFromFileList() : (string * string) list =
        try
            match UserOverrides.loadArray UserOverrides.languageDir "FileList.json" with
            | Some(arr) ->
                arr
                |> Seq.choose (fun t ->
                    let obj = t :?> JObject
                    let name = obj.["name"].ToString()
                    let file = obj.["fileName"].ToString()
                    if UserOverrides.exists UserOverrides.languageDir file
                    then Some(name, file.Replace(".json", ""))
                    else None)
                |> Seq.toList
            | None ->
                // No FileList.json anywhere - return empty list
                []
        with
        | _ -> []

    member this.createLanguageMenu() =
        // Load language list from FileList.json
        let languages = this.getLanguageListFromFileList()

        // If language list is empty, return None (hide Language menu)
        if languages.IsEmpty then
            None
        else
            let languageMenu = new MenuItem(Localization.getString("Language"))
            let currentLanguage = Localization.currentLanguage

            for (displayName, fileName) in languages do
                let langItem = new MenuItem(displayName)
                langItem.Checked <- (currentLanguage = fileName)
                langItem.Enabled <- not (currentLanguage = fileName)
                langItem.Tag <- box(fileName)  // Store fileName (without .json) in Tag for language switching
                langItem.Click.Add <| fun _ -> this.changeLanguage(displayName, fileName)
                languageMenu.MenuItems.Add(langItem) |> ignore

            Some(languageMenu)

    member this.changeLanguage(displayName, fileName) =
        match DialogState.tryAcquire() with
        | None -> ()
        | Some session ->
            use lifetime = session
            let confirmed =
                AppDialog.showReservedEnglishWithButtons "WindowTabs" (sprintf "Change the language to %s?" displayName)
                    AppDialog.OkCancel AppDialog.DefaultOk = DialogResult.OK
            if confirmed then
              let finish = ToastHost.beginLanguageChange displayName
              try
                use _busy = Watchdog.expectBusy 60000
                let json = Services.settings.root
                json.["language"] <- JToken.FromObject(fileName)
                Services.settings.root <- json
                if Services.settings.root.getString("language") <> Some fileName then failwith "The setting was not saved."
#if DEBUG
                let languageClock = System.Diagnostics.Stopwatch.StartNew()
#endif
                Localization.setLanguage(fileName)
#if DEBUG
                DesktopManagerFormState.log (sprintf "language load and notifications ms=%.1f" languageClock.Elapsed.TotalMilliseconds)
#endif
                Services.managerView.preparePresentation()
                finish true
              with ex ->
#if DEBUG
                System.Diagnostics.Debug.WriteLine(ex.Message)
#endif
                finish false

    interface IPlugin with
        member this.init() =
            Watchdog.initializeCrashRestart()
            AppDialog.initialize()
            this.startAutoUpdateTimer()
            let notifyIcon = this.icon
            PortableSettings.writeFailed.Publish.Add ToastHost.showFailure
            PortableSettings.writeNotificationReady()
#if DEBUG
            if Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_FAKE_WRITE_FAIL") = "1" then
                let timer = new System.Windows.Forms.Timer(Interval = 30000)
                timer.Tick.Add(fun _ ->
                    timer.Stop()
                    timer.Dispose()
                    if not disposed then PortableSettings.writeFailed.Trigger("PortableWriteFailed"))
                timer.Start()
#endif
            let contextMenu = notifyIcon.ContextMenu

            // Create menu items
            // Non-clickable caption showing the running version
            let versionMenuItem = new MenuItem("version " + Services.program.version)
            versionMenuItem.Enabled <- false
            this.contextMenuItems.Add(versionMenuItem) |> ignore

            this.contextMenuItems.Add("-") |> ignore

            let settingsMenuItem = new MenuItem(Localization.getString("Settings"))
            settingsMenuItem.Click.Add <| fun _ -> Services.managerView.show()
            settingsMenuItem.Tag <- box("Settings")
            // Bold: matches the tray icon double-click default action
            settingsMenuItem.DefaultItem <- true
            this.contextMenuItems.Add(settingsMenuItem) |> ignore

            // Only add Language menu if FileList.json exists and is not empty
            match this.createLanguageMenu() with
            | Some(languageMenu) ->
                languageMenu.Tag <- box("Language")
                this.contextMenuItems.Add(languageMenu) |> ignore
            | None -> ()

            //this.addItem(Localization.getString("Feedback"), Forms.openFeedback) // 404 Not Found.
            this.contextMenuItems.Add("-") |> ignore

            let disableMenuItem = new MenuItem(Localization.getString("Disable"))
            disableMenuItem.Click.Add <| fun _ ->
                if not (DialogState.isBusy()) then
                    let newState = not Services.program.isDisabled
                    Services.program.setDisabled(newState)
            disableMenuItem.Tag <- box("Disable")
            this.contextMenuItems.Add(disableMenuItem) |> ignore

            this.contextMenuItems.Add("-") |> ignore

            let updateMenuItem = new MenuItem(Localization.getString("CheckForUpdates"))
            updateMenuItem.Click.Add <| fun _ -> this.checkForUpdates()
            updateMenuItem.Tag <- box("CheckForUpdates")
            this.contextMenuItems.Add(updateMenuItem) |> ignore

            // Both ask first: a slip on the tray menu would otherwise take
            // every tab strip down with it. Cancel is the default.
            let restartMenuItem = new MenuItem(Localization.getString("RestartWindowTabs"))
            restartMenuItem.Click.Add <| fun _ ->
                if AppDialog.confirm "WindowTabs" (Localization.getString("RestartConfirm")) then
                    this.restartApplication()
            restartMenuItem.Tag <- box("RestartWindowTabs")
            this.contextMenuItems.Add(restartMenuItem) |> ignore

            let closeMenuItem = new MenuItem(Localization.getString("CloseWindowTabs"))
            closeMenuItem.Click.Add <| fun _ ->
                if AppDialog.confirm "WindowTabs" (Localization.getString("CloseConfirm")) then
                    Services.program.shutdown()
            closeMenuItem.Tag <- box("CloseWindowTabs")
            this.contextMenuItems.Add(closeMenuItem) |> ignore

            Services.program.newVersion.Add this.onNewVersion

            // Start watchdog to detect UI freeze and auto-restart
            if not (SettingsTiming.enabled()) then Watchdog.start()

    interface IDisposable with
        member this.Dispose() =
            disposed <- true
            updateTimer.Dispose()
            updateToast |> Option.iter ToastHost.close
            ToastHost.shutdown()
            updateToast <- None
            Watchdog.stop()
            this.icon.Dispose()
            ShutdownTrace.write "tray icon disposed"

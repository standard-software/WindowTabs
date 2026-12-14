namespace Bemo
open System

type FilterService() as this =
    static let framelessApps = FramelessWindowSettings.load()
    let os = OS()
    let mutable windowExclusions : Map<IntPtr, int * string> = Map.empty
    let blackListedExeNames = Set2(List2(["taskmgr.exe"]))

    member this.includedPaths 
        with get() = Services.settings.getValue("includedPaths").cast<Set2<string>>()
        and set(value) = Services.settings.setValue("includedPaths", box(value))

     member this.excludedPaths 
        with get() = Services.settings.getValue("excludedPaths").cast<Set2<string>>()
        and set(value) = Services.settings.setValue("excludedPaths", box(value))
           
    member this.isTabbingEnabledForAllProcessesByDefault 
        with get() = Services.settings.getValue("enableTabbingByDefault").cast<bool>()
        and set(value) =
            StoreAppIdentity.releaseHostTabs None
            let apps = windowExclusions |> Map.toList |> List.map (fun (_, (_, app)) -> app) |> List.distinct
            let before = apps |> List.map (fun app -> app, this.getIsTabbingEnabledForProcess(app))
            Services.settings.setValue("enableTabbingByDefault", box(value))
            for app, wasEnabled in before do
                windowExclusions <- WindowTabPolicy.resetApp app wasEnabled (this.getIsTabbingEnabledForProcess(app)) windowExclusions
            Services.program.refresh().ignore
            // The set of tabbed applications has changed wholesale; whatever
            // has dropped out of it leaves no closed tabs behind.
            Services.program.forgetClosedTabsOfUntabbedApps()

    member this.isBanned (window:Window) =
        blackListedExeNames.contains(window.pid.exeName)

    member this.isAppWindowStyle (window:Window) = 
        FramelessWindow.acceptsWindow
            (window.style.ToInt64()) (window.styleEx.ToInt64())
            (framelessApps.Count > 0)
            (fun () ->
                try framelessApps.Contains(window.pid.exeName)
                with _ -> false)

    member this.isAppWindow (window:Window, ?includeCloaked: bool) =
        // Cheapest first. This runs for every top-level window on every pass
        // (seven or eight hundred, most of them hidden), and the tests that
        // open the window's process cost far more than reading its styles:
        // a hidden or tool window is turned away before its process is asked.
        let tests = List2([
            fun() -> window.isWindow
            fun() -> if defaultArg includeCloaked false then window.isVisible else window.isVisibleOnScreen
            fun() -> this.isAppWindowStyle(window)
            fun() -> window.pid.canQueryProcess
            fun() -> window.pid.isCurrentProcess.not
            fun() -> this.isValidOwner(window)
            //Win32 Dialogue class
            fun() -> window.className <> "#32770"
            //ApplicationFrameWindow check for modern Windows apps/Explorer
            fun() -> window.className <> "ApplicationFrameWindow" || not(String.IsNullOrEmpty window.text)
            fun() -> this.isBanned(window).not
            fun() -> this.isOnScreenOrMinimized(window)
            ])
        tests.all(fun pred -> pred()) 

    member this.isValidOwner (window:Window) =
        let owner = window.parent
        if owner.hwnd = IntPtr.Zero then true
        // Delphi and MFC have owner windows w/ zero size.
        else owner.bounds.width = 0

    member this.isOnScreenOrMinimized(window:Window) =
        // Rectangle arithmetic rather than a GDI region: this is asked for
        // every window on every pass, and the regions were freed only by the
        // garbage collector.
        window.isMinimized ||
        (let bounds = window.bounds
         Mon.all.any(fun mon ->
            let screen = mon.displayRect
            min screen.right bounds.right > max screen.left bounds.left &&
            min screen.bottom bounds.bottom > max screen.top bounds.top))
    
    // Asked by application, not by path: a Store application's path carries
    // its version and changes under us on every update. See AppPath.
    member this.getIsTabbingEnabledForProcess(processPath) =
        if this.isTabbingEnabledForAllProcessesByDefault then
            (AppPath.containsApp this.excludedPaths.items.list processPath).not
        else
            AppPath.containsApp this.includedPaths.items.list processPath

    member this.isTabbingExcludedForWindow(hwnd) =
        if not (Map.containsKey hwnd windowExclusions) then false else
        let window = os.windowFromHwnd(hwnd)
        if not window.isWindow then
            windowExclusions <- WindowTabPolicy.forget hwnd windowExclusions
            false
        else
            WindowTabPolicy.isExcluded hwnd window.pid.pid windowExclusions

    member this.getIsTabbingEnabledForWindow(hwnd) =
        let window = os.windowFromHwnd(hwnd)
        window.isWindow &&
        not (this.isTabbingExcludedForWindow(hwnd)) &&
        (let app = window.appPath
         this.getIsTabbingEnabledForProcess(app) ||
         ((StoreAppPolicy.tryId app).IsSome && StoreAppIdentity.keepHostTab hwnd))

    member this.isTabbableWindow(window:Window) = 
        // The window's own tests first: they turn most windows away without
        // looking up the process path.
        this.isAppWindow(window) && this.getIsTabbingEnabledForWindow(window.hwnd)

    interface IFilterService with
        
        member x.isAppWindow(hwnd) =
            let window = os.windowFromHwnd(hwnd)
            this.isAppWindow(window)

        member x.isWorkspaceWindow(hwnd) =
            this.isAppWindow(os.windowFromHwnd(hwnd), includeCloaked=true)

        member x.isAppWindowStyle(hwnd) =
            let window = os.windowFromHwnd(hwnd)
            this.isAppWindowStyle(window)

        member x.isTabbableWindow(hwnd) =
            let window = os.windowFromHwnd(hwnd)
            this.isTabbableWindow(window)

        member x.isTabbingEnabledForAllProcessesByDefault
            with get() = this.isTabbingEnabledForAllProcessesByDefault
            and set(value) = this.isTabbingEnabledForAllProcessesByDefault <- value

        member x.getIsTabbingEnabledForWindow(hwnd) = this.getIsTabbingEnabledForWindow(hwnd)

        member x.isTabbingExcludedForWindow(hwnd) = this.isTabbingExcludedForWindow(hwnd)

        member x.forgetWindowTabbing(hwnd) =
            windowExclusions <- WindowTabPolicy.forget hwnd windowExclusions

        member x.setIsTabbingEnabledForWindows hwnds enabled =
            hwnds.iter <| fun hwnd ->
                let window = os.windowFromHwnd(hwnd)
                if window.isWindow then
                    let app = AppPath.normalize window.appPath
                    let appEnabled = this.getIsTabbingEnabledForProcess(app) || StoreAppIdentity.keepHostTab hwnd
                    if not enabled then StoreAppIdentity.releaseHostTab hwnd
                    windowExclusions <- WindowTabPolicy.setEnabled hwnd window.pid.pid app
                                            appEnabled enabled windowExclusions
            Services.program.refresh().ignore

        member x.setIsTabbingEnabledForProcess processPath enabled =
            StoreAppIdentity.releaseHostTabs (Some processPath)
            let wasEnabled = this.getIsTabbingEnabledForProcess(processPath)
            // add/remove work on the application, so setting a Store app
            // replaces the entry left by its previous version instead of
            // adding a second one beside it.
            let setTo (paths: Set2<string>) enable =
                Set2(List2(
                    if enable then AppPath.addApp paths.items.list processPath
                    else AppPath.removeApp paths.items.list processPath))
            if this.isTabbingEnabledForAllProcessesByDefault then
                this.excludedPaths <- setTo this.excludedPaths (not enabled)
            else
                this.includedPaths <- setTo this.includedPaths enabled
            windowExclusions <- WindowTabPolicy.resetApp (AppPath.normalize processPath) wasEnabled enabled windowExclusions

            Services.program.refresh().ignore
            // Switching an application off means it has no tabs, not that its
            // tabs were closed: its closed-tab records go with it.
            Services.program.forgetClosedTabsOfUntabbedApps()

        member x.getIsTabbingEnabledForProcess(processPath) = 
            this.getIsTabbingEnabledForProcess(processPath)


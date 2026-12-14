namespace Bemo

open System
open System.Drawing
open System.Runtime.InteropServices
open System.Text

/// Read-only identity lookup. Never infer an application from its window title.
module StoreAppIdentity =
    type private EnumChildProc = delegate of IntPtr * IntPtr -> bool
    [<DllImport("user32.dll")>]
    extern bool private EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr parameter)
    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern int private GetClassName(IntPtr hwnd, StringBuilder name, int count)
    [<DllImport("user32.dll")>]
    extern uint32 private GetWindowThreadProcessId(IntPtr hwnd, uint32& pid)
    [<DllImport("kernel32.dll")>]
    extern IntPtr private OpenProcess(uint32 access, bool inheritHandle, uint32 pid)
    [<DllImport("kernel32.dll")>]
    extern bool private CloseHandle(IntPtr handle)
    [<DllImport("kernel32.dll", CharSet = CharSet.Unicode)>]
    extern int private GetApplicationUserModelId(IntPtr process, uint32& length, StringBuilder value)

    let private processId hwnd =
        let mutable pid = 0u
        GetWindowThreadProcessId(hwnd, &pid) |> ignore
        pid

    let private processAppId pid =
        let handle = OpenProcess(0x1000u, false, pid)
        if handle = IntPtr.Zero then None else
        try
            let mutable length = 0u
            if GetApplicationUserModelId(handle, &length, null) <> 122 || length = 0u || length > 4096u then None
            else
                let value = StringBuilder(int length)
                if GetApplicationUserModelId(handle, &length, value) = 0 then Some(value.ToString()) else None
        finally CloseHandle(handle) |> ignore

    let private childAppId hwnd =
        let host = processId hwnd
        let ids = Collections.Generic.HashSet<string>(StringComparer.Ordinal)
        let callback = EnumChildProc(fun child _ ->
            try
                let name = StringBuilder(256)
                GetClassName(child, name, name.Capacity) |> ignore
                let pid = processId child
                if name.ToString() = "Windows.UI.Core.CoreWindow" && pid <> 0u && pid <> host then
                    processAppId pid |> StoreAppPolicy.usableId |> Option.iter (fun id -> ids.Add id |> ignore)
            with _ -> ()
            true)
        EnumChildWindows(hwnd, callback, IntPtr.Zero) |> ignore
        // A conflicting set is unknown, never whichever child happened to enumerate first.
        if ids.Count = 1 then ids |> Seq.tryHead else None

    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern IntPtr private GetProp(IntPtr hwnd, string name)
    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern bool private SetProp(IntPtr hwnd, string name, IntPtr value)
    [<DllImport("user32.dll")>]
    extern bool private IsWindow(IntPtr hwnd)
    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern IntPtr private RemoveProp(IntPtr hwnd, string name)

    // The taskbar marker is removed during ungrouping, so it cannot identify an
    // entire window lifetime. This session's own property survives those changes
    // and is removed by Windows when the HWND is destroyed, even within one PID.
    let private generationProperty = "WindowTabs.StoreAppIdentity." + Guid.NewGuid().ToString("N")
    let mutable private nextGeneration = 0
    let private clock = Diagnostics.Stopwatch.StartNew()
    let private gate = obj()
    let private cache = Collections.Generic.Dictionary<IntPtr, StoreAppPolicy.CachedIdentity>()

    let mutable private hostTabs : Map<IntPtr, StoreAppPolicy.HostTab> = Map.empty
    let mutable private settingsGeneration = 0L
    let mutable private appChanges : Map<string, int64> = Map.empty

    // Called only at the admission entrance, never by background identity reads.
    // Revalidate lifetime so an old handle cannot donate its candidate time.
    let beginAdmissionState hwnd isGrouped =
        lock gate (fun () ->
            match cache.TryGetValue hwnd with
            | true, entry when entry.identity.generation <> 0 &&
                               processId hwnd = entry.identity.pid &&
                               int (GetProp(hwnd, generationProperty)) = entry.identity.generation ->
                let now = clock.ElapsedMilliseconds
                let candidate = StoreAppPolicy.beginAdmission now isGrouped entry
                cache.[hwnd] <- candidate
                Some(StoreAppPolicy.admissionAge now candidate, candidate.admissionMoveStarted)
            | _ -> None)

    let setAdmissionDeferred hwnd deferred =
        lock gate (fun () ->
            match cache.TryGetValue hwnd with
            | true, entry -> cache.[hwnd] <- { entry with admissionDeferred = deferred }
            | _ -> ())

    let noteAdmissionMove hwnd =
        lock gate (fun () ->
            match cache.TryGetValue hwnd with
            | true, entry when entry.admissionDeferred &&
                               processId hwnd = entry.identity.pid &&
                               int (GetProp(hwnd, generationProperty)) = entry.identity.generation ->
                cache.[hwnd] <- StoreAppPolicy.noteAdmissionMove entry
                true
            | _ -> false)

    // This query never invokes identity COM; it only validates a recorded move.
    let hasMovedAdmission hwnd =
        lock gate (fun () ->
            match cache.TryGetValue hwnd with
            | true, entry when entry.admissionMoveStarted && entry.identity.generation <> 0 ->
                processId hwnd = entry.identity.pid &&
                int (GetProp(hwnd, generationProperty)) = entry.identity.generation
            | _ -> false)

    let markHostTab hwnd =
        lock gate (fun () ->
            match cache.TryGetValue hwnd with
            | true, entry ->
                cache.[hwnd] <- StoreAppPolicy.completeAdmission entry
                if entry.app.IsNone && entry.identity.generation <> 0 && not (hostTabs.ContainsKey hwnd) then
                    hostTabs <- hostTabs.Add(hwnd, { identity = entry.identity; settingsGeneration = settingsGeneration })
            | _ -> ())

    // key() has validated the lifetime. Later explicit edits also invalidate
    // admissions whose application was still unknown when the edit was made.
    let keepHostTab hwnd =
        lock gate (fun () ->
            match cache.TryGetValue hwnd with
            | true, entry -> StoreAppPolicy.keepHostTab entry.identity entry.app appChanges (hostTabs.TryFind hwnd)
            | _ -> false)

    let releaseHostTab hwnd = lock gate (fun () -> hostTabs <- hostTabs.Remove hwnd)

    let retainHostTabs members =
        lock gate (fun () -> hostTabs <- StoreAppPolicy.retainMembers members hostTabs)

    let releaseHostTabs app =
        lock gate (fun () ->
            match app with
            | None -> hostTabs <- Map.empty
            | Some app ->
                let generation, changes = StoreAppPolicy.recordAppChange settingsGeneration app appChanges
                settingsGeneration <- generation
                appChanges <- changes
                hostTabs <- hostTabs |> Map.filter (fun hwnd _ ->
                    match cache.TryGetValue hwnd with
                    | true, entry ->
                        match entry.app with
                        | Some key -> not (AppPath.sameApp app key)
                        | None -> not (StoreAppPolicy.isHost app)
                    | _ -> false))

    let forget hwnd =
        lock gate (fun () ->
            cache.Remove hwnd |> ignore
            hostTabs <- hostTabs.Remove hwnd)

    let prune () =
        lock gate (fun () ->
            let dead =
                cache |> Seq.choose (fun pair ->
                    let identity = pair.Value.identity
                    if not (IsWindow pair.Key) || processId pair.Key <> identity.pid ||
                       int (GetProp(pair.Key, generationProperty)) <> identity.generation
                    then Some pair.Key else None) |> Seq.toArray
            for hwnd in dead do
                cache.Remove hwnd |> ignore
                hostTabs <- hostTabs.Remove hwnd)

    let clear () =
        lock gate (fun () ->
            for pair in cache do
                try
                    let identity = pair.Value.identity
                    if identity.generation <> 0 && processId pair.Key = identity.pid &&
                       int (GetProp(pair.Key, generationProperty)) = identity.generation then
                        RemoveProp(pair.Key, generationProperty) |> ignore
                with _ -> ()
            cache.Clear()
            hostTabs <- Map.empty)

    let key hwnd path =
        // Ordinary processes perform no native or service calls here.
        if not (StoreAppPolicy.isHost path) then path else
        lock gate (fun () ->
            let mutable startedLookup = false
            try
                let pid = processId hwnd
                if pid = 0u then forget hwnd; path else
                let mutable generation = int (GetProp(hwnd, generationProperty))
                let identity : StoreAppPolicy.WindowIdentity = { pid = pid; generation = generation }
                let previous = match cache.TryGetValue hwnd with true, entry -> Some entry | _ -> None
                let now = clock.ElapsedMilliseconds
                match StoreAppPolicy.cachedIdentity now identity previous with
                | Some entry -> defaultArg entry.app path
                | None ->
                    if generation = 0 then
                        let value = Threading.Interlocked.Increment(&nextGeneration)
                        if SetProp(hwnd, generationProperty, nativeint value) then generation <- value
                    let identity : StoreAppPolicy.WindowIdentity = { pid = pid; generation = generation }
                    startedLookup <- true
                    // Also throttle a reentrant reader while COM dispatches messages.
                    cache.[hwnd] <-
                        { StoreAppPolicy.rememberNextIdentity now identity None previous with querying = true }
                    let app =
                        // If UIPI denies the lifetime marker, do not cache an ID
                        // that could later belong to a different window in this PID.
                        if generation = 0 then None else
                        try
                            let frameId = TaskbarAppId.tryReadApplicationId hwnd
                            let id =
                                match StoreAppPolicy.usableId frameId with
                                | Some id -> Some id
                                | None -> childAppId hwnd
                            id |> Option.map (fun id -> StoreAppPolicy.key path (Some id))
                        with _ -> None
                    // Reject a lifetime that ended while COM was running.
                    if processId hwnd = pid && int (GetProp(hwnd, generationProperty)) = generation then
                        let current = match cache.TryGetValue hwnd with true, entry -> Some entry | _ -> None
                        cache.[hwnd] <- StoreAppPolicy.rememberNextIdentity now identity app current
                        defaultArg app path
                    else
                        forget hwnd
                        path
            with _ ->
                if startedLookup then
                    match cache.TryGetValue hwnd with
                    | true, entry -> cache.[hwnd] <- { entry with querying = false }
                    | _ -> ()
                path)

    [<Struct; StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)>]
    type private ShellFileInfo =
        val mutable icon: IntPtr
        val mutable iconIndex: int
        val mutable attributes: uint32
        [<MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)>]
        val mutable displayName: string
        [<MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)>]
        val mutable typeName: string

    [<DllImport("shell32.dll", CharSet = CharSet.Unicode)>]
    extern int private SHParseDisplayName(string name, IntPtr context, IntPtr& pidl, uint32 attributes, uint32& result)
    [<DllImport("shell32.dll", CharSet = CharSet.Unicode)>]
    extern IntPtr private SHGetFileInfo(IntPtr pidl, uint32 attributes, ShellFileInfo& info, uint32 size, uint32 flags)
    [<DllImport("user32.dll")>]
    extern bool private DestroyIcon(IntPtr icon)

    [<DllImport("ole32.dll")>]
    extern int private CoInitializeEx(IntPtr reserved, uint32 flags)
    [<DllImport("ole32.dll")>]
    extern void private CoUninitialize()

    /// Called by the Programs page's background population, including closed apps.
    let presentation id =
        let initialized = CoInitializeEx(IntPtr.Zero, 0u) >= 0
        let mutable pidl = IntPtr.Zero
        let mutable info = Unchecked.defaultof<ShellFileInfo>
        try
            try
                let mutable attributes = 0u
                if SHParseDisplayName("shell:AppsFolder\\" + id, IntPtr.Zero, &pidl, 0u, &attributes) < 0 then None
                elif SHGetFileInfo(pidl, 0u, &info, uint32(Marshal.SizeOf(typeof<ShellFileInfo>)), 0x309u) = IntPtr.Zero then None
                else
                    let name = if String.IsNullOrWhiteSpace info.displayName then id else info.displayName
                    let icon =
                        if info.icon = IntPtr.Zero then SystemIcons.Application
                        else
                            use borrowed = Icon.FromHandle info.icon
                            borrowed.Clone() :?> Icon
                    Some(name, icon)
            with _ -> None
        finally
            if info.icon <> IntPtr.Zero then DestroyIcon(info.icon) |> ignore
            if pidl <> IntPtr.Zero then Marshal.FreeCoTaskMem pidl
            if initialized then CoUninitialize()

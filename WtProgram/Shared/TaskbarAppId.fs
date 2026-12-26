namespace Bemo

open System
open System.IO
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Windows.Automation
open TaskbarAppIdPolicy

/// Groups the taskbar buttons of each tab group by giving its windows one
/// AppUserModelID per desktop, and gives each window its own value back. The
/// main thread hands over what its desktop pass has already read; every
/// native call runs on one worker thread, which exists only while there is
/// something to hold or to do. Whatever fails stays with that window (or that
/// button): nothing else waits for it.
module TaskbarAppId =
    let private groupIdAppliedEvent = Event<IntPtr>()
    let groupIdApplied = groupIdAppliedEvent.Publish

    type Snapshot = {
        enabled: bool
        /// Each group's strip window and its tabs in on-screen order.
        groups: (IntPtr * IntPtr list) list
        /// Non-shared windows held by several groups.
        excluded: Set<IntPtr>
        shared: Set<IntPtr>
        shown: Set<IntPtr>
        places: Map<IntPtr, Place>
        current: Guid option }

    // ---------------------------------------------------------------- trace --

    // One number per start tells runs apart in the appended file.
    let private random = Random()
    let private runId = random.Next()
    let private traceGate = obj()

    // Numbers, HRESULTs and fixed names only: no titles, paths or property values.
    let private trace (hwnd: IntPtr) (action: string) (reason: string) (hr: int) (detail: string) =
#if !DEBUG
        if action.StartsWith("order-pin", StringComparison.Ordinal) && hr < 0 then
#endif
          try
            let directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WindowTabs")
            Directory.CreateDirectory(directory) |> ignore
            let line =
                sprintf "%s run=%08X hwnd=%X action=%s reason=%s hr=0x%08X%s\r\n"
                    (DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")) runId (int64 hwnd) action reason hr
                    (if detail = "" then "" else " " + detail)
            lock traceGate (fun () -> File.AppendAllText(Path.Combine(directory, "taskbar_trace.log"), line))
          with _ -> ()

    // --------------------------------------------------------------- native --

    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private PropertyKey =
        val mutable format: Guid
        val mutable pid: uint32
        new(pid) = { format = Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"); pid = pid }

    [<ComImport; Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"); InterfaceType(ComInterfaceType.InterfaceIsIUnknown)>]
    type private IPropertyStore =
        [<PreserveSig>] abstract GetCount: count: byref<uint32> -> int
        [<PreserveSig>] abstract GetAt: index: uint32 * key: byref<PropertyKey> -> int
        [<PreserveSig>] abstract GetValue: key: byref<PropertyKey> * value: IntPtr -> int
        [<PreserveSig>] abstract SetValue: key: byref<PropertyKey> * value: IntPtr -> int
        [<PreserveSig>] abstract Commit: unit -> int

    [<ComImport; Guid("56FDF342-FD6D-11D0-958A-006097C9A090"); InterfaceType(ComInterfaceType.InterfaceIsIUnknown)>]
    type private ITaskbarList =
        [<PreserveSig>] abstract HrInit: unit -> int
        [<PreserveSig>] abstract AddTab: hwnd: IntPtr -> int
        [<PreserveSig>] abstract DeleteTab: hwnd: IntPtr -> int
        [<PreserveSig>] abstract ActivateTab: hwnd: IntPtr -> int
        [<PreserveSig>] abstract SetActiveAlt: hwnd: IntPtr -> int

    // The private Shell services are probed on the worker STA, not by OS version.
    [<ComImport; Guid("6D5140C1-7436-11CE-8034-00AA006009FA"); InterfaceType(ComInterfaceType.InterfaceIsIUnknown)>]
    type private IShellServices =
        [<PreserveSig>] abstract QueryService: service: byref<Guid> * iid: byref<Guid> * result: byref<IntPtr> -> int

    [<ComImport; Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5"); InterfaceType(ComInterfaceType.InterfaceIsIUnknown)>]
    type private IViews =
        [<PreserveSig>] abstract All: result: byref<IntPtr> -> int
        [<PreserveSig>] abstract Ordered: result: byref<IntPtr> -> int
        [<PreserveSig>] abstract ById: [<MarshalAs(UnmanagedType.LPWStr)>] id: string * result: byref<IntPtr> -> int
        [<PreserveSig>] abstract ForWindow: hwnd: IntPtr * result: byref<IntPtr> -> int

    [<ComImport; Guid("4CE81583-1E4C-4632-A621-07A53543148F"); InterfaceType(ComInterfaceType.InterfaceIsIUnknown)>]
    type private IPins =
        [<PreserveSig>] abstract IsApp: [<MarshalAs(UnmanagedType.LPWStr)>] id: string * result: byref<int> -> int
        [<PreserveSig>] abstract PinApp: [<MarshalAs(UnmanagedType.LPWStr)>] id: string -> int
        [<PreserveSig>] abstract UnpinApp: [<MarshalAs(UnmanagedType.LPWStr)>] id: string -> int
        [<PreserveSig>] abstract IsView: view: IntPtr * result: byref<int> -> int
        [<PreserveSig>] abstract PinView: view: IntPtr -> int
        [<PreserveSig>] abstract UnpinView: view: IntPtr -> int

    let private withService (shell: IShellServices) service iid action =
        let mutable service = service
        let mutable iid = iid
        let mutable pointer = IntPtr.Zero
        try
            Marshal.ThrowExceptionForHR(shell.QueryService(&service, &iid, &pointer))
            let instance = Marshal.GetObjectForIUnknown(pointer)
            try action instance
            finally Marshal.ReleaseComObject(instance) |> ignore
        finally
            if pointer <> IntPtr.Zero then Marshal.Release(pointer) |> ignore

    let private withPinnedViewError hwnd failed action =
        try
            let shell = Activator.CreateInstance(Type.GetTypeFromCLSID(Guid("C2F03A33-21F5-47FA-B4BB-156362A2F239")))
            try
                withService (shell :?> IShellServices) (Guid("B5A399E7-1C87-46B8-88E9-FC5747B171BD")) typeof<IPins>.GUID (fun pins ->
                    withService (shell :?> IShellServices) typeof<IViews>.GUID typeof<IViews>.GUID (fun views ->
                        let mutable view = IntPtr.Zero
                        try
                            Marshal.ThrowExceptionForHR((views :?> IViews).ForWindow(hwnd, &view))
                            if view = IntPtr.Zero then failed -2147467261; false else action (pins :?> IPins) view
                        finally
                            if view <> IntPtr.Zero then Marshal.Release(view) |> ignore))
            finally Marshal.ReleaseComObject(shell) |> ignore
        with ex -> failed ex.HResult; trace hwnd "pin-failure" "service" ex.HResult ""; false

    let private withPinnedView hwnd action = withPinnedViewError hwnd ignore action

    let private canPin hwnd =
        withPinnedView hwnd (fun pins view ->
            let mutable pinned = 0
            pins.IsView(view, &pinned) >= 0)

    [<DllImport("shell32.dll", PreserveSig = true)>]
    extern int private SHGetPropertyStoreForWindow(IntPtr hwnd, Guid& iid, IPropertyStore& store)
    [<DllImport("ole32.dll", PreserveSig = true)>]
    extern int private PropVariantClear(IntPtr value)
    [<DllImport("user32.dll")>]
    extern uint32 private GetWindowThreadProcessId(IntPtr hwnd, uint32& processId)
    [<DllImport("user32.dll")>]
    extern bool private IsWindow(IntPtr hwnd)
    [<DllImport("user32.dll")>]
    extern bool private IsWindowVisible(IntPtr hwnd)
    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern IntPtr private FindWindowEx(IntPtr parent, IntPtr after, string className, string windowName)
    [<DllImport("user32.dll")>]
    extern IntPtr private GetWindow(IntPtr hwnd, uint32 command)
    [<DllImport("user32.dll", EntryPoint = "GetWindowLongW")>]
    extern int private GetWindowLong(IntPtr hwnd, int index)
    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern bool private SetProp(IntPtr hwnd, string name, IntPtr value)
    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern IntPtr private GetProp(IntPtr hwnd, string name)
    [<DllImport("user32.dll", CharSet = CharSet.Unicode)>]
    extern IntPtr private RemoveProp(IntPtr hwnd, string name)
    let private marker = "WindowTabs.TaskbarAppId.Generation"

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern IntPtr private OpenProcess(uint32 access, bool inheritHandle, uint32 processId)
    [<DllImport("kernel32.dll")>]
    extern bool private CloseHandle(IntPtr handle)
    [<DllImport("kernel32.dll")>]
    extern bool private GetProcessTimes(IntPtr handle, int64& creation, int64& exit, int64& kernel, int64& user)

    /// The shell's rule for a taskbar button: visible, and either an app
    /// window or neither a tool window nor owned. Others are never rebuilt -
    /// AddTab would give them a button they never had.
    let private hasButton hwnd =
        IsWindow(hwnd) && IsWindowVisible(hwnd) &&
        let exStyle = GetWindowLong(hwnd, -20)
        exStyle &&& 0x40000 <> 0 || (exStyle &&& 0x80 = 0 && GetWindow(hwnd, 4u) = IntPtr.Zero)

    let private processOf hwnd =
        let mutable pid = 0u
        GetWindowThreadProcessId(hwnd, &pid) |> ignore
        pid

    let private startedOf (pid: uint32) =
        // PROCESS_QUERY_LIMITED_INFORMATION
        let handle = OpenProcess(0x1000u, false, pid)
        if handle = IntPtr.Zero then None
        else
            try
                let mutable creation = 0L
                let mutable exited = 0L
                let mutable kernel = 0L
                let mutable user = 0L
                if GetProcessTimes(handle, &creation, &exited, &kernel, &user) then Some creation else None
            finally CloseHandle(handle) |> ignore

    let private withStore hwnd (f: IPropertyStore -> 'a) (failed: int -> 'a) =
#if DEBUG
        use metric = Bemo.Win32.ShellCallTrace.Measure(2)
#endif
        let mutable iid = typeof<IPropertyStore>.GUID
        let mutable store = Unchecked.defaultof<IPropertyStore>
        try
            let hr = SHGetPropertyStoreForWindow(hwnd, &iid, &store)
            if hr < 0 then failed hr else f store
        finally
            if not (isNull (box store)) then Marshal.ReleaseComObject(store) |> ignore

    // PROPVARIANT is 16 bytes on x86 and 24 on x64; its union begins at 8. A
    // smaller buffer is an ABI error that GetValue answers with VT_EMPTY and S_OK.
    let private withVariant f =
        let size = if IntPtr.Size = 8 then 24 else 16
        let value = Marshal.AllocCoTaskMem(size)
        try
            for offset in 0 .. size - 1 do Marshal.WriteByte(value, offset, 0uy)
            f value
        finally
            PropVariantClear(value) |> ignore
            Marshal.FreeCoTaskMem(value)

    /// PKEY_AppUserModel_ID of a window: Some None when it has none (VT_EMPTY),
    /// Some(Some id) for a string, None when it cannot be read or is of another type.
    let private readId hwnd : string option option =
#if DEBUG
        use metric = Bemo.Win32.ShellCallTrace.Measure(3)
#endif
        try
            withStore hwnd
                (fun store ->
                    withVariant (fun value ->
                        let mutable key = PropertyKey(5u)
                        if store.GetValue(&key, value) < 0 then None
                        else
                            match Marshal.ReadInt16(value) with
                            | 0s -> Some None
                            | 31s -> Some(Some(Marshal.PtrToStringUni(Marshal.ReadIntPtr(value, 8))))
                            | _ -> None))
                (fun _ -> None)
        with _ -> None

    let private applicationIds = Collections.Concurrent.ConcurrentDictionary<IntPtr, uint32 * int * string>()

    /// Read-only access to the original identity while taskbar grouping owns it.
    let tryReadApplicationId hwnd =
        let current = readId hwnd |> Option.flatten
        if not (isOurs current) then current
        else
            match applicationIds.TryGetValue hwnd with
            | true, (pid, cookie, original) when processOf hwnd = pid && GetProp(hwnd, marker) = nativeint cookie ->
                Some original
            | _ -> None

    /// SetValue of PKEY_AppUserModel_ID; None writes VT_EMPTY (an empty string
    /// is refused).
    let private setId hwnd (id: string option) =
#if DEBUG
        use metric = Bemo.Win32.ShellCallTrace.Measure(4)
#endif
        withStore hwnd
            (fun store ->
                withVariant (fun value ->
                    match id with
                    | Some text ->
                        Marshal.WriteInt16(value, 31s) // VT_LPWSTR
                        Marshal.WriteIntPtr(value, 8, Marshal.StringToCoTaskMemUni(text))
                    | None -> ()
                    let mutable key = PropertyKey(5u)
                    let hr = store.SetValue(&key, value)
                    // Window stores apply SetValue at once; Commit is a documented no-op.
                    if hr < 0 then hr else store.Commit()))
            (fun hr -> hr)

    /// The taskbar buttons, as (AutomationId, Name). Only the tray windows are
    /// asked, never other top-level windows (some of them are WindowTabs' own).
    let private readButtons secondary =
#if DEBUG
        use metric = Bemo.Win32.ShellCallTrace.Measure(5)
#endif
        let trays =
            [ for className in (if secondary then [ "Shell_TrayWnd"; "Shell_SecondaryTrayWnd" ] else [ "Shell_TrayWnd" ]) do
                let mutable after = IntPtr.Zero
                let mutable go = true
                while go do
                    after <- FindWindowEx(IntPtr.Zero, after, className, null)
                    if after = IntPtr.Zero then go <- false else yield after ]
        let request = CacheRequest()
        request.AutomationElementMode <- AutomationElementMode.None
        request.Add(AutomationElement.AutomationIdProperty)
        request.Add(AutomationElement.NameProperty)
        let condition = PropertyCondition(AutomationElement.ClassNameProperty, "Taskbar.TaskListButtonAutomationPeer")
        [ for tray in trays do
            let root = AutomationElement.FromHandle(tray)
            use scope = request.Activate()
            let buttons = root.FindAll(TreeScope.Descendants, condition)
            yield [ for i in 0 .. buttons.Count - 1 do
                      let cached = buttons.[i].Cached
                      yield cached.AutomationId, cached.Name ] ]

    let private explorerValue (name: string) =
        try
            use key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced")
            match (if isNull key then null else key.GetValue(name)) with
            | :? int as value -> Some value
            | _ -> None
        with _ -> None

    let private readCounts () =
        try
            let enabled = explorerValue "MMTaskbarEnabled"
            if not (alwaysCombined (explorerValue "TaskbarGlomLevel")) ||
               (enabled = Some 1 && splitAcrossTaskbars (explorerValue "MMTaskbarMode")) then Configuration
            else
                match countsById true false (readButtons (includeSecondary enabled (explorerValue "MMTaskbarGlomLevel"))) with
                | Some m -> Counted m
                | None -> TemporaryFailure
        with ex -> trace IntPtr.Zero "read-failure" "taskbar" ex.HResult ""; TemporaryFailure

    let mutable private sharedWindows: Set<IntPtr> = Set.empty

    let private onCurrentDesktop hwnd =
        if sharedWindows.Contains hwnd then true else
        match VirtualDesktopHelper.TryIsWindowOnCurrentVirtualDesktop(hwnd) with
        | 0, here -> here
        | _ -> not VirtualDesktopHelper.IsSupported

    // ---------------------------------------------------------- secrets --

    // An application's own ID may name a profile or an account: it is kept
    // only encrypted for the current user, never in plain text.
    let private entropy = Encoding.UTF8.GetBytes("WindowTabs.TaskbarAppId.1")

    let private seal (value: string option) =
        value |> Option.map (fun text ->
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), entropy, DataProtectionScope.CurrentUser)))

    /// Some original, or None when the secret cannot be opened (another user,
    /// a lost key, a damaged line). Only the explicit off path clears it.
    let private unseal (secret: string option) =
        match secret with
        | None -> Some None
        | Some text ->
            try Some(Some(Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(text), entropy, DataProtectionScope.CurrentUser))))
            with _ -> None

    // ---------------------------------------------------------------- state --

    // Owned by whichever worker thread runs; never two at a time (see post).
    /// A window that carries `id`, and its own value to give back.
    type private Held = { entry: Written; original: string option; id: string; pinPending: bool; pinIssued: bool; pinAt: int; lostDesktop: Guid option; lostAt: int; lostRejectedAt: int option }
    /// A window given its own value back, until the button of the ID it
    /// carried is seen without it.
    type private Given = { entry: Written; desktop: Guid option; at: int; rebuilt: bool; retried: bool; paused: bool; confirmed: bool; returnObservation: (Guid * int) option; slow: bool }
    type private Unpinning = { entry: Written; original: string option; desktop: Guid option; at: int }
    type private Check = { id: string; members: IntPtr list; rebuilt: bool; at: int; seq: int64; retried: bool }

    let mutable private slotState: Map<SlotKey, Slot> = Map.empty
    let mutable private filed: Map<IntPtr, SlotKey> = Map.empty
    let mutable private held: Map<IntPtr, Held> = Map.empty
    let mutable private unpinning: Map<IntPtr, Unpinning> = Map.empty
    let mutable private prepareMisses: Map<IntPtr, uint32 * int * int> = Map.empty
    let mutable private lastProcessed: Snapshot option = None
    let mutable private given: Map<IntPtr, Given> = Map.empty
    // Windows left as they are and kept in the recovery file for the next
    // start, untouched in this run: a give-back that failed, a value that
    // could not be read or decrypted, a window that cannot be told apart.
    let mutable private stuck: Map<IntPtr, Written> = Map.empty
    // Old rows survive cleanup until their off-return preparation is durable.
    let mutable private offSavePending: Set<IntPtr> = Set.empty
    // Excluded windows (by process): permanent failures, plus lost app pins
    // whose explicitly scheduled retry has not yet passed its safety checks.
    let mutable private declined: Map<IntPtr, uint32> = Map.empty
    type private Retry = { entry: Written; original: string option; attempt: int; at: int
                           members: Set<IntPtr * Set<IntPtr>>; pending: bool; externalId: bool; observation: (Guid * int) option }
    // Keep the backoff after success; repeated external resets never restart it.
    let mutable private retries: Map<IntPtr, Retry> = Map.empty
    // Event threads only enqueue owned windows; property reads stay on the STA.
    let private observationGate = obj()
    let mutable private monitored: Set<IntPtr> = Set.empty
    let mutable private nameChanges: Map<IntPtr, int> = Map.empty
    let mutable private idReadAt: Map<IntPtr, int> = Map.empty
    let mutable private slowIdReadAt = Environment.TickCount

    let mutable private retryGroups: (IntPtr * IntPtr list) list = []
    let private retryWaiting () = retries |> Map.exists (fun _ r -> r.pending)
    let private retryReady now groups =
        retries |> Map.exists (fun hwnd r ->
            r.pending && retryDue now r.at r.attempt (retryMembership hwnd groups <> r.members))
    // Sets of windows that, written and rebuilt, still did not combine.
    let mutable private refused: Set<Set<IntPtr>> = Set.empty
    let mutable private checks: Map<SlotKey, Check> = Map.empty
    // The slots of the previous pass: a slot is written once it reads the same twice.
    let mutable private lastDesired: Map<SlotKey, IntPtr list> = Map.empty
    let mutable private waiting = false
    let mutable private replan = false
    let mutable private lastRebuild: int option = None
    let mutable private lastSwitch: int option = None
    let mutable private lastWrite = Environment.TickCount

    let mutable private observed: Set<IntPtr> = Set.empty
    let mutable private damagedWindows: Set<IntPtr> = Set.empty
    let mutable private damagedJournal = false

    let mutable private lastCurrent: Guid option = None

    let mutable private holding = false
    let mutable private wantsPass = false
    /// Something is written or waits for a check: the desktop pass keeps handing over.
    let isHolding () = Volatile.Read(&holding)

    let private dueHere (desktop: Guid option) = desktop.IsNone || desktop = Some sharedDesktop || lastCurrent.IsNone || desktop = lastCurrent

    /// A later pass is wanted while a slot waits to settle, after a slot lost
    /// a window that set its own ID, and for checks on the desktop being
    /// looked at. Checks elsewhere wait for a switch, which changes the
    /// snapshot anyway.
    let private updateFlags () =
        let now = Environment.TickCount
        Volatile.Write(&wantsPass,
                       waiting || replan || retryWaiting () || not unpinning.IsEmpty || (held |> Map.exists (fun _ h -> h.entry.pin)) ||
                       (checks |> Map.exists (fun key c -> needsSettledObservation now c.at (fun () -> verificationHere lastCurrent key.desktop (fun () -> c.members |> List.forall onCurrentDesktop)))) ||
                       (given |> Map.exists (fun h g -> not g.paused && (g.confirmed || needsSettledObservation now g.at (fun () -> dueHere g.desktop && (lastCurrent.IsSome || onCurrentDesktop h))))))
        // Kept rows still need the next settings transition, even without active checks.
        Volatile.Write(&holding, waiting || retryWaiting () || not stuck.IsEmpty || not unpinning.IsEmpty || not held.IsEmpty || not checks.IsEmpty || (given |> Map.exists (fun _ g -> not g.paused)))

    // ------------------------------------------------------- recovery file --

    let private recoveryPath =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WindowTabs", "taskbar_applied.txt")

    // A recovery file that could neither be read nor be put aside: writing a
    // new one would destroy what it holds, so nothing new is written in this run.
    let mutable private fileBlocked = false

    let private listed () =
        (held |> Map.toList |> List.map (fun (_, h) -> { h.entry with phase = Applied })) @
        (stuck |> Map.toList |> List.map snd) @
        (unpinning |> Map.toList |> List.map (fun (_, u) -> u.entry)) @
        (given |> Map.toList |> List.map (fun (_, g) -> { g.entry with phase = Returned }))

    let mutable private saved: Written list = []

    /// Written before any ID is set, so a crash leaves the list behind. A
    /// temporary file flushed to disk replaces the old one: a crash while
    /// writing leaves the old list whole.
    let private saveFile (entries: Written list) =
        if entries.IsEmpty then
            if File.Exists(recoveryPath) then File.Delete(recoveryPath)
        else
            Directory.CreateDirectory(Path.GetDirectoryName(recoveryPath)) |> ignore
            let temp = recoveryPath + ".tmp"
            let bytes = Encoding.ASCII.GetBytes(format entries)
            using (new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) (fun output ->
                output.Write(bytes, 0, bytes.Length)
                output.Flush(true))
            if File.Exists(recoveryPath) then File.Replace(temp, recoveryPath, null) else File.Move(temp, recoveryPath)
        saved <- entries

    let private trySaveFile entries =
        if fileBlocked then false
        else
            try saveFile entries; true
            with ex -> trace IntPtr.Zero "file-failure" "save" ex.HResult ""; false

    let private saveIfChanged () =
        let entries = listed ()
        if entries <> saved then trySaveFile entries |> ignore

    /// A recovery file that cannot be read whole is kept beside the new one,
    /// never overwritten; when even that fails, no new file is written.
    let private putAside (move: bool) =
        try
            let target = sprintf "%s.%s.bad" recoveryPath (DateTime.Now.ToString("yyyyMMddHHmmssfff"))
            if move then File.Move(recoveryPath, target) else File.Copy(recoveryPath, target)
            trace IntPtr.Zero "file-aside" (if move then "unreadable" else "damaged") 0 ""
        with ex ->
            fileBlocked <- true
            trace IntPtr.Zero "file-failure" "aside" ex.HResult ""

    // ------------------------------------------------------------- rebuild --

#if DEBUG
    // Only the existing shell worker accesses this context.
    let mutable private orderTraceGroup = IntPtr.Zero
    let mutable private orderTraceRequest = 0
    let mutable private orderTraceButton = IntPtr.Zero
    let private traceOrderCall reason hwnd action attempt hr =
        if reason = "active-order" then
            TaskbarOrderTrace.write orderTraceGroup action (sprintf "request=%d button=%X hwnd=%X attempt=%d success=%b hr=0x%08X" orderTraceRequest (int64 orderTraceButton) (int64 hwnd) attempt (hr >= 0) hr)
#endif

    type private Rebuilt =
        | Done
        | Failed
        /// On another desktop: a rebuild never moves a window, and hiding and
        /// showing it again would.
        | Away

    /// DeleteTab then AddTab, nothing in between: the taskbar files the window
    /// again under its current ID. Only windows shown on this desktop. A
    /// window without a button has nothing to refile.
    let private rebuildWith attempts canRetry reason (hwnd: IntPtr) =
#if DEBUG
        use metric = Bemo.Win32.ShellCallTrace.Measure(12)
#endif
        if not (hasButton hwnd) then
#if DEBUG
            if reason = "active-order" then TaskbarOrderTrace.write orderTraceGroup "rebuild-skip" "reason=no-button result=Done"
#endif
            trace hwnd "rebuild-skip" reason 0 "no-button"
            Done
        elif not (onCurrentDesktop hwnd) then
#if DEBUG
            if reason = "active-order" then TaskbarOrderTrace.write orderTraceGroup "rebuild-skip" "reason=away result=Away"
#endif
            trace hwnd "rebuild-skip" reason 0 "away"
            Away
        else
            try
                let bar = Activator.CreateInstance(Type.GetTypeFromCLSID(Guid("56FDF344-FD6D-11D0-958A-006097C9A090"))) :?> ITaskbarList
                try
                    let hr = bar.HrInit()
#if DEBUG
                    traceOrderCall reason hwnd "initialize" 1 hr
#endif
                    if hr < 0 then
                        trace hwnd "rebuild-failure" reason hr ""
                        Failed
                    else
                        let mutable deleted = 0
                        let mutable added = 0
                        lastRebuild <- Some Environment.TickCount
#if DEBUG
                        let mutable addAttempt = 0
#endif
                        let succeeded = TaskbarOrderPolicy.reRegister attempts canRetry
                                            (fun () ->
                                                try
                                                    deleted <- bar.DeleteTab(hwnd)
#if DEBUG
                                                    traceOrderCall reason hwnd "delete" 1 deleted
#endif
                                                    deleted >= 0
                                                with ex ->
#if DEBUG
                                                    traceOrderCall reason hwnd "delete" 1 ex.HResult
#endif
                                                    reraise ())
                                            (fun () ->
#if DEBUG
                                                addAttempt <- addAttempt + 1
#endif
                                                try
                                                    added <- bar.AddTab(hwnd)
#if DEBUG
                                                    traceOrderCall reason hwnd "add" addAttempt added
#endif
                                                    added >= 0
                                                with ex ->
#if DEBUG
                                                    traceOrderCall reason hwnd "add" addAttempt ex.HResult
#endif
                                                    reraise ())
                        trace hwnd "rebuild" reason (if deleted < 0 then deleted else added) ""
                        if succeeded then Done else Failed
                finally Marshal.ReleaseComObject(bar) |> ignore
            with ex ->
#if DEBUG
                traceOrderCall reason hwnd "rebuild-exception" 0 ex.HResult
#endif
                trace hwnd "rebuild-failure" reason ex.HResult ""
                Failed

    let private rebuild reason hwnd = rebuildWith 1 (fun () -> false) reason hwnd

    // ---------------------------------------------------------------- work --

    let private newId () = prefix + Guid.NewGuid().ToString("N")

#if DEBUG
    // Diagnostic state is separate from policy state; elapsed time is not a key.
    let mutable private diagnosticStates = Map.empty
    let mutable private returnReasons: Map<IntPtr, string> = Map.empty
    let private traceChange hwnd action reason state detail =
        try
            let key = hwnd, action, reason
            if diagnosticStates.TryFind key <> Some state then
                diagnosticStates <- diagnosticStates.Add(key, state)
                trace hwnd action reason 0 detail
        with _ -> ()

    let private idClass (entry: Written) original value =
        match value with
        | None -> "unreadable"
        | Some None -> "empty"
        | Some value when entry.id.IsSome && value = entry.id -> "ours-current"
        | Some value when entry.previous.IsSome && value = entry.previous -> "ours-previous"
        | Some value when value = original -> "original"
        | _ -> "other"

    let private desktopClass = function
        | None -> "failed"
        | Some d when d = windowPinnedDesktop -> "window"
        | Some d when d = appPinnedDesktop -> "app"
        | Some _ -> "normal"
#endif

    // Return the exact reading to the caller, without another property-store read.
    let private observedId path hwnd (h: Held) value =
#if DEBUG
        let classification = idClass { h.entry with id = Some h.id } h.original value
        let detail = sprintf "id=%s original=%b" classification (value = Some h.original)
        traceChange hwnd "id-observed" path detail detail
#endif
        value

    let private sameWindow (entry: Written) =
        let hwnd = nativeint entry.hwnd
        let alive = IsWindow(hwnd)
        let pid = if alive then processOf hwnd else 0u
        let result = identity entry alive pid (if alive && pid = entry.pid then startedOf pid else None)
        if result = Same && (entry.cookie |> Option.exists (fun c -> GetProp(hwnd, marker) <> nativeint c)) then Undecided else result

    let private cancelRetry hwnd =
        let retry = retries.TryFind hwnd
        retries <- retries.Remove hwnd
        match retry with
        | Some r ->
            let retained = held.ContainsKey hwnd || given.ContainsKey hwnd ||
                           unpinning.ContainsKey hwnd || stuck.ContainsKey hwnd ||
                           offSavePending.Contains hwnd || damagedWindows.Contains hwnd ||
                           (saved |> List.exists (fun entry -> entry.hwnd = int64 hwnd))
            if not retained && removeRetryMarker (sameWindow r.entry) r.entry.cookie.IsSome retained then
                RemoveProp(hwnd, marker) |> ignore
        | _ -> ()

    let private decline reason hwnd =
#if DEBUG
        let detail = if declined.ContainsKey hwnd then "membership=existing" else "membership=new"
        traceChange hwnd "decline" reason detail detail
#endif
        cancelRetry hwnd
        declined <- declined.Add(hwnd, processOf hwnd)

    let private desktopReading hwnd =
        let mutable desktop = Guid.Empty
        if not VirtualDesktopHelper.IsSupported then Some Guid.Empty, 0
        else
            let hr = VirtualDesktopHelper.TryGetWindowDesktopId(hwnd, &desktop)
            (if hr = 0 && desktop <> Guid.Empty then Some desktop else None), hr

    let private desktopOf hwnd = desktopReading hwnd |> fst

    // Worker-owned guards keep count verification out of registration settling.
    let mutable private orderBusy: Set<IntPtr> = Set.empty
    let mutable private lastOrderRebuild: int option = None
    let mutable private orderRebuiltAt: Map<IntPtr, int> = Map.empty

    let private orderButtonRelationWith readId processOf position front identity pid hwnd =
        let mixed explicitId unassigned =
            if position && orderIdPending explicitId (declined.ContainsKey unassigned) (stuck.ContainsKey unassigned) (given.ContainsKey unassigned) then None
            else Some false
        match identity, readId hwnd with
        | Some(Some a), Some(Some b) -> Some(a = b)
        | Some None, Some None ->
            let otherPid = processOf hwnd
            if pid = 0u || otherPid = 0u then None
            elif pid = otherPid then Some true
            else
                // Compare full native image paths, never just executable names.
                let imagePath processId =
                    let handle = OpenProcess(0x1000u, false, processId)
                    if handle = IntPtr.Zero then None else
                    try
                        let path = StringBuilder(32768)
                        let length = Psapi.GetProcessImageFileName(handle, path, path.Capacity)
                        if length > 0 && length < path.Capacity then Some(path.ToString()) else None
                    finally CloseHandle(handle) |> ignore
                try
                    match imagePath pid, imagePath otherPid with
                    | Some a, Some b -> Some(String.Equals(a, b, StringComparison.OrdinalIgnoreCase))
                    | _ -> None
                with _ -> None
        // Only our unfinished distribution is pending; application IDs stay separate.
        | Some(Some id), Some None -> mixed id hwnd
        | Some None, Some(Some id) -> mixed id front
        | _ -> None

    // A worker turn is one observation: share reads across planning and checks.
    let private positionIds = System.Collections.Generic.Dictionary<IntPtr, string option option>()
    let private positionPids = System.Collections.Generic.Dictionary<IntPtr, uint32>()
    let private positionRelations = System.Collections.Generic.Dictionary<IntPtr * IntPtr, bool option>()
    let private positionDesktops = Collections.Generic.Dictionary<IntPtr, Guid option>()
    let private positionPins = Collections.Generic.Dictionary<IntPtr, bool option>()
    let private clearPositionReads () =
        positionDesktops.Clear()
        positionPins.Clear()
        positionIds.Clear()
        positionPids.Clear()
        positionRelations.Clear()
    let private movementGate = obj()
    let mutable private movingMembers: Map<IntPtr, Set<IntPtr>> = Map.empty
    let mutable private movementVersions: Map<IntPtr, int64> = Map.empty
    // Published on the group thread before the coordinator's queued notification.
    let setPositionMoving group members moving =
        lock movementGate (fun () ->
            if moving then
                movingMembers <- movingMembers.Add(group, Set.ofList members)
                for hwnd in members do
                    movementVersions <- movementVersions.Add(hwnd, 1L + defaultArg (movementVersions.TryFind hwnd) 0L)
            else movingMembers <- movingMembers.Remove(group))
    let private positionMoving members =
        lock movementGate (fun () -> movingMembers |> Map.exists (fun _ moving -> members |> List.exists moving.Contains))
    let private movementVersion members =
        lock movementGate (fun () -> members |> List.map (fun h -> defaultArg (movementVersions.TryFind h) 0L))
    let private cachedRead (cache: System.Collections.Generic.Dictionary<_, _>) read key =
        match cache.TryGetValue key with
        | true, value -> value
        | _ -> let value = read key in cache.[key] <- value; value
    let private positionReadId hwnd = cachedRead positionIds readId hwnd
    let private positionProcessOf hwnd = cachedRead positionPids processOf hwnd

    let private changePin hwnd pin =
#if DEBUG
        use metric = Bemo.Win32.ShellCallTrace.Measure(11)
#endif
        withPinnedView hwnd (fun pins view ->
            let hr = if pin then pins.PinView(view) else pins.UnpinView(view)
            trace hwnd "pin" (if pin then "apply" else "return") hr ""
            hr >= 0)

    let private readPinResult hwnd =
        let mutable result = None
        let mutable hr = 0
        withPinnedViewError hwnd (fun failure -> hr <- failure) (fun pins view ->
            let mutable pinned = 0
            hr <- pins.IsView(view, &pinned)
            if hr >= 0 then result <- Some(pinned <> 0)
            result.IsSome) |> ignore
        result, hr

    let private readPin hwnd = readPinResult hwnd |> fst

    type private OrderPinPending = {
        pid: uint32
        started: int64 option
        cookie: int
        cleanup: bool
        attempts: int
        at: int }

    // Independent of request tokens and registration retry budgets. A separate
    // window property detects handle reuse even within the original process.
    let private orderPinMarker = "WindowTabs.OrderPin.Pending"
    // UTC seconds since 2020 fit a property on both 32-bit and 64-bit builds.
    let private orderPinTimeMarker = "WindowTabs.OrderPin.PendingUtc"
    let private orderPinUtc () = int64 (DateTime.UtcNow - DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds
    let private hasOrderPinMarkers () =
        let mutable hwnd = FindWindowEx(IntPtr.Zero, IntPtr.Zero, null, null)
        let mutable found = false
        while hwnd <> IntPtr.Zero && not found do
            found <- GetProp(hwnd, orderPinMarker) <> IntPtr.Zero
            hwnd <- FindWindowEx(IntPtr.Zero, hwnd, null, null)
        found
    let mutable private orderPins: Map<IntPtr, OrderPinPending> = Map.empty
    let private freshOrderPinIdentity hwnd (entry: OrderPinPending) =
        let alive = IsWindow(hwnd)
        let pid = if alive then processOf hwnd else 0u
        TaskbarOrderPolicy.orderPinIdentity entry.pid entry.started entry.cookie alive pid
            (if pid = entry.pid then startedOf pid else None) (int (GetProp(hwnd, orderPinMarker)))

    let private clearOrderPin hwnd entry =
        let same () = IsWindow(hwnd) && processOf hwnd = entry.pid && GetProp(hwnd, orderPinMarker) = nativeint entry.cookie
        // Invalidate the persisted time first: a leftover cookie must not restore a pin.
        let cleared = TaskbarOrderPolicy.clearOrderPinMarker same
                          (fun () -> RemoveProp(hwnd, orderPinTimeMarker) |> ignore)
                          (fun () -> RemoveProp(hwnd, orderPinMarker) |> ignore)
        if cleared || entry.cleanup && entry.attempts >= 6 then
            orderPins <- orderPins.Remove(hwnd)
        else
            orderPins <- orderPins.Add(hwnd, { entry with cleanup = true; attempts = (if entry.cleanup then entry.attempts + 1 else 1); at = Environment.TickCount })
        if not cleared then trace hwnd "order-pin-cleanup" "remove-failed" -1 ""

    let private finishOrderPin hwnd entry pinned =
        match TaskbarOrderPolicy.orderPinStatus pinned entry.attempts with
        | TaskbarOrderPolicy.PinPending -> false
        | status ->
            clearOrderPin hwnd entry
            if status = TaskbarOrderPolicy.PinExpired then
                trace hwnd "order-pin-abandoned" "retry-limit" -1 ""
            true

    let private restorePendingOrderPin hwnd entry =
        let same () = freshOrderPinIdentity hwnd entry
        let mutable observed = false
        let read () =
            let pin = readPin hwnd
            if not observed then
                observed <- true
                trace hwnd "order-pin-observed" "after-registration" 0 (sprintf "pin=%A" pin)
            pin = Some true
        let restored = TaskbarOrderPolicy.restoreOrderPin same (fun () -> changePin hwnd true) read
        let next = { entry with attempts = entry.attempts + 1; at = Environment.TickCount }
        if not (finishOrderPin hwnd next restored) then orderPins <- orderPins.Add(hwnd, next)
        trace hwnd "order-pin-restore" "position" (if restored then 0 else -1)
            (sprintf "success=%b attempt=%d" restored next.attempts)
#if DEBUG
        TaskbarOrderTrace.write orderTraceGroup "pin-restore"
            (sprintf "request=%d button=%X hwnd=%X success=%b" orderTraceRequest (int64 orderTraceButton) (int64 hwnd) restored)
#endif
        restored

    let private positionDesktopOf hwnd = cachedRead positionDesktops desktopOf hwnd
    let private positionReadPin hwnd = cachedRead positionPins readPin hwnd

    let private observeOrderPin hwnd entry =
        let pinned = positionDesktopOf hwnd = Some windowPinnedDesktop || positionReadPin hwnd = Some true
        not entry.cleanup && freshOrderPinIdentity hwnd entry && finishOrderPin hwnd entry pinned

    let private retryOrderPins final =
        for KeyValue(hwnd, entry) in orderPins do
            if not (IsWindow(hwnd)) || processOf hwnd <> entry.pid || GetProp(hwnd, orderPinMarker) <> nativeint entry.cookie then
                orderPins <- orderPins.Remove(hwnd)
                trace hwnd "order-pin-abandoned" "identity-changed" -1 ""
            elif entry.cleanup then
                if TaskbarOrderPolicy.orderPinDue final Environment.TickCount entry.at (min 5 entry.attempts) then clearOrderPin hwnd entry
            elif not (observeOrderPin hwnd entry) && TaskbarOrderPolicy.orderPinDue final Environment.TickCount entry.at entry.attempts then
                restorePendingOrderPin hwnd entry |> ignore

    // Window properties survive our process, but not destruction of the marked window.
    // Scan once at startup, including windows outside the current tab groups.
    let private recoverOrderPins () =
        let mutable hwnd = FindWindowEx(IntPtr.Zero, IntPtr.Zero, null, null)
        while hwnd <> IntPtr.Zero do
            let cookie = int (GetProp(hwnd, orderPinMarker))
            if cookie <> 0 then
                let pid = processOf hwnd
                let entry = { pid = pid; started = startedOf pid; cookie = cookie; cleanup = false; attempts = 0; at = Environment.TickCount }
                let markedAt = GetProp(hwnd, orderPinTimeMarker).ToInt64()
                if TaskbarOrderPolicy.orderPinRecoverable (orderPinUtc ()) markedAt then
                    orderPins <- orderPins.Add(hwnd, entry)
                    restorePendingOrderPin hwnd entry |> ignore
                else clearOrderPin hwnd entry
            hwnd <- FindWindowEx(IntPtr.Zero, hwnd, null, null)

    let private orderPinWait () =
        orderPins |> Map.toSeq |> Seq.choose (fun (_, entry) ->
            TaskbarOrderPolicy.orderPinRetryDelay (if entry.cleanup then min 5 entry.attempts else entry.attempts) |> Option.map (fun delay ->
                max 0 (delay - int (min (uint32 delay) (uint32 (Environment.TickCount - entry.at))))))
        |> Seq.fold (fun wait delay -> Some(min delay (defaultArg wait delay))) None

    let private orderRebuildState position hwnd =
        let owned = held.TryFind hwnd |> Option.exists (fun h -> h.entry.pin)
        let desktop = if position then positionDesktopOf hwnd else desktopOf hwnd
        let windowPinned = desktop = Some windowPinnedDesktop
        let restorable = position && not owned && windowPinned && positionReadPin hwnd = Some true
        orderPins.TryFind hwnd |> Option.iter (fun entry -> observeOrderPin hwnd entry |> ignore)
        if orderPins.ContainsKey hwnd then TaskbarOrderPolicy.OrderPending
        else TaskbarOrderPolicy.orderRebuildState position owned windowPinned (canRebuildForOrder position owned desktop) restorable

    let private orderWindowReady hwnd =
        IsWindow(hwnd) && hasButton hwnd && onCurrentDesktop hwnd &&
        GetWindowLong(hwnd, -20) &&& (0x80 ||| 0x08000000) = 0 &&
        GetWindowLong(hwnd, -16) &&& 0x40000000 = 0

    // Registration order is not exposed by ITaskbarList. Keep the front
    // registered and move only its peers to the end; never hide a window.
    let private prepareActiveOrder position (token: CancellationToken) members =
        let freshProcessOf = processOf
        let freshDesktopOf = desktopOf
        let desktopOf = if position then positionDesktopOf else desktopOf
        let readId = if position then positionReadId else readId
        let processOf = if position then positionProcessOf else processOf
        let orderButtonRelation = orderButtonRelationWith readId processOf
        let ready hwnd =
            not token.IsCancellationRequested && (not position || not (positionMoving members)) &&
            orderWindowReady hwnd &&
            (let state = orderRebuildState position hwnd
             state = TaskbarOrderPolicy.OrderRebuild || state = TaskbarOrderPolicy.OrderRestorePin)
        match members with
        | front :: rest when not rest.IsEmpty && ready front ->
            let identity = readId front
            let pid = processOf front
            let buttonRelation hwnd = orderButtonRelation position front identity pid hwnd
            // Active retains its existing false-on-unknown selection and call order.
            let sameButton hwnd = buttonRelation hwnd = Some true
            let positionPeers () =
                rest |> List.map (fun hwnd ->
                    let relation = buttonRelation hwnd
                    hwnd, TaskbarOrderPolicy.positionPeer relation (relation = Some true && ready hwnd))
                |> TaskbarOrderPolicy.positionPeers
            // A mixed-application group can have several buttons. Only peers
            // in the front's button participate; other buttons stay untouched.
            let peers, prepared =
                if position then
                    match positionPeers () with
                    | Some peers -> peers, true
                    | None -> [], false
                else rest |> List.filter (fun hwnd -> ready hwnd && sameButton hwnd), true
            let positionComplete () =
                // Recheck the whole request, including peers skipped at preparation.
                // A newly eligible peer also requires a fresh ordered pass.
                // A window that was just registered again reports no desktop or
                // button for a moment (seen on a real machine), so readiness is
                // not asked again here: the peers passed it at preparation.
                // What must still hold is identity and membership of the button.
                let complete =
                    not token.IsCancellationRequested && IsWindow(front) && readId front = identity &&
                    rest |> List.forall (fun hwnd ->
                        match buttonRelation hwnd with
                        | Some true -> IsWindow(hwnd) && List.contains hwnd peers
                        | Some false -> true
                        | None -> false)
#if DEBUG
                if not complete then
                    // Flags only: which part of the final check failed.
                    let flags hwnd =
                        sprintf "window=%b button=%b desktop=%b rebuild=%b exstyle=%b child=%b"
                            (IsWindow(hwnd)) (hasButton hwnd) (onCurrentDesktop hwnd)
                            (canRebuildForOrder position (held.TryFind hwnd |> Option.exists (fun h -> h.entry.pin)) (desktopOf hwnd))
                            (GetWindowLong(hwnd, -20) &&& (0x80 ||| 0x08000000) = 0)
                            (GetWindowLong(hwnd, -16) &&& 0x40000000 = 0)
                    let now = positionPeers ()
                    TaskbarOrderTrace.write orderTraceGroup "final-check"
                        (sprintf "canceled=%b frontReady=%b frontIdSame=%b peersBefore=%d peersNow=%s front: %s"
                            token.IsCancellationRequested (ready front) (readId front = identity) peers.Length
                            (match now with Some l -> string l.Length | None -> "pending") (flags front))
                    for hwnd in rest do
                        let relation = buttonRelation hwnd
                        if relation <> Some false && not (relation = Some true && ready hwnd) then
                            TaskbarOrderTrace.write orderTraceGroup "final-member" (sprintf "relation=%A %s" relation (flags hwnd))
                    TaskbarOrderTrace.write orderTraceGroup "worker-stop" "reason=members-unprepared-or-changed"
#endif
                complete
            // On a real machine the first rebuild of a run sometimes left its window
            // where it was (the reported call succeeded). Rebuilding that window once
            // more at the end of the run moved it reliably; the cause is unknown.
            // A single peer is rebuilt twice as well. Position mode primes it
            // before the ordered pass instead; its actual shell result needs validation.
            let peers = TaskbarOrderPolicy.registrationPeers position peers
#if DEBUG
            TaskbarOrderTrace.write orderTraceGroup "peers" (sprintf "mode=%s count=%d order=%s" (if position then "position" else "active") peers.Length (TaskbarOrderTrace.handles peers))
#endif
            // Uncombined buttons have no common thumbnail order to change.
            let multiple = explorerValue "MMTaskbarEnabled" = Some 1
            if position && not prepared then
#if DEBUG
                // Which condition holds each member back: flags only, no window data.
                for hwnd in rest do
                    let relation = buttonRelation hwnd
                    if relation <> Some false && not (relation = Some true && ready hwnd) then
                        TaskbarOrderTrace.write orderTraceGroup "member-pending"
                            (sprintf "relation=%A window=%b button=%b desktop=%b rebuild=%b exstyle=%b child=%b frontId=%s memberId=%s"
                                relation (IsWindow(hwnd)) (hasButton hwnd) (onCurrentDesktop hwnd)
                                (canRebuildForOrder position (held.TryFind hwnd |> Option.exists (fun h -> h.entry.pin)) (desktopOf hwnd))
                                (GetWindowLong(hwnd, -20) &&& (0x80 ||| 0x08000000) = 0)
                                (GetWindowLong(hwnd, -16) &&& 0x40000000 = 0)
                                (match identity with Some(Some _) -> "explicit" | Some None -> "none" | None -> "unreadable")
                                (match readId hwnd with Some(Some _) -> "explicit" | Some None -> "none" | None -> "unreadable"))
                TaskbarOrderTrace.write orderTraceGroup "worker-skip" "reason=members-unprepared"
#endif
                None
            elif position && peers.IsEmpty then
                // Every other member is known to belong to another button.
                Some(fun () -> Some(positionComplete ()))
            elif alwaysCombined (explorerValue "TaskbarGlomLevel") &&
               (not multiple || (alwaysCombined (explorerValue "MMTaskbarGlomLevel") &&
                                 not (splitAcrossTaskbars (explorerValue "MMTaskbarMode")))) &&
               not peers.IsEmpty then
                let mutable remaining = peers
                Some(fun () ->
                    match remaining with
                    | hwnd :: tail when ready front && ready hwnd && readId front = identity && sameButton hwnd ->
                        let pid = processOf hwnd
                        let started = startedOf pid
                        let desktop = desktopOf hwnd
                        let canRetry () =
                            IsWindow(hwnd) && freshProcessOf hwnd = pid && started.IsSome && startedOf pid = started &&
                            onCurrentDesktop hwnd && freshDesktopOf hwnd = desktop
                        lastOrderRebuild <- Some Environment.TickCount
                        let result =
                            try
                                // Capture the user's pin immediately before deletion. Restoration
                                // must run even after cancellation or a failed registration.
                                let state = orderRebuildState position hwnd
                                if state = TaskbarOrderPolicy.OrderRestorePin then
                                    // Re-read immediately before mutation; never restore from stale planning evidence.
                                    let entry = { pid = freshProcessOf hwnd; started = started; cookie = random.Next(1, Int32.MaxValue); cleanup = false; attempts = 0; at = Environment.TickCount }
                                    if entry.pid <> pid || started.IsNone || freshDesktopOf hwnd <> Some windowPinnedDesktop ||
                                       readPin hwnd <> Some true || not (SetProp(hwnd, orderPinMarker, nativeint entry.cookie)) then Failed
                                    elif not (SetProp(hwnd, orderPinTimeMarker, nativeint (orderPinUtc ()))) || not (freshOrderPinIdentity hwnd entry) then
                                        clearOrderPin hwnd entry
                                        Failed
                                    else
                                        orderPins <- orderPins.Add(hwnd, entry)
                                        let mutable restored = false
                                        let rebuilt =
                                            try rebuildWith TaskbarOrderPolicy.addAttempts canRetry "active-order" hwnd
                                            finally restored <- restorePendingOrderPin hwnd entry
                                        if restored then rebuilt else Failed
                                elif state = TaskbarOrderPolicy.OrderRebuild then
                                    rebuildWith TaskbarOrderPolicy.addAttempts canRetry "active-order" hwnd
                                else Failed
                            finally
                                let now = Environment.TickCount
                                lastOrderRebuild <- Some now
                                orderRebuiltAt <- orderRebuiltAt |> Map.filter (fun _ at -> not (settled now at))
                                orderRebuiltAt <- orderRebuiltAt.Add(hwnd, now)
                        if position then
                            clearPositionReads ()
                        remaining <- tail
                        if result <> Done || token.IsCancellationRequested then Some false
                        elif tail.IsEmpty then Some(not position || positionComplete ())
                        else None
                    | _ ->
#if DEBUG
                        TaskbarOrderTrace.write orderTraceGroup "worker-stop" "reason=readiness-or-identity-changed"
#endif
                        Some false)
            else
#if DEBUG
                TaskbarOrderTrace.write orderTraceGroup "worker-skip" "reason=combining-settings-or-no-peers"
#endif
                None
        | _ ->
#if DEBUG
            TaskbarOrderTrace.write orderTraceGroup "worker-skip" "reason=front-not-ready-or-too-few-members"
#endif
            None

    /// Shared by the desktop coordinator; all collections stay on the shell worker.
    type PositionProgress() =
        let mutable completed: (IntPtr list * (unit -> bool)) list = []
        let attempts = System.Collections.Generic.Dictionary<IntPtr list, int>()
        let readiness = System.Collections.Generic.Dictionary<Set<IntPtr>, bool>()
        let refills = Collections.Generic.Dictionary<IntPtr, int>()
        let invalidationGate = obj()
        let mutable invalidated: Set<IntPtr> = Set.empty
        let mutable notified = 0
        let mutable nextDelay: int option = None
        let mutable desired: IntPtr list = []
        let mutable uncertain: Set<IntPtr list> = Set.empty
        let mutable busy: IntPtr list = []
        member internal this.Busy
            with get() = busy
            and set value = busy <- value
        member this.UpdatePlan(members) = lock invalidationGate (fun () -> desired <- members)
        member internal this.Desired = lock invalidationGate (fun () -> desired)
        member internal this.Uncertain
            with get() = uncertain
            and set value = uncertain <- value
        member this.Invalidate(members) =
            lock invalidationGate (fun () -> invalidated <- Set.union invalidated (Set.ofList members))
        member this.Notify() = Interlocked.Exchange(&notified, 1) |> ignore
        member internal this.Begin() =
            let changed = lock invalidationGate (fun () ->
                let changed = invalidated
                invalidated <- Set.empty
                changed)
            completed <- completed |> List.filter (fun (ordered, _) -> not (ordered |> List.exists changed.Contains))
            nextDelay <- None
            for hwnd in refills.Keys |> Seq.toList do
                if not (IsWindow hwnd) then
                    refills.Remove(hwnd) |> ignore
            for key in attempts.Keys |> Seq.toList do
                if key |> List.exists (fun hwnd -> not (IsWindow hwnd)) then attempts.Remove(key) |> ignore
            Interlocked.Exchange(&notified, 0) <> 0, changed
        member internal this.Refills = refills
        member internal this.Readiness = readiness
        member internal this.Attempts = attempts
        member internal this.NextDelay
            with get() = nextDelay
            and set value = nextDelay <- value
        member internal this.Completed
            with get() = completed
            and set value = completed <- value

    type private PositionRequest = {
        progress: PositionProgress
        movement: Map<IntPtr, int64 list>
    }

    let private preparePositionOrder (progress: PositionProgress) (movement: Map<IntPtr, int64 list>) (token: CancellationToken) members =
        let desktopNotification, changed = progress.Begin()
        let readId = positionReadId
        let processOf = positionProcessOf
        let orderButtonRelation = orderButtonRelationWith readId processOf
        let capture ordered =
            let evidence = ordered |> List.map (fun hwnd ->
                let pid = processOf hwnd
                hwnd, pid, startedOf pid, readId hwnd)
            fun () -> evidence |> List.forall (fun (hwnd, pid, started, id) ->
                IsWindow(hwnd) && processOf hwnd = pid && startedOf pid = started && readId hwnd = id)
        let planValid = capture members
        let relations = positionRelations
        let relation left right =
            let key = if left < right then left, right else right, left
            match relations.TryGetValue key with
            | true, value -> value
            | _ ->
                let value = orderButtonRelation true left (readId left) (processOf left) right
                relations.[key] <- value
                value
        let buttons = TaskbarOrderPolicy.positionButtons relation members
        progress.Completed <- progress.Completed |> List.filter (fun (ordered, valid) ->
            valid () && (buttons |> List.forall (fun button ->
                button.members = ordered || not (button.members |> List.exists (fun h -> List.contains h ordered)))))
        let completed () = progress.Completed |> List.map fst
        let previousAttempts = progress.Attempts |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.toList
        for button in buttons do
            let inherited = TaskbarOrderPolicy.positionInheritedAttempts previousAttempts button.members
            if inherited > 0 then progress.Attempts.[button.members] <- inherited
        for old, _ in previousAttempts do
            if not (buttons |> List.exists (fun button -> button.members = old)) then
                progress.Attempts.Remove(old) |> ignore
        let attempts ordered =
            match progress.Attempts.TryGetValue ordered with true, count -> count | _ -> 0
        let previousReadiness = progress.Readiness |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.toList
        progress.Readiness.Clear()
        for button in buttons do
            let key = Set.ofList button.members
            let states = button.members |> List.map (fun hwnd -> hwnd, orderRebuildState true hwnd)
            let ready = button.certain && (states |> List.forall (fun (hwnd, state) ->
                orderWindowReady hwnd && (state = TaskbarOrderPolicy.OrderRebuild || state = TaskbarOrderPolicy.OrderRestorePin)))
            let previous = TaskbarOrderPolicy.positionPreviousReady previousReadiness key
            let settling = button.members |> List.exists (fun hwnd ->
                orderRebuiltAt.TryFind hwnd |> Option.exists (fun at -> not (settled Environment.TickCount at)))
            let wasUncertain = progress.Uncertain |> Set.exists (fun old -> old |> List.exists key.Contains)
            let notified = TaskbarOrderPolicy.positionButtonNotified desktopNotification changed button.members
            let changedCause = TaskbarOrderPolicy.positionRecoveryReady previous ready settling notified
            let refills = button.members |> List.fold (fun count hwnd ->
                match progress.Refills.TryGetValue hwnd with true, spent -> max count spent | _ -> count) 0
            let count = TaskbarOrderPolicy.positionResolvedAttempts wasUncertain button.certain (attempts button.members)
            progress.Attempts.[button.members] <- count
            let recovered, spent = TaskbarOrderPolicy.positionRecoveryAttempts changedCause refills count
            for hwnd, _ in states do
                progress.Refills.[hwnd] <- spent
            progress.Readiness.[key] <- if settling then defaultArg previous ready else ready
            if recovered <> count then
                progress.Attempts.[button.members] <- recovered
#if DEBUG
                TaskbarOrderTrace.write orderTraceGroup "button-recovered"
                    (sprintf "request=%d button=%X failures=%d refills=%d reason=ready" orderTraceRequest (int64 button.members.Head) count spent)
#endif
        progress.Uncertain <- buttons |> List.filter (fun b -> not b.certain) |> List.map (fun b -> b.members) |> Set.ofList
        let pending = TaskbarOrderPolicy.pendingPositionButtons (completed ()) buttons
        let mutable remaining = pending |> List.filter (fun button -> TaskbarOrderPolicy.positionButtonCanAttempt (TaskbarOrderPolicy.positionButtonNotified desktopNotification changed button.members) (attempts button.members))
        // Unknown relations are retried without mutating any uncertain button.
        let uncertain = buttons |> List.filter (fun button -> not button.certain)
        for button in uncertain do
            let count = attempts button.members
            progress.Attempts.[button.members] <- count + 1
            TaskbarOrderPolicy.positionRetry false false count |> Option.iter (fun delay ->
                progress.NextDelay <- Some(min delay (defaultArg progress.NextDelay delay)))
        let interrupted ordered =
            TaskbarOrderPolicy.positionInterrupted (positionMoving ordered)
                (ordered |> List.map (fun h -> movement.[h])) (ordered |> List.map (fun h -> movementVersion [h]))
        let mutable current: (IntPtr list * (unit -> bool) * (unit -> bool option)) option = None
        let planUnchanged () =
            TaskbarOrderPolicy.positionPlanUnchanged (planValid ()) buttons (TaskbarOrderPolicy.positionButtons relation members)
        let replan () =
            current <- None
            progress.Busy <- []
            orderBusy <- Set.empty
            if not token.IsCancellationRequested then
                for button in buttons do
                    let count = attempts button.members
                    progress.Attempts.[button.members] <- count + 1
                    TaskbarOrderPolicy.positionRetry false false count |> Option.iter (fun delay ->
                        progress.NextDelay <- Some(min delay (defaultArg progress.NextDelay delay)))
            Some false
#if DEBUG
        for button in buttons do
            TaskbarOrderTrace.write orderTraceGroup "button-plan"
                (sprintf "request=%d button=%X count=%d result=%s order=%s" orderTraceRequest (int64 button.members.Head) button.members.Length
                    (if not button.certain then "pending-identity" elif button.members.Length < 2 then "singleton"
                     elif List.contains button.members (completed ()) then "retained" else "pending")
                    (TaskbarOrderTrace.handles button.members))
#endif
        let finish () =
            if token.IsCancellationRequested then Some false
            elif not (planUnchanged ()) then replan ()
            elif remaining.IsEmpty && current.IsNone then
                progress.Completed <- progress.Completed |> List.filter (fun (_, valid) -> valid ())
                // Identity can change after successful calls. Retry the lost proof
                // with the same per-button budget instead of silently stopping.
                if progress.NextDelay.IsNone then
                    for button in TaskbarOrderPolicy.pendingPositionButtons (completed ()) buttons do
                        let count = attempts button.members
                        TaskbarOrderPolicy.positionRetry false token.IsCancellationRequested count |> Option.iter (fun delay ->
                            progress.Attempts.[button.members] <- count + 1
                            progress.NextDelay <- Some(min delay (defaultArg progress.NextDelay delay)))
                Some(TaskbarOrderPolicy.positionButtonsComplete (completed ()) buttons)
            else None
        let recordResult (ordered: IntPtr list) succeeded =
            for hwnd in ordered do
                let spent = match progress.Refills.TryGetValue hwnd with true, value -> value | _ -> 0
                progress.Refills.[hwnd] <- TaskbarOrderPolicy.positionRecoveryRefills succeeded spent
            if TaskbarOrderPolicy.positionCountFailure token.IsCancellationRequested (interrupted ordered) succeeded then
                let count = attempts ordered
                progress.Attempts.[ordered] <- count + 1
                TaskbarOrderPolicy.positionRetry false false count |> Option.iter (fun delay ->
                    progress.NextDelay <- Some(min delay (defaultArg progress.NextDelay delay)))
#if DEBUG
            TaskbarOrderTrace.write orderTraceGroup "button-result"
                (sprintf "request=%d button=%X count=%d result=%s" orderTraceRequest (int64 (List.head ordered)) (List.length ordered) (if succeeded then "completed" else "pending"))
#else
            ()
#endif
        let rec step () =
            if token.IsCancellationRequested then Some false
            elif current |> Option.exists (fun (ordered, _, _) -> interrupted ordered) then
                current <- None
                progress.Busy <- []
                orderBusy <- Set.empty
                Some false
            elif not (planUnchanged ()) then replan ()
            else
                match current with
                | Some(ordered, valid, next) when interrupted ordered || not (TaskbarOrderPolicy.positionButtonUnchanged relation progress.Desired ordered) ->
                    current <- None
                    progress.Busy <- []
                    orderBusy <- Set.empty
                    Some false
                | Some(ordered, valid, next) ->
                    progress.Busy <- ordered
                    orderBusy <- Set.ofList ordered
#if DEBUG
                    orderTraceButton <- ordered.Head
                    TaskbarOrderTrace.write orderTraceGroup "button-step" (sprintf "request=%d button=%X order=%s" orderTraceRequest (int64 ordered.Head) (TaskbarOrderTrace.handles ordered))
#endif
                    try
                        match next () with
                        | None -> None
                        | Some succeeded ->
                            current <- None
                            progress.Busy <- []
                            orderBusy <- Set.empty
                            if token.IsCancellationRequested || interrupted ordered then Some false
                            elif not (planUnchanged ()) then replan ()
                            else
                                if succeeded && valid () then
                                    progress.Completed <- (ordered, valid) :: progress.Completed
                                recordResult ordered (succeeded && valid ())
                                finish ()
                    with _ ->
                        current <- None
                        progress.Busy <- []
                        orderBusy <- Set.empty
                        recordResult ordered false
                        finish ()
                | None when progress.Desired <> members -> Some false
                | None when remaining |> List.exists (fun b -> interrupted b.members) -> Some false
                | None ->
                    match remaining with
                    | [] -> finish ()
                    | button :: tail ->
                        remaining <- tail
                        let ordered = button.members
                        progress.Busy <- ordered
                        orderBusy <- Set.ofList ordered
#if DEBUG
                        orderTraceButton <- ordered.Head
                        TaskbarOrderTrace.write orderTraceGroup "button-start" (sprintf "request=%d button=%X order=%s" orderTraceRequest (int64 ordered.Head) (TaskbarOrderTrace.handles ordered))
#endif
                        try
                            // Retain identity evidence, never the transient ready result.
                            let identityValid = capture ordered
                            let excluded = ordered |> List.filter (fun hwnd -> orderRebuildState true hwnd = TaskbarOrderPolicy.OrderPreserve)
                            let eligible = ordered |> List.filter (fun hwnd -> not (List.contains hwnd excluded))
                            let valid () = identityValid () && (ordered |> List.filter (fun hwnd -> orderRebuildState true hwnd = TaskbarOrderPolicy.OrderPreserve)) = excluded
#if DEBUG
                            if not excluded.IsEmpty then
                                TaskbarOrderTrace.write orderTraceGroup "pin-preserved"
                                    (sprintf "request=%d button=%X count=%d reason=pin-service-unavailable" orderTraceRequest (int64 ordered.Head) excluded.Length)
#endif
                            let prepared =
                                if eligible.Length < 2 then Some(fun () -> Some(valid ()))
                                else prepareActiveOrder true token eligible
                            match prepared with
                            | Some next ->
                                current <- Some(ordered, valid, next)
                                step ()
                            | None ->
                                progress.Busy <- []
                                orderBusy <- Set.empty
                                recordResult ordered false
                                finish ()
                        with _ ->
                            progress.Busy <- []
                            orderBusy <- Set.empty
                            recordResult ordered false
                            finish ()
        Some step

    /// Left as it is; listed for the next start, never touched again in this run.
    let private keep reason hwnd (entry: Written) =
        stuck <- stuck.Add(hwnd, entry)
        decline reason hwnd

    /// Writes the window's own value back if it still carries an ID of ours.
    /// An application that set a value of its own since keeps it.
    let private giveBackCore off unpinned reason hwnd (entry: Written) (original: string option) desktop =
        try
#if DEBUG
            // Keep the initiating reason through deferred unpin completion.
            if reason <> "unpin-observed" || not (returnReasons.ContainsKey hwnd) then
                returnReasons <- returnReasons.Add(hwnd, reason)
#endif
            let current = if off then readId hwnd else None
            match (if offReturn (not off) current then Same else sameWindow entry) with
            | Gone ->
#if DEBUG
                traceChange hwnd "restore-skip" reason "gone" "identity=gone"
#endif
                ()
            | Undecided ->
#if DEBUG
                traceChange hwnd "restore-skip" reason "undecided" "identity=undecided"
#endif
                keep "restore-identity" hwnd entry
            | Same ->
                match (if off then current else readId hwnd) with
                | None ->
                    trace hwnd "restore-failure" reason 0 "unreadable"
                    keep "restore-unreadable" hwnd entry
                | Some current ->
#if DEBUG
                    if held.ContainsKey hwnd then
                        let detail = sprintf "id=%s original=%b" (idClass entry original (Some current)) (current = original)
                        traceChange hwnd "id-observed" "give-back" detail detail
#endif
                    // Only the off path trusts the prefix without generation evidence.
                    let owned = offReturn (not off) (Some current) || ownsGeneration entry current
                    if owned then
                        let live = desktopOf hwnd
                        if entry.pin && live.IsNone && not unpinned then invalidOp "Window pin state unavailable."
                        let removing = unpinBeforeReturn entry current live && not unpinned
                        if removing && not (changePin hwnd false) then
                            invalidOp "Window pin return failed."
                        if removing && readPin hwnd <> Some false then
                            stuck <- stuck.Remove hwnd
                            unpinning <- unpinning.Add(hwnd, { entry = entry; original = original; desktop = desktop; at = Environment.TickCount })
                        else
                            let hr = try setId hwnd original with ex -> ex.HResult
                            lastWrite <- Environment.TickCount
                            trace hwnd "restore" reason hr (if original.IsSome then "own" else "empty")
                            if readId hwnd = Some original then
                                stuck <- stuck.Remove hwnd
                                given <- given.Add(hwnd, { entry = { entry with phase = Returned }
                                                           desktop = desktop; at = lastWrite; rebuilt = false; retried = false; paused = false; confirmed = false; returnObservation = None; slow = false })
                            else
                                // A failed ID return must not strand our window unpinned.
                                if (removing || unpinned) && sameWindow entry = Same && ownsGeneration entry (readId hwnd |> Option.flatten) then
                                    changePin hwnd true |> ignore
                                keep "restore-readback-failed" hwnd entry
                    elif current = original then
#if DEBUG
                        let detail = sprintf "already-original id=%s release=%s" (idClass entry original (Some current)) (defaultArg (returnReasons.TryFind hwnd) reason)
                        traceChange hwnd "restore-skip" reason detail detail
#endif
                        stuck <- stuck.Remove hwnd
                        given <- given.Add(hwnd, { entry = { entry with phase = Returned }; desktop = desktop
                                                   at = Environment.TickCount; rebuilt = false; retried = false; paused = false; confirmed = false; returnObservation = None; slow = false })
                    else
                        trace hwnd "leave" reason 0 (if entry.id.IsNone && isOurs current then "legacy-unknown-generation" else "application-changed")
                        keep "restore-application-changed" hwnd entry
        with ex ->
            trace hwnd "restore-failure" reason ex.HResult "exception"
            keep "restore-exception" hwnd entry

    let private giveBackTo reason hwnd entry original desktop =
        giveBackCore false false reason hwnd entry original desktop

    /// A closed window needs no ID read; a live reused handle remains protected.
    let private cleanupClosedOff () =
        let closed = offSavePending |> Set.filter (fun hwnd -> not (IsWindow hwnd))
        if not closed.IsEmpty then
            let remaining = listed () |> List.filter (fun e -> not (closed.Contains(nativeint e.hwnd)))
            let pending, rows = finishClosedOff (trySaveFile remaining) closed offSavePending stuck
            offSavePending <- pending
            stuck <- rows

    /// Adopt the live identity and ID so ordinary pin return and verification
    /// follow the actual button, not the stale journal generation.
    let private returnOff hwnd (record: Written option) =
        if unpinning.ContainsKey hwnd then true
        else
            match readId hwnd with
            | current when offReturn false current ->
                try
                    let existing =
                        record |> Option.bind (fun entry ->
                            let original =
                                match held.TryFind hwnd with
                                | Some h -> Some h.original
                                | None -> unseal entry.secret
                            if offCanUseRecord (sameWindow entry) entry (Option.flatten current) original then
                                original |> Option.map (fun value -> entry, value)
                            else None)
                    match existing with
                    | Some(entry, original) ->
                        let desktop = returnDesktop (desktopOf hwnd)
                        held <- held.Remove hwnd
                        filed <- filed.Remove hwnd
                        given <- given.Remove hwnd
                        stuck <- stuck.Add(hwnd, entry)
                        offSavePending <- offSavePending.Remove hwnd
                        giveBackTo "off-ours" hwnd entry original desktop
                        true
                    | None ->
                        let pid = processOf hwnd
                        let started = startedOf pid
                        let source = offSource (IsWindow hwnd) pid started record
                        let opened = source |> Option.bind (fun e -> unseal e.secret)
                        let original = offOriginal opened
                        let cookie = GetProp(hwnd, marker).ToInt64()
                        let entry =
                            { hwnd = int64 hwnd; pid = pid
                              started = defaultArg started 0L
                              phase = Applied; secret = if opened.IsSome then source |> Option.bind (fun e -> e.secret) else None
                              id = Option.flatten current; previous = None
                              cookie = if cookie > 0L && cookie <= int64 Int32.MaxValue then Some(int cookie) else None
                              pin = source |> Option.exists (fun e -> e.pin) }
                        let desktop = returnDesktop (desktopOf hwnd)
                        let remaining = listed () |> List.filter (fun e -> e.hwnd <> int64 hwnd)
                        if trySaveFile (entry :: remaining) then
                            held <- held.Remove hwnd
                            filed <- filed.Remove hwnd
                            given <- given.Remove hwnd
                            stuck <- stuck.Add(hwnd, entry)
                            offSavePending <- offSavePending.Remove hwnd
                            giveBackCore true false "off-ours" hwnd entry original desktop
                            true
                        else false
                with ex ->
                    trace hwnd "restore-failure" "off-ours" ex.HResult "exception"
                    false
            | current ->
                if discardOffStuck false current then
                    // If a failed target changed its own ID, persist the removal first.
                    let pending = offSavePending.Contains hwnd
                    if not pending || trySaveFile (listed () |> List.filter (fun e -> e.hwnd <> int64 hwnd)) then
                        stuck <- stuck.Remove hwnd
                        offSavePending <- offSavePending.Remove hwnd
                        true
                    else false
                else true

    /// Failed preparation must not fall through to held/given release or Gone cleanup.
    let private returnOffKeeping hwnd record =
        if not (returnOff hwnd record) then
            record |> Option.iter (fun entry ->
                offSavePending <- offSavePending.Add hwnd
                held <- held.Remove hwnd
                filed <- filed.Remove hwnd
                given <- given.Remove hwnd
                stuck <- stuck.Add(hwnd, entry))

    let private returnOffKnown () =
        let records = listed () |> List.map (fun e -> nativeint e.hwnd, e) |> Map.ofList
        let windows = Set.unionMany [observed; damagedWindows; records |> Map.toSeq |> Seq.map fst |> Set.ofSeq]
        for hwnd in windows do returnOffKeeping hwnd (records.TryFind hwnd)

    /// A successful command is never repeated while its observation is pending.
    let private finishUnpins final =
        for KeyValue(hwnd, u) in unpinning do
            match sameWindow u.entry with
            | Gone -> unpinning <- unpinning.Remove hwnd
            | Undecided ->
                unpinning <- unpinning.Remove hwnd
                keep "unpin-identity" hwnd u.entry
            | Same ->
                let state = readPin hwnd
                if state = Some false || final || settled Environment.TickCount u.at then
                    unpinning <- unpinning.Remove hwnd
                    if state = Some true then
                        // Keep the applied record while our protection is still present.
                        keep "unpin-still-pinned" hwnd u.entry
                    else
                        // On expiry attempt the original ID even if IsView is unavailable.
                        // A failed write compensates only our own removed protection.
                        giveBackCore false true "unpin-observed" hwnd u.entry u.original u.desktop
#if DEBUG
                    trace hwnd "pin-return-state" "observed" 0
                        (sprintf "pin=%A original=%b" (readPin hwnd) (readId hwnd = Some u.original))
#endif
                    replan <- true

    /// The entry leaves `held` only once the give-back is done, failed into
    /// `stuck` or left to the application: it is never dropped on the way.
    let private release' reason hwnd =
        if reason <> "pin-lost" then cancelRetry hwnd
        let holding = held.TryFind hwnd
#if DEBUG
        let detail = sprintf "held=%b" holding.IsSome
        traceChange hwnd "release-enter" reason detail detail
#endif
        match holding with
        | Some h ->
            giveBackTo reason hwnd h.entry h.original (filed.TryFind hwnd |> Option.map (fun key -> key.desktop))
            held <- held.Remove hwnd
        | None -> ()
        filed <- filed.Remove hwnd

    /// Startup, whatever the setting, once the startup restore is done:
    /// windows that an earlier run left with an ID of ours get their own value
    /// back; windows it gave back are checked. What cannot be decided is kept.
    let private recover off =
        recoverOrderPins ()
        let text =
            try
                if File.Exists(recoveryPath) then Some(File.ReadAllText(recoveryPath, Encoding.ASCII)) else None
            with ex ->
                trace IntPtr.Zero "file-failure" "read" ex.HResult ""
                damagedJournal <- true
                putAside true
                None
        let entries, damaged = match text with Some text -> parse text | None -> [], false
        // Kept aside for diagnosis; the lines that could be read are handled.
        if damaged then
            damagedJournal <- true
            damagedWindows <- text |> Option.map damagedHandles |> Option.defaultValue Set.empty
            for hwnd in damagedWindows do trace hwnd "keep" "damaged-row" 0 ""
            putAside false
        saved <- entries
        let mutable alive = 0
        if off then
            for entry in entries do stuck <- stuck.Add(nativeint entry.hwnd, entry)
        for entry in entries do
            let hwnd = nativeint entry.hwnd
            if off && offReturn false (readId hwnd) then
                alive <- alive + 1
                returnOffKeeping hwnd (Some entry)
            else
                match (if damagedWindows.Contains hwnd then Undecided else sameWindow entry) with
                | Gone -> stuck <- stuck.Remove hwnd
                | Undecided ->
                    alive <- alive + 1
                    trace hwnd "keep" "undecided" 0 ""
                    keep "recover-identity" hwnd entry
                | Same ->
                    alive <- alive + 1
                    let desktop = desktopOf hwnd
                    match entry.phase with
                    | Returned ->
                        stuck <- stuck.Remove hwnd
                        given <- given.Add(hwnd, { entry = entry; desktop = desktop; at = Environment.TickCount; rebuilt = false; retried = false; paused = false; confirmed = false; returnObservation = None; slow = false })
                    | Applied ->
                        match unseal entry.secret with
                        | Some original -> giveBackTo "startup-leftover" hwnd entry original desktop
                        | None ->
                            // On retains the unknown original for a later start.
                            trace hwnd "keep" (if entry.secret = Some "unknown-original" then "legacy-unknown-original" else "unseal-failure") 0 ""
                            keep "recover-original-unavailable" hwnd entry
        if off then
            for hwnd in damagedWindows do
                returnOffKeeping hwnd (entries |> List.tryFind (fun e -> e.hwnd = int64 hwnd))
            stuck <- stuck |> Map.filter (fun hwnd _ -> not (discardOffStuck (offSavePending.Contains hwnd) (readId hwnd)))
        trace IntPtr.Zero "recover" "startup" 0 (sprintf "listed=%d alive=%d damaged=%b" entries.Length alive damaged)
        saveIfChanged ()

    let private clearRetries () =
        for KeyValue(hwnd, _) in retries do cancelRetry hwnd

    let private releaseAll reason =
        clearRetries ()
        if reason = "disable" then returnOffKnown ()
        let windows = held |> Map.toList |> List.map fst
        for hwnd in windows do
            match held.TryFind hwnd with
            | Some h ->
                match sameWindow h.entry with
                | Same -> release' reason hwnd
                | Undecided ->
                    held <- held.Remove hwnd
                    keep "release-identity" hwnd h.entry
                | Gone -> held <- held.Remove hwnd
            | None -> ()
        lastProcessed <- None
        filed <- Map.empty
        slotState <- Map.empty
        checks <- Map.empty
        lastDesired <- Map.empty
        waiting <- false
        replan <- false
        trace IntPtr.Zero "release" reason 0 (sprintf "windows=%d" windows.Length)
        saveIfChanged ()

    /// Prefer Shell evidence. If counting is unavailable, an identified window
    /// with its original value read back can finish without guessing a rebuild.
    /// Other failures retain the durable row but do not keep observation alive.
    let private verifyGiven (counts: Lazy<CountReading>) final =
        let now = Environment.TickCount
        let mutable completed = false
        // Keep the row and its identity marker until its durable removal succeeds.
        // A failed save is retried on the next hand-over without repeating Shell work.
        let finish hwnd (g: Given) =
            given <- given.Add(hwnd, { g with confirmed = true })
            let remaining = listed () |> List.filter (fun e -> e.hwnd <> int64 hwnd)
            if trySaveFile remaining then
                given <- given.Remove hwnd
                completed <- true
                if not (retries.ContainsKey hwnd) && g.entry.cookie.IsSome && sameWindow g.entry = Same then RemoveProp(hwnd, marker) |> ignore
        let due = given |> Map.filter (fun h g -> not g.paused && (g.confirmed || (onCurrentDesktop h && returnedCheckDue final g.slow now g.at)))
        for KeyValue(hwnd, g) in due do
            let pause reason =
                trace hwnd "verify" reason 0 ""
                given <- given.Add(hwnd, { g with paused = true })
                // A paused bound member no longer gates a shared-only destination.
                replan <- true
            match sameWindow g.entry with
            | Gone -> given <- given.Remove hwnd
            | Undecided -> pause "given-identity"
            | Same when g.confirmed -> finish hwnd g
            | Same ->
                let original = unseal g.entry.secret
                let current = readId hwnd
                let desktop = desktopOf hwnd
                let observedAt = Environment.TickCount
                let observation, pinVerified =
                    match original with
                    | Some value -> returnedPinObservation g.entry true value current observedAt g.returnObservation desktop
                    | None -> None, false
                let slow = not pinVerified && observation.IsNone
                if slow <> g.slow then replan <- true
                let g = { g with returnObservation = observation; slow = slow }
                given <- given.Add(hwnd, g)
                match original with
                | Some original when current = Some original && pinVerified ->
                    let carriers =
                        Set.unionMany [observed; held |> Map.toSeq |> Seq.map fst |> Set.ofSeq
                                       stuck |> Map.toSeq |> Seq.map fst |> Set.ofSeq]
                        |> Set.remove hwnd
                    let ids = [g.entry.id; g.entry.previous] |> List.choose id |> List.distinct
                    let outcomes =
                        ids |> List.map (fun id ->
                            let holders =
                                match countMap counts.Value with
                                | Some m when defaultArg (m.TryFind id) 0 > 0 ->
                                    carriers |> Seq.filter (fun h -> hasButton h && onCurrentDesktop h && readId h = Some(Some id)) |> Seq.length
                                | _ -> 0
                            givenVerdict g.rebuilt (countMap counts.Value) (Some id) holders)
                    let outcome =
                        if ids.IsEmpty || List.contains GivenUnverified outcomes then GivenUnverified
                        elif List.contains GivenStuck outcomes then GivenStuck
                        elif List.contains RebuildGiven outcomes then RebuildGiven
                        else Refiled
                    let valueOnly = outcome = GivenUnverified && not ids.IsEmpty && returnWithoutShell g.retried counts.Value
                    match (if valueOnly then Refiled else outcome) with
                    | Refiled ->
                        let reason = if not valueOnly then "given-back" else
                                     match counts.Value with Configuration -> "given-value-only-configuration" | _ -> "given-value-only-unavailable"
                        trace hwnd "verify" reason 0 ""
#if DEBUG
                        let detail = sprintf "release=%s" (defaultArg (returnReasons.TryFind hwnd) "startup")
                        traceChange hwnd "return-complete" reason detail detail
#endif
                        finish hwnd g
                    | GivenUnverified when retryGivenCount final g.retried counts.Value ->
                        given <- given.Add(hwnd, { g with retried = true; at = observedAt })
                    | GivenUnverified -> pause "given-unverified"
                    | GivenStuck -> pause "given-stuck"
                    | RebuildGiven ->
                        let currentDesktop = desktopOf hwnd
                        if not (canRebuildReturned g.entry.pin pinVerified desktop currentDesktop) then
                            // A transient reread must not permanently pause a return.
                            given <- given.Add(hwnd, { g with returnObservation = None;
                                                              slow = returnedRebuildSlow currentDesktop; at = Environment.TickCount })
                            replan <- true
                        elif not final then
                            match rebuild "given-back" hwnd with
                            | Done -> given <- given.Add(hwnd, { g with rebuilt = true; at = Environment.TickCount })
                            | Failed -> pause "given-rebuild-failed"
                            | Away -> ()
                | Some original when current = Some original && g.entry.pin ->
                    // Unverifiable pins retain their row without gating the group.
                    given <- given.Add(hwnd, { g with at = observedAt })
                | _ -> pause "given-value-unverified"
        completed

#if DEBUG
    let private retryVerification = System.Collections.Generic.Dictionary<IntPtr, int * int>()
    let private retryResult members verdict =
        for hwnd in members do
            match retryVerification.TryGetValue hwnd with
            | true, (attempt, at) ->
                Bemo.Win32.ShellCallTrace.Retry(verdict, attempt, Environment.TickCount - at)
                retryVerification.Remove hwnd |> ignore
            | _ -> ()
#endif

#if DEBUG
    let mutable private awayCountAt = 0
#endif

    let private scheduleIdRetry hwnd (h: Held) value =
        if externallyChangedId h.id value &&
           not (retries.TryFind hwnd |> Option.exists (fun r -> r.pending)) then
            let attempt = retries.TryFind hwnd |> Option.map (fun r -> externalRetryAttempt Environment.TickCount r.at r.attempt) |> Option.defaultValue 1
            retries <- retries.Add(hwnd, { entry = h.entry; original = h.original; attempt = attempt
                                           at = Environment.TickCount; members = retryMembership hwnd retryGroups
                                           pending = true; externalId = true; observation = None })
            trace hwnd "id-observed" (if value = Some None then "cleared" else "changed") 0 ""
            trace hwnd "retry" "id-changed" 0 (sprintf "attempt=%d wait-ms=%d" attempt (retryWaitMs attempt))
            checks <- checks |> Map.filter (fun _ c -> not (List.contains hwnd c.members))
            replan <- true

    let private observeIds (s: Snapshot) =
        let now = Environment.TickCount
        let targets = lock observationGate (fun () ->
            let slow = uint32 (now - slowIdReadAt) >= 30000u
            if slow then slowIdReadAt <- now
            let targets = monitored |> Set.filter (fun hwnd ->
                idObservationDue now (nameChanges.TryFind hwnd) (idReadAt.TryFind hwnd) slow)
            for hwnd in targets do
                nameChanges <- nameChanges.Remove hwnd
                idReadAt <- idReadAt.Add(hwnd, now)
            targets)
        if s.enabled && not targets.IsEmpty then
            let members = s.groups |> List.collect snd |> Set.ofList
            for hwnd in targets do
                match held.TryFind hwnd, filed.TryFind hwnd with
                | Some h, Some key when not (s.excluded.Contains hwnd) &&
                                       members.Contains hwnd &&
                                       not (pinSettling h.pinPending h.lostDesktop) &&
                                       verificationHere s.current key.desktop (fun () -> onCurrentDesktop hwnd) &&
                                       sameWindow h.entry = Same ->
                    scheduleIdRetry hwnd h (readId hwnd)
                | _ -> ()

    let private verify (s: Snapshot) seq =
        let now = Environment.TickCount
        let due = checks |> Map.filter (fun key c ->
            not (c.members |> List.exists orderBusy.Contains) &&
            (c.members |> List.forall (fun hwnd -> orderRebuiltAt.TryFind hwnd |> Option.forall (settled now))) && verificationHere s.current key.desktop (fun () -> c.members |> List.forall onCurrentDesktop) && c.seq < seq && settled now c.at && (c.members |> List.forall (fun h -> held.TryFind h |> Option.forall (fun h -> not (pinSettling h.pinPending h.lostDesktop)))))
        let counts = lazy (readCounts ())
        for KeyValue(key, c) in due do
            let expected = c.members |> List.filter hasButton |> List.length
            let actual = countMap counts.Value |> Option.bind (fun m -> m.TryFind c.id) |> Option.defaultValue 0
            let detail = sprintf "group=%X expected=%d actual=%d" (int64 key.group) expected actual
            match verdict c.rebuilt expected (countMap counts.Value) c.id (fun () -> c.members |> List.map (fun hwnd ->
                let value = readId hwnd
                hwnd, (match held.TryFind hwnd with Some h -> observedId "verify" hwnd h value | None -> value))) with
            | Merged ->
#if DEBUG
                retryResult c.members "merged"
#endif
                trace IntPtr.Zero "verify" "merged" 0 detail
                checks <- checks.Remove key
            | Declined off ->
#if DEBUG
                retryResult c.members "application-changed"
#endif
                // Use the same bounded repair as the name-change observer.
                for hwnd in off do
                    held.TryFind hwnd |> Option.iter (fun h -> scheduleIdRetry hwnd h (readId hwnd))
                checks <- checks.Remove key
                replan <- true
            | RebuildOnce ->
                let mutable rebuiltCount = 0
                for hwnd in c.members do
                    match held.TryFind hwnd with
                    | Some h when sameWindow h.entry = Same && canRebuild h.entry.pin (desktopOf hwnd) && (readId hwnd |> observedId "verify-rebuild" hwnd h) = Some(Some c.id) ->
                        if rebuild "verify" hwnd = Done then rebuiltCount <- rebuiltCount + 1
                    | _ -> ()
#if DEBUG
                trace IntPtr.Zero "verify" "short-rebuild" 0 (sprintf "%s rebuilt=%d" detail rebuiltCount)
#endif
                checks <- checks.Add(key, { c with rebuilt = true; at = Environment.TickCount; seq = seq })
            | Short ->
#if DEBUG
                retryResult c.members "short"
#endif
                // Which window stays out cannot be told: the whole button
                // is given back, and this set of windows is not tried again.
                trace IntPtr.Zero "verify" "short" 0 detail
                refused <- refused.Add(Set.ofList c.members)
                for hwnd in c.members do release' "short" hwnd
                checks <- checks.Remove key
                slotState <- slotState.Remove key
                replan <- true
            | Unverified when retryCount c.retried counts.Value ->
                checks <- checks.Add(key, { c with retried = true; seq = seq; at = now })
            | Unverified ->
#if DEBUG
                retryResult c.members "unverified"
#endif
                trace IntPtr.Zero "verify" "unverified" 0 detail
                checks <- checks.Remove key
#if DEBUG
        if uint32 (now - awayCountAt) >= 5000u && not held.IsEmpty then
            awayCountAt <- now
            match countMap counts.Value with
            | Some buttons ->
                let ids = held |> Map.toSeq |> Seq.map (fun (_, h) -> h.id) |> Set.ofSeq
                let mutable missing = 0
                let mutable counted = 0
                for id in ids do
                    let actual = defaultArg (buttons.TryFind id) 0
                    if actual > 0 then
                        let here = observed |> Seq.exists (fun hwnd -> hasButton hwnd && onCurrentDesktop hwnd && readId hwnd = Some(Some id))
                        if not here then
                            missing <- missing + 1
                            counted <- counted + actual
                trace IntPtr.Zero "verify-away" "counts" 0 (sprintf "ids=%d unmatched-ids=%d unmatched-count=%d" ids.Count missing counted)
            | None -> ()
#endif
        let completed = verifyGiven counts false
        replan <- replan || resumeAfterReturn s.enabled completed


    let private finishPin hwnd (h: Held) =
        let fail reason =
#if DEBUG
            let detail = sprintf "pin=%b pending=%b issued=%b" h.entry.pin h.pinPending h.pinIssued
            traceChange hwnd "finish-pin-failed" reason detail detail
#endif
            decline reason hwnd
            release' reason hwnd
            replan <- true
        if sameWindow h.entry <> Same || (readId hwnd |> observedId "finish-pin" hwnd h) <> Some(Some h.id) then
            fail "pin-changed"
        else
            match pinObservation Environment.TickCount h.pinAt h.pinIssued (desktopOf hwnd) with
            | PinReady -> held <- held.Add(hwnd, { h with pinPending = false })
            | PinIssue ->
                if changePin hwnd true then
                    let pending = { h with pinIssued = true; pinAt = Environment.TickCount }
                    held <- held.Add(hwnd, { pending with pinPending = desktopOf hwnd <> Some windowPinnedDesktop })
                else fail "pin-command-failed"
            | PinWait -> ()
            | PinExpired -> fail "pin-unverified"

    let private finishPins () =
        for KeyValue(hwnd, h) in held do
            if h.pinPending then finishPin hwnd h
            elif h.entry.pin && sameWindow h.entry = Same && pinLossCheckDue Environment.TickCount h.lostRejectedAt then
                let live, hr = desktopReading hwnd
                let now = Environment.TickCount
                let candidate, desktopConfirmed = lostPinObservation now h.lostAt h.lostDesktop live
                let view, viewHr = if desktopConfirmed then readPinResult hwnd else None, 0
                let candidate, confirmed = corroboratePinLoss candidate desktopConfirmed view
                held <- held.Add(hwnd, { h with lostDesktop = candidate;
                                               lostAt = (if candidate = h.lostDesktop then h.lostAt else now);
                                               lostRejectedAt = pinLossRejectedAt Environment.TickCount desktopConfirmed view })
                if confirmed && settled now h.pinAt then
#if DEBUG
                    let elapsed at = at |> Option.map (fun t -> uint32 (now - t) |> string) |> Option.defaultValue "none"
                    let exe =
                        try
                            use process = System.Diagnostics.Process.GetProcessById(int h.entry.pid)
                            process.ProcessName + ".exe"
                        with _ -> "unknown"
                    trace IntPtr.Zero "pin-lost-observation" "confirmed" hr
                        (sprintf "desktop=%s previous=%s observation-ms=%d apply-ms=%d rebuild-ms=%s switch-ms=%s exe=%s"
                            (desktopClass live) (desktopClass h.lostDesktop) (now - h.lostAt) (now - h.pinAt)
                            (elapsed lastRebuild) (elapsed lastSwitch) exe)
                    trace IntPtr.Zero "pin-lost-observation" "view" viewHr
                        (sprintf "view=%s id=%s exe=%s"
                            (match view with Some true -> "pinned" | Some false -> "unpinned" | None -> "failed")
                            (idClass h.entry h.original (readId hwnd)) exe)
#endif
                    let previous = retries.TryFind hwnd
                    decline "pin-lost" hwnd
                    let attempt = previous |> Option.map (fun r -> min retryStageCount (r.attempt + 1)) |> Option.defaultValue 1
                    retries <- retries.Add(hwnd, { entry = h.entry; original = h.original; attempt = attempt
                                                   at = now; members = retryMembership hwnd retryGroups; pending = true; externalId = false; observation = None })
                    trace hwnd "retry" "pin-lost" 0 (sprintf "attempt=%d wait-ms=%d" attempt (retryWaitMs attempt))
                    release' "pin-lost" hwnd
                    replan <- true
            elif h.lostDesktop.IsSome then
                held <- held.Add(hwnd, { h with lostDesktop = None })

    /// Retire only a verified return, durably, before allowing normal preparation.
    let private retryPending (s: Snapshot) =
        for KeyValue(hwnd, r) in retries do
            let changed = retryMembership hwnd s.groups <> r.members
            if r.pending && not r.externalId && retryDue Environment.TickCount r.at r.attempt changed then
                if sameWindow r.entry <> Same then decline "retry-identity" hwnd
                elif stuck.ContainsKey hwnd then decline "retry-return-pending" hwnd
                else
                    let value = readId hwnd
                    let desktop = desktopOf hwnd
                    let observedAt = Environment.TickCount
                    let observation, ordinary = returnedPinObservation r.entry true r.original value observedAt r.observation desktop
                    let r = { r with observation = observation }
                    retries <- retries.Add(hwnd, r)
                    if value.IsSome && value <> Some r.original && not (value |> Option.exists isOurs) then
                        decline "retry-application-changed" hwnd
                    elif unpinning.ContainsKey hwnd || not (retryReturnedPin r.entry.pin r.original value desktop ordinary (given.ContainsKey hwnd)) then
                        retries <- retries.Add(hwnd, { r with at = Environment.TickCount; members = retryMembership hwnd s.groups })
                    else
                        let retired =
                            not (given.ContainsKey hwnd) ||
                            trySaveFile (listed () |> List.filter (fun e -> e.hwnd <> int64 hwnd))
                        if retired then
                            given <- given.Remove hwnd
                            declined <- declined.Remove hwnd
                            retries <- retries.Add(hwnd, { r with pending = false })
#if DEBUG
                            retryVerification.[hwnd] <- (r.attempt, Environment.TickCount)
#endif
                            trace hwnd "retry-due" "pin-lost" 0
                                (sprintf "attempt=%d wait-ms=%d changed=%b" r.attempt (retryWaitMs r.attempt) changed)
                        else
                            // File failures must not turn a due retry into a busy loop.
                            retries <- retries.Add(hwnd, { r with at = Environment.TickCount; members = retryMembership hwnd s.groups })

    let private fullPass (s: Snapshot) seq =
        lastCurrent <- s.current
        observed <- Set.union (s.places |> Map.toSeq |> Seq.map fst |> Set.ofSeq) (s.groups |> List.collect snd |> Set.ofList)
        replan <- false
        if not s.enabled then
            clearRetries ()
            returnOffKnown ()
        // Windows that closed, or whose handle another process now uses.
        let gone (entry: Written) = forgetGone (offSavePending.Contains(nativeint entry.hwnd)) (sameWindow entry)
        for KeyValue(hwnd, h) in held do
            if gone h.entry then
                held <- held.Remove hwnd
                filed <- filed.Remove hwnd
        given <- given |> Map.filter (fun _ g -> not (gone g.entry))
                       |> Map.map (fun hwnd g ->
                           match s.places.TryFind hwnd with
                           | Some(OnDesktop d) -> { g with desktop = Some d }
                           | _ -> { g with desktop = returnDesktop (desktopOf hwnd) })
        stuck <- stuck |> Map.filter (fun _ e -> not (gone e))
        declined <- declined |> Map.filter (fun hwnd pid -> IsWindow(hwnd) && processOf hwnd = pid)
#if DEBUG
        diagnosticStates <- diagnosticStates |> Map.filter (fun (hwnd, _, _) _ -> IsWindow(hwnd))
        returnReasons <- returnReasons |> Map.filter (fun hwnd _ -> IsWindow(hwnd))
#endif
        for KeyValue(hwnd, r) in retries do
            let alive = IsWindow(hwnd) && processOf hwnd = r.entry.pid
            if not (alive && (s.groups |> List.exists (fun (_, members) -> List.contains hwnd members))) then
                if alive && r.pending then declined <- declined.Remove hwnd
                cancelRetry hwnd
        if s.enabled then retryPending s
        prepareMisses <- prepareMisses |> Map.filter (fun hwnd (pid, _, _) -> IsWindow(hwnd) && processOf hwnd = pid)
        refused <- refused |> Set.filter (Set.forall (fun h -> IsWindow(h)))
        finishUnpins false
        if s.enabled then finishPins ()
        // An ID change may temporarily remove the Shell's shared classification.
        // Our durable promotion intent keeps membership stable during hand-over.
        let shared = Set.union s.shared (held |> Map.toSeq |> Seq.choose (fun (h, v) -> if v.entry.pin then Some h else None) |> Set.ofSeq)
        sharedWindows <- shared
        let eligible =
            if s.enabled then
                let excluded = declined |> Map.fold (fun (set: Set<IntPtr>) hwnd _ -> set.Add hwnd) s.excluded
                let excluded = stuck |> Map.fold (fun (set: Set<IntPtr>) hwnd _ -> set.Add hwnd) excluded
                let excluded = unpinning |> Map.fold (fun (set: Set<IntPtr>) hwnd _ -> set.Add hwnd) excluded
                let excluded = Set.union excluded damagedWindows
                let excluded = given |> Map.fold (fun (set: Set<IntPtr>) hwnd _ -> set.Add hwnd) excluded
                slots s.groups excluded (fun h -> defaultArg (s.places.TryFind h) Unknown) filed refused shared s.shown s.current
            else Map.empty
        let returning = given |> Map.toSeq |> Seq.choose (fun (hwnd, g) -> if g.paused || g.slow then None else Some hwnd) |> Set.ofSeq
        let desired = eligible |> deferReturningGroups s.groups returning shared
        let next, steps, waitingNow = settledSharedPlan newId lastDesired slotState (held |> Map.map (fun _ h -> h.id)) desired shared
        let repairs = desired |> Map.toList |> List.collect (fun (key, members) ->
            members |> List.choose (fun hwnd ->
                match retries.TryFind hwnd, held.TryFind hwnd with
                | Some r, Some h when r.externalId && r.pending && next.ContainsKey key &&
                                      lastDesired.TryFind key = Some members &&
                                      retryDue Environment.TickCount r.at r.attempt false &&
                                      verificationHere s.current key.desktop (fun () -> onCurrentDesktop hwnd) &&
                                      not (pinSettling h.pinPending h.lostDesktop) -> Some(Apply(hwnd, next.[key].id))
                | _ -> None))
        let repairing = repairs |> List.choose (function Apply(hwnd, _) -> Some hwnd | _ -> None) |> Set.ofList
        let pendingIds = retries |> Map.toSeq |> Seq.choose (fun (hwnd, r) ->
            if r.externalId && r.pending then Some hwnd else None) |> Set.ofSeq
        let steps = orderIdRepairs desired next pendingIds repairing steps
        let steps = retainWaitingShared shared filed desired eligible steps
        let steps = steps |> List.filter (function
            | Apply(hwnd, _) ->
                let leaderPending = desired |> Map.exists (fun key members ->
                    List.contains hwnd members && (held.TryFind next.[key].leader |> Option.exists (fun h -> pinSettling h.pinPending h.lostDesktop)))
                if leaderPending then replan <- true
                not leaderPending
            | _ -> true)
        lastDesired <- desired
        waiting <- waitingNow
        let slotOf = desired |> Map.toList |> List.collect (fun (key, members) -> members |> List.map (fun h -> h, key)) |> Map.ofList
        for step in steps do
            match step with
            | Restore hwnd -> release' "left" hwnd
            | Apply _ -> ()
        // Each new window's own value is read first, then listed, then replaced.
        let fresh =
            steps |> List.choose (function
                | Apply(hwnd, _) when not (held.ContainsKey hwnd) && IsWindow(hwnd) ->
                    try
                        let pid = processOf hwnd
                        match startedOf pid, readId hwnd, desktopOf hwnd with
                        | _, _, None ->
                            let now = Environment.TickCount
                            let misses, first =
                                match prepareMisses.TryFind hwnd with
                                | Some(p, n, first) when p = pid -> min 3 (n + 1), first
                                | _ -> 1, now
                            prepareMisses <- prepareMisses.Add(hwnd, (pid, misses, first))
                            if misses >= 3 && settled now first then
                                trace hwnd "refuse" "desktop-unreadable" 0 ""
                                decline "prepare-desktop-unreadable" hwnd
                            replan <- true
                            None
                        | Some started, Some value, Some desktop ->
                            prepareMisses <- prepareMisses.Remove hwnd
                            match originalOf value with
                            | None ->
                                trace hwnd "keep" (if damagedJournal then "damaged-original" else "unknown-original") 0 ""
                                decline "prepare-unknown-original" hwnd
                                replan <- true
                                None
                            | Some original ->
                                let secret = seal original
                                let cookie = random.Next(1, Int32.MaxValue)
                                if not (SetProp(hwnd, marker, nativeint cookie)) then invalidOp "Window identity unavailable."
                                let target = steps |> List.pick (function Apply(h, id) when h = hwnd -> Some id | _ -> None)
                                let entry = { hwnd = int64 hwnd; pid = pid; started = started; phase = Applied; secret = secret; id = Some target; previous = None; cookie = Some cookie; pin = isAppPinned (Some desktop) }
                                Some(hwnd, (entry, original))
                        | _ ->
                            // Its own value or its process cannot be read: never written, never retried.
                            trace hwnd "refuse" "unreadable" 0 ""
                            decline "prepare-unreadable" hwnd
                            None
                    with ex ->
                        trace hwnd "refuse" "prepare" ex.HResult ""
                        decline "prepare-exception" hwnd
                        None
                | _ -> None)
            |> Map.ofList
        let rotating =
            steps |> List.choose (function
                | Apply(hwnd, id) -> held.TryFind hwnd |> Option.filter (fun h -> not (pinSettling h.pinPending h.lostDesktop)) |> Option.map (fun h -> hwnd, { h.entry with id = Some id; previous = Some h.id })
                | _ -> None) |> Map.ofList
        // Not listed, not written; tried again on a later change (the file may
        // be free again then).
        let isListed =
            (fresh.IsEmpty && rotating.IsEmpty) ||
            trySaveFile ((listed () |> List.map (fun e -> defaultArg (rotating.TryFind(nativeint e.hwnd)) e)) @ (fresh |> Map.toList |> List.map (fun (_, (entry, _)) -> entry)))
        if not isListed then trace IntPtr.Zero "refuse" "unlisted" 0 (sprintf "windows=%d" fresh.Count)
        if isListed then
            // Adopt every prepared row before the first native mutation can throw.
            for KeyValue(hwnd, (entry, _)) in fresh do stuck <- stuck.Add(hwnd, entry)
            for KeyValue(hwnd, entry) in rotating do held <- held.Add(hwnd, { held.[hwnd] with entry = entry })
        else
            for KeyValue(hwnd, (entry, _)) in fresh do
                if entry.cookie |> Option.exists (fun c -> GetProp(hwnd, marker) = nativeint c) then RemoveProp(hwnd, marker) |> ignore
        for pair in applicationIds do
            let pid, cookie, _ = pair.Value
            if processOf pair.Key <> pid || GetProp(pair.Key, marker) <> nativeint cookie then
                applicationIds.TryRemove(pair.Key) |> ignore
        let mutable touched = Set.empty
        let write hwnd id (key: SlotKey) (entry: Written, original) =
            // Recheck live state immediately before replacing the ID, even on rotation.
            let rotating = held.ContainsKey hwnd
            let live = desktopOf hwnd
            let allowed = pinWriteAllowed entry.pin rotating live
            if not allowed || (entry.pin && not (canPin hwnd)) then
                let reason = if not allowed then "pin-write-disallowed" else "can-pin-failed"
#if DEBUG
                let detail = sprintf "desktop=%s pin=%b rotating=%b" (desktopClass live) entry.pin rotating
                traceChange hwnd "write-refused" reason detail detail
#endif
                if live.IsSome then decline reason hwnd
                replan <- true
                if held.ContainsKey hwnd then release' "app-pinned" hwnd
                else giveBackTo "app-pinned" hwnd entry original (Some key.desktop)
            else
                // Publish before the native write; readers validate the lifetime marker.
                match entry.cookie, original with
                | Some cookie, Some original -> applicationIds.[hwnd] <- (entry.pid, cookie, original)
                | _ -> ()
                let hr = setId hwnd (Some id)
                lastWrite <- Environment.TickCount
                // Read back from a fresh store: the value the shell sees.
                let accepted = hr >= 0 && readId hwnd = Some(Some id)
                let role = if next.[key].leader = hwnd then "leader" else "member"
                if accepted then
                    stuck <- stuck.Remove hwnd
                    held <- held.Add(hwnd, { entry = entry; original = original; id = id; pinPending = entry.pin && not rotating; pinIssued = rotating; pinAt = lastWrite; lostDesktop = None; lostAt = lastWrite; lostRejectedAt = None })
                    retries.TryFind hwnd |> Option.iter (fun r -> retries <- retries.Add(hwnd, { r with entry = entry; pending = false; at = if r.externalId then lastWrite else r.at }))
                    filed <- filed.Add(hwnd, key)
                    touched <- touched.Add key
                    trace hwnd "apply" role hr (sprintf "group=%X" (int64 key.group))
                    // Use the first live reading immediately; never wait for Shell here.
                    if held.[hwnd].pinPending then finishPin hwnd held.[hwnd]
                else
                    trace hwnd "refuse" (if hr < 0 then "write" else "readback") hr role
                    decline (if hr < 0 then "write-failed" else "readback-failed") hwnd
                    // Whatever of ours may be on it goes; its own value comes back.
                    if held.ContainsKey hwnd then release' "refused" hwnd
                    else giveBackTo "refused" hwnd entry original (Some key.desktop)
        for step in steps do
            match step with
            | Apply(hwnd, id) ->
                try
                    let leader = next.[slotOf.[hwnd]].leader
                    let leaderReady = leader = hwnd ||
                                      ((held.TryFind leader |> Option.exists (fun h -> h.id = id)) &&
                                       not (retries.TryFind leader |> Option.exists (fun r -> r.externalId && r.pending)))
                    match held.TryFind hwnd with
                    | _ when not leaderReady -> replan <- true
                    | Some h when pinSettling h.pinPending h.lostDesktop -> replan <- true
                    | Some h ->
                        let value =
                            if not isListed || sameWindow h.entry <> Same then None
                            else readId hwnd |> observedId "rewrite" hwnd h
                        match idRewriteDecision (repairing.Contains hwnd) (not (repairing.Contains hwnd) || onCurrentDesktop hwnd) h.id value with
                        | Some Rewrite -> write hwnd id slotOf.[hwnd] (h.entry, h.original)
                        | Some ApplicationChanged when externallyChangedId h.id value ->
                            scheduleIdRetry hwnd h value
                        | Some ApplicationChanged ->
                            trace hwnd "decline" "application-changed" 0 "rewrite"
                            decline "rewrite-application-changed" hwnd
                            release' "declined" hwnd
                            replan <- true
                        | None -> replan <- true
                        | Some Unreadable ->
                            trace hwnd "refuse" "unreadable" 0 "rewrite"
                            decline "rewrite-unreadable" hwnd
                            replan <- true
                    | None ->
                        match fresh.TryFind hwnd with
                        | Some (entry, original) when isListed ->
                            if canApply (sameWindow entry = Same) original (readId hwnd) then
                                write hwnd id slotOf.[hwnd] (entry, original)
                            else
                                trace hwnd "keep" "prepare-changed" 0 ""
                                keep "prepare-changed" hwnd entry
                                replan <- true
                        | _ -> ()
                with ex ->
                    trace hwnd "failure" "apply" ex.HResult ""
                    match held.TryFind hwnd, fresh.TryFind hwnd with
                    | Some _, _ -> release' "apply-exception" hwnd
                    | None, Some(entry, original) when isListed -> giveBackTo "apply-exception" hwnd entry original (Some slotOf.[hwnd].desktop)
                    | _ -> ()
                    decline "apply-exception" hwnd
                    replan <- true
            | Restore _ -> ()
        slotState <- retainSharedSlots s.groups shared slotState next
        checks <- checks |> Map.filter (fun key _ -> next.ContainsKey key && desired.ContainsKey key)
        for key in touched do
            checks <- checks.Add(key, { id = next.[key].id; members = []; rebuilt = false; at = lastWrite; seq = seq; retried = false })
        // A slot checks against the windows that carry its ID now.
        checks <- checks |> Map.map (fun key c ->
            let members = desired.[key] |> List.filter (fun h -> held.TryFind h |> Option.exists (fun x -> x.id = c.id))
            { c with members = members })
        if not steps.IsEmpty then
            trace IntPtr.Zero "pass" (if s.enabled then "on" else "off") 0
                (sprintf "slots=%d steps=%d waiting=%b" desired.Count steps.Length waiting)
        // Notify once per affected group after this batch of accepted writes.
        // Later batches notify again, including the final previously deferred member.
        for group in touched |> Seq.map (fun key -> key.group) |> Seq.distinct do
            try groupIdAppliedEvent.Trigger(group) with _ -> ()
        saveIfChanged ()
        verify s seq
        saveIfChanged ()

    let private pass (s: Snapshot) seq =
        if s.current <> lastCurrent then lastSwitch <- Some Environment.TickCount
        retryGroups <- s.groups
        observeIds s
        let previous = lastProcessed
        lastProcessed <- None
        let monitorOnly = previous = Some s && (s.enabled || (given |> Map.exists (fun _ g -> not g.paused && g.slow))) && not waiting && not replan &&
                          unpinning.IsEmpty && not (retryReady Environment.TickCount s.groups) &&
                          (checks |> Map.forall (fun key c -> not (needsSettledObservation Environment.TickCount c.at (fun () -> verificationHere s.current key.desktop (fun () -> c.members |> List.forall onCurrentDesktop))))) &&
                          (given |> Map.forall (fun h g -> g.paused || (not g.confirmed && not (returnedCheckDue false g.slow Environment.TickCount g.at && dueHere g.desktop && (s.current.IsSome || onCurrentDesktop h))))) &&
                          (held |> Map.forall (fun _ h -> not (pinSettling h.pinPending h.lostDesktop)))
        if monitorOnly then
            // Stable snapshots only inspect windows whose protection we own.
            for KeyValue(hwnd, h) in held do
                if h.entry.pin && sameWindow h.entry = Gone then
                    held <- held.Remove hwnd
                    filed <- filed.Remove hwnd
                    replan <- true
            finishPins ()
            if replan then fullPass s seq
        else fullPass s seq
        lastProcessed <- Some s
        lock observationGate (fun () ->
            monitored <- if s.enabled then held |> Map.toSeq |> Seq.map fst |> Set.ofSeq else Set.empty
            nameChanges <- nameChanges |> Map.filter (fun hwnd _ -> monitored.Contains hwnd)
            idReadAt <- idReadAt |> Map.filter (fun hwnd _ -> monitored.Contains hwnd))

    // --------------------------------------------------------------- worker --

    type private Inbox = {
        mutable orders: (IntPtr * CancellationToken * PositionRequest option * IntPtr list * (bool -> unit)) list
        mutable recover: bool
        mutable release: string option
        mutable snapshot: Snapshot option
        mutable stop: bool
        mutable seq: int64 }
    let private gate = obj()
    let private inbox = { orders = []; recover = false; release = None; snapshot = None; stop = false; seq = 0L }
    // Created with the first worker: off with no journal or pin marks needs no handle.
    let private signal = lazy (new AutoResetEvent(false))
    let mutable private worker: Thread = null
    // A journal or pending pin mark was found; handle it with the first hand-over.
    let mutable private recoveryPending = false

    // One registration per loop. The existing signal wakes paced work early
    // for releases and snapshots; no polling timer or token wait handle is used.
    let private work () =
        let mutable pending: (IntPtr * CancellationToken * PositionRequest option * IntPtr list * (bool -> unit) * (unit -> bool option) option) list = []
        try
            let mutable go = true
            while go do
                let orders, recoverNow, releaseNow, snapshot, seq, final =
                    lock gate (fun () ->
                        let taken = inbox.orders, inbox.recover, inbox.release, inbox.snapshot, inbox.seq, inbox.stop
                        inbox.orders <- []
                        inbox.recover <- false
                        inbox.release <- None
                        inbox.snapshot <- None
                        taken)
                pending <- pending @ (orders |> List.rev |> List.map (fun (g, t, p, m, c) -> g, t, p, m, c, None))
                pending <- pending |> List.filter (fun (group, t, _, _, _, _) ->
#if DEBUG
                    if t.IsCancellationRequested then TaskbarOrderTrace.write group "worker-cancel" "reason=token"
#endif
                    not t.IsCancellationRequested)
                if final || releaseNow.IsSome then
#if DEBUG
                    for (group, _, _, _, _, _) in pending do TaskbarOrderTrace.write group "worker-cancel" "reason=release-or-stop"
#endif
                    pending <- []
                clearPositionReads ()
                orderBusy <- pending |> List.collect (fun (_, _, progress, members, _, _) ->
                    match progress with Some p -> p.progress.Busy | None -> members) |> Set.ofList
                retryOrderPins final
                if recoverNow || releaseNow.IsSome || snapshot.IsSome then
                    try
                        cleanupClosedOff ()
                        if recoverNow then recover (releaseNow = Some "disable" || (snapshot |> Option.exists (fun s -> not s.enabled)))
                        releaseNow |> Option.iter (fun reason ->
                            releaseAll reason
                            finishUnpins final
                            verifyGiven (lazy (readCounts ())) final |> ignore
                            saveIfChanged ())
                        snapshot |> Option.iter (fun s -> pass s seq)
                    with ex -> trace IntPtr.Zero "failure" "worker" ex.HResult ""
                    updateFlags()
                // Work posted during a pass takes precedence over the next registration.
                let urgent = lock gate (fun () -> inbox.stop || inbox.release.IsSome || inbox.recover || inbox.snapshot.IsSome)
                if not urgent && TaskbarOrderPolicy.paceRemaining Environment.TickCount lastOrderRebuild = 0 then
                    match pending with
                    | (group, token, request, members, completed, continuation) :: tail ->
                        let progress = request |> Option.map (fun r -> r.progress)
                        let position = progress.IsSome
                        pending <- tail
#if DEBUG
                        orderTraceGroup <- group
                        orderTraceRequest <- token.GetHashCode()
                        orderTraceButton <- IntPtr.Zero
                        TaskbarOrderTrace.write group "worker-step" (sprintf "mode=%s count=%d continuation=%b order=%s" (if position then "position" else "active") members.Length continuation.IsSome (TaskbarOrderTrace.handles members))
#endif
                        // A failure belongs to this request, never the rest of the queue.
                        try
                            if not token.IsCancellationRequested then
#if DEBUG
                                if TabRevertTrace.level = 2 then TabRevertTrace.record "taskbar-order-worker" (members |> List.tryHead |> Option.defaultValue IntPtr.Zero) (fun () -> "")
#endif
                                let step =
                                    match continuation, progress with
                                    | Some step, _ -> Some step
                                    | None, Some progress when progress.Desired <> members -> Some(fun () -> Some false)
                                    | None, Some _ when positionMoving members ||
                                        (members |> List.exists (fun h -> movementVersion [h] <> request.Value.movement.[h])) -> Some(fun () -> Some false)
                                    | None, Some progress -> preparePositionOrder progress request.Value.movement token members
                                    | None, None -> prepareActiveOrder false token members
                                match step with
                                | Some step ->
                                    let result = step ()
                                    match result with
                                    | None ->
                                        let continuation = group, token, request, members, completed, Some step
                                        pending <- if position then continuation :: pending else pending @ [continuation]
                                    | Some true when not token.IsCancellationRequested ->
                                        progress |> Option.iter (fun p -> p.Busy <- [])
                                        orderBusy <- Set.empty
#if DEBUG
                                        TaskbarOrderTrace.write group "worker-completed" "reason=registration-success shell-order=unverified"
#endif
                                        completed true
                                    | _ ->
                                        progress |> Option.iter (fun p -> p.Busy <- [])
                                        orderBusy <- Set.empty
#if DEBUG
                                        TaskbarOrderTrace.write group "worker-incomplete" (sprintf "reason=registration-failed-or-canceled canceled=%b" token.IsCancellationRequested)
#endif
                                        if position && not token.IsCancellationRequested then completed false
                                | None ->
                                    if position && not token.IsCancellationRequested then completed false
#if DEBUG
                            else TaskbarOrderTrace.write group "worker-cancel" "reason=token-before-step"
#endif
                        with ex ->
                            progress |> Option.iter (fun p -> p.Busy <- [])
#if DEBUG
                            TaskbarOrderTrace.write group "worker-exception" (sprintf "hr=0x%08X" ex.HResult)
#endif
                            trace IntPtr.Zero "failure" "active-order" ex.HResult ""
                            if position && not token.IsCancellationRequested then completed false
                    | [] -> ()
                let wait = lock gate (fun () ->
                    if not inbox.orders.IsEmpty || inbox.recover || inbox.release.IsSome || inbox.snapshot.IsSome then Some 0
                    elif inbox.stop && not final then Some 0
                    elif inbox.stop then
                        pending <- []
                        orderBusy <- Set.empty
                        worker <- null
                        None
                    elif not pending.IsEmpty then
                        let pace = TaskbarOrderPolicy.paceRemaining Environment.TickCount lastOrderRebuild
                        Some(min pace (defaultArg (orderPinWait ()) pace))
                    elif (orderPinWait ()).IsSome then orderPinWait ()
                    elif isHolding () || not orderPins.IsEmpty then Some Timeout.Infinite
                    else
                        orderBusy <- Set.empty
                        worker <- null
                        None)
                match wait with
                | Some 0 -> ()
                | Some timeout -> signal.Value.WaitOne(timeout) |> ignore
                | None -> go <- false
        finally
            VirtualDesktopHelper.ReleaseCurrentThread()

    /// Under the gate.
    let private start () =
        if isNull worker then
            // STA: the shell's property store and ITaskbarList expect it.
            let thread = Thread(ThreadStart(work), IsBackground = true, Name = "WindowTabs taskbar buttons")
            thread.SetApartmentState(ApartmentState.STA)
            worker <- thread
            thread.Start()
        else signal.Value.Set() |> ignore

    let private post consumeRecovery (fill: Inbox -> unit) =
        lock gate (fun () ->
            fill inbox
            if consumeRecovery && recoveryPending then
                inbox.recover <- true
                recoveryPending <- false
            inbox.seq <- inbox.seq + 1L
            start ())

    // ------------------------------------------------------------------ API --

    /// A cancellation token invalidates queued work on changes, disable and disposal.
    let private order progress group (token: CancellationToken) members completed =
        if not token.IsCancellationRequested then
            // Ordering must not consume recovery before the first desktop hand-over.
            post false (fun inbox ->
                inbox.orders <- (group, token, progress, members, completed) ::
                    (inbox.orders |> List.filter (fun (group, pending, _, _, _) ->
#if DEBUG
                        if pending.IsCancellationRequested then TaskbarOrderTrace.write group "worker-cancel" "reason=token-in-inbox"
#endif
                        not pending.IsCancellationRequested)))

    let orderActive group token members completed = order None group token members completed

    let mutable private lastPosted: Snapshot option = None

    /// Main thread, from the desktop pass. Posts only what changed, or when a
    /// slot waits to settle or a written group waits for its check.
    let publish (snapshot: Snapshot) =
        let observationDue = lock observationGate (fun () ->
            let now = Environment.TickCount
            let slow = not monitored.IsEmpty && uint32 (now - slowIdReadAt) >= 30000u
            snapshot.enabled && (slow || (nameChanges |> Map.exists (fun hwnd at ->
                idObservationDue now (Some at) (idReadAt.TryFind hwnd) false))))
        if lastPosted <> Some snapshot || Volatile.Read(&wantsPass) || observationDue then
            lastPosted <- Some snapshot
            post true (fun inbox -> inbox.snapshot <- Some snapshot)

    /// Coalesce a burst without postponing observation indefinitely.
    let nameChanged hwnd =
        lock observationGate (fun () ->
            if monitored.Contains hwnd && not (nameChanges.ContainsKey hwnd) then
                nameChanges <- nameChanges.Add(hwnd, Environment.TickCount))

    let private running () = lock gate (fun () -> not (isNull worker))

    /// Gives every window its own button back (disable). Asynchronous. Also
    /// reaches a first pass still in progress, which holds nothing yet.
    let release reason =
        lock observationGate (fun () -> monitored <- Set.empty; nameChanges <- Map.empty; idReadAt <- Map.empty)
        lastPosted <- None
        if isHolding () || running () then post true (fun inbox -> inbox.release <- Some reason; inbox.snapshot <- None)

    /// Exit: attempt pending user pins too, and wait at most `timeoutMs`.
    /// AppID recovery is journaled; pending user pins carry a fixed window property.
    let releaseAndWait reason (timeoutMs: int) =
        lastPosted <- None
        lock gate (fun () -> inbox.stop <- true)
        if isHolding () || running () then post true (fun inbox -> inbox.release <- Some reason; inbox.snapshot <- None)
        elif signal.IsValueCreated then signal.Value.Set() |> ignore
        let thread = lock gate (fun () -> worker)
        if not (isNull thread) then thread.Join(timeoutMs) |> ignore

    /// Only a journal or pending window property requires startup worker recovery.
    /// The marker probe uses no COM and does not create the worker or its signal.
    let startRecovery () =
        if TaskbarOrderPolicy.orderPinStartupRecovery (File.Exists(recoveryPath)) (hasOrderPinMarkers ()) then
            lock gate (fun () -> recoveryPending <- true)
            Volatile.Write(&holding, true)

    /// A start in the disabled state runs no startup restore and no desktop
    /// pass: the list is handled at once.
    let recoverNow () =
        lock gate (fun () ->
            if recoveryPending then
                inbox.recover <- true
                inbox.release <- Some "disable"
                recoveryPending <- false
                start ())

    /// Existing main-thread observations continue recovery while tabs are disabled.
    /// With only away windows pending, an unchanged desktop does not wake the STA.
    let observeDisabled (windows: unit -> IntPtr list) =
        if isHolding () then
            let mutable current = Guid.Empty
            let desktop =
                if not VirtualDesktopHelper.IsSupported then Some Guid.Empty
                elif VirtualDesktopHelper.TryReadCurrentDesktopId(&current) then Some current
                else None
            if Volatile.Read(&wantsPass) || (lastPosted |> Option.bind (fun s -> s.current)) <> desktop then
                publish { enabled = false; groups = []; excluded = Set.empty; shared = Set.empty; shown = Set.empty
                          places = windows () |> List.map (fun h -> h, Unknown) |> Map.ofList; current = desktop }

    /// One desktop request enters the same worker queue used by active ordering.
    let orderDesktopPosition (progress: PositionProgress) notification token members completed =
        progress.UpdatePlan(members)
        if notification then progress.Notify()
        let request = { progress = progress; movement = members |> List.map (fun h -> h, movementVersion [h]) |> Map.ofList }
        order (Some request) IntPtr.Zero token members (fun succeeded ->
            completed (if succeeded then None else progress.NextDelay))

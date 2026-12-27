namespace Bemo

open System

/// Persistent application identity and one-time inheritance, without native calls.
module StoreAppPolicy =
    let prefix = "aumid:"
    let marker = "StoreAppPaths"
    let settingKeys =
        [ "IncludedPaths"; "ExcludedPaths"; "AutoGroupingPaths"; "RestoreClosedTabPositionPaths" ] @
        [ for i in 1..10 -> sprintf "Category%dPaths" i ]

    let tryId (key: string) =
        if not (isNull key) && key.StartsWith(prefix, StringComparison.Ordinal) && key.Length > prefix.Length
        then Some(key.Substring(prefix.Length)) else None

    let isHost (path: string) =
        if String.IsNullOrEmpty path then false else
        let name = "ApplicationFrameHost.exe"
        let start = path.Length - name.Length
        start >= 0 &&
        (start = 0 || path.[start - 1] = '\\' || path.[start - 1] = '/') &&
        String.Compare(path, start, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) = 0

    // Legacy host records are directional title fallbacks, never app aliases.
    let restoreMatchRank saved current =
        if AppPath.sameApp saved current then Some 0
        elif isHost saved && (tryId current).IsSome then Some 1
        else None

    let restoreHandleMatches saved current =
        (restoreMatchRank saved current).IsSome ||
        ((tryId saved).IsSome && isHost current)

    let rememberApp previous current =
        if (tryId previous).IsSome && (isHost current || String.IsNullOrEmpty current) then previous
        else current

    let preferredRestoreMatches current title identity entries =
        let ranked = entries |> List.choose (fun entry ->
            let saved, savedTitle = identity entry
            if savedTitle <> title then None else
            restoreMatchRank saved current |> Option.map (fun rank -> rank, entry))
        match ranked with
        | [] -> []
        | _ ->
            let best = ranked |> List.map fst |> List.min
            ranked |> List.choose (fun (rank, entry) -> if rank = best then Some entry else None)

    let usableId id =
        id |> Option.filter (fun value ->
            not (String.IsNullOrWhiteSpace value) &&
            not (value.StartsWith("WindowTabs.Group.", StringComparison.Ordinal)))

    let key path id =
        if isHost path then
            usableId id |> Option.map (fun value -> prefix + value) |> Option.defaultValue path
        else path

    /// The marker preserves an explicit all-off app, including category zero.
    /// Copy list membership, so changing the global tabbing default still works.
    let inheritSettings host app (settings: Map<string, string list>) =
        let paths name = settings |> Map.tryFind name |> Option.defaultValue []
        if tryId app |> Option.isNone then settings
        elif AppPath.containsApp (paths marker) app then settings
        else
            let alreadyConfigured = settingKeys |> List.exists (fun name -> AppPath.containsApp (paths name) app)
            let copied =
                if alreadyConfigured then settings
                else
                    settingKeys |> List.fold (fun result name ->
                        if AppPath.containsApp (paths name) host then
                            result |> Map.add name (AppPath.addApp (paths name) app)
                        else result) settings
            copied |> Map.add marker (AppPath.addApp (paths marker) app)

    // Only deferred admissions use the short retry interval. Three seconds
    // bounds the time without tabs while allowing several identity attempts.
    let admissionGraceMilliseconds = 3000L
    let admissionPollMilliseconds = 250L
    let retryMilliseconds = 2000L

    let restoreTitleReady app ageMilliseconds =
        not (isHost app) ||
        (ageMilliseconds |> Option.exists (fun age -> age >= admissionGraceMilliseconds))

    type WindowIdentity = { pid: uint32; generation: int }
    type CachedIdentity = {
        identity: WindowIdentity
        app: string option
        retryAfter: int64
        admissionStartedAt: int64 option
        admissionDeferred: bool
        admissionMoveStarted: bool
        querying: bool }

    // Identity queries may happen while hidden. Only the first ungrouped
    // candidate starts the grace, and subsequent passes never restart it.
    let beginAdmission now isGrouped entry =
        if isGrouped || entry.admissionStartedAt.IsSome then entry
        else { entry with admissionStartedAt = Some now }

    let admissionAge now entry = entry.admissionStartedAt |> Option.map (fun started -> now - started)

    let identityRetryAt now entry =
        if entry.admissionDeferred && not entry.admissionMoveStarted &&
           (admissionAge now entry |> Option.exists (fun age -> age >= 0L && age < admissionGraceMilliseconds)) then
            entry.retryAfter - retryMilliseconds + admissionPollMilliseconds
        else entry.retryAfter

    /// Positive results and in-flight lookups are never retried in the same lifetime.
    let cachedIdentity now identity entry =
        entry |> Option.filter (fun cached ->
            cached.identity = identity &&
            (cached.app.IsSome || cached.querying || now < identityRetryAt now cached))

    let rememberIdentity now identity app =
        { identity = identity; app = app; retryAfter = now + retryMilliseconds
          admissionStartedAt = None; admissionDeferred = false
          admissionMoveStarted = false; querying = false }

    let rememberNextIdentity now identity app previous =
        let next = rememberIdentity now identity app
        match previous with
        | Some old when old.identity = identity ->
            { next with admissionStartedAt = old.admissionStartedAt
                        admissionDeferred = old.admissionDeferred
                        admissionMoveStarted = old.admissionMoveStarted }
        | _ -> next

    let noteAdmissionMove entry =
        if entry.admissionDeferred then { entry with admissionMoveStarted = true } else entry

    let newInheritances attempted candidates =
        candidates |> List.filter (fun (_, app) -> tryId app |> Option.isSome)
        |> List.distinctBy snd |> List.filter (fun (_, app) -> not (Set.contains app attempted))

    /// Mark attempts before any I/O. A failed save must not re-enter the hot path.
    let inheritBatch attempted candidates settings =
        let fresh = newInheritances attempted candidates
        let attempted = fresh |> List.fold (fun seen (_, app) -> Set.add app seen) attempted
        let updated = fresh |> List.fold (fun state (host, app) -> inheritSettings host app state) settings
        attempted, updated

    type HostTab = { identity: WindowIdentity; settingsGeneration: int64 }

    let keepHostTab identity app changes admission =
        admission |> Option.exists (fun admitted ->
            identity.generation <> 0 && admitted.identity = identity &&
            (app |> Option.bind (fun key -> Map.tryFind key changes) |> Option.defaultValue 0L) <= admitted.settingsGeneration)

    let recordAppChange generation app changes =
        let next = generation + 1L
        next, Map.add (AppPath.normalize app) next changes

    let retainMembers members admissions =
        admissions |> Map.filter (fun hwnd _ -> Set.contains hwnd members)

    // A saved-state reservation does not choose placement. A restore handler
    // that finds a destination returns before the admission decision.
    let hasAdmissionIntent placementRequested moveStarted =
        placementRequested || moveStarted

    /// None means admit now. Exclusions are checked before ordinary grouping.
    let admissionRetryDelay app ageMilliseconds hasPriorIntent =
        match ageMilliseconds with
        | Some age when isHost app && not hasPriorIntent &&
                        age >= 0L && age < admissionGraceMilliseconds ->
            // Reuse the window-pass debounce, at most four times a second.
            Some(int (min admissionPollMilliseconds (admissionGraceMilliseconds - age)))
        | _ -> None

    /// Keep one shared retry deadline; normal trailing debounce cannot postpone it.
    let windowPassSchedule now delayMs deferredRequest deferredDue pendingDue =
        let requested = now + int64 delayMs
        let earliest left right =
            match left with Some value -> min value right | None -> right
        let deferredDue =
            if deferredRequest then Some(earliest deferredDue requested) else deferredDue
        let due = earliest deferredDue requested
        let due = if deferredRequest then earliest pendingDue due else due
        deferredDue, due

    /// WinForms requires a positive interval; keep the original due time separately.
    let windowPassTimerDelay now due = int (max 1L (due - now))

    /// Movement during identity lookup must also override the resulting destination.
    let chooseAdmissionGroup hasMoved choose =
        if hasMoved() then Some(None, false) else
        let choice = choose()
        if hasMoved() then Some(None, false) else choice

    let completeAdmission entry =
        { entry with admissionDeferred = false; admissionMoveStarted = false }

    /// Fixed diagnostic reasons contain no window or application strings.
    let admissionDecision app isFrame age placementRequested moveStarted reserved =
        if moveStarted then None, "moved"
        elif tryId app |> Option.isSome then None, "resolved"
        elif not (isHost app) || not isFrame then None, "not-frame"
        elif hasAdmissionIntent placementRequested moveStarted then None, "placement"
        else
            match admissionRetryDelay app age false with
            | Some delay -> Some delay, (if reserved then "reservation" else "unresolved")
            | None -> None, (if age.IsNone then "age-unknown" else "grace-expired")

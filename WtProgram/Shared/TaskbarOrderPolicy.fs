namespace Bemo

/// Timing and duplicate suppression do not read windows or the shell.
module TaskbarOrderPolicy =
    [<Literal>]
    let paceMs = 300

    [<Literal>]
    let addAttempts = 3

    /// TickCount can wrap while a continuation is waiting.
    let paceRemaining now previous =
        match previous with
        | None -> 0
        | Some at -> max 0 (paceMs - int (min (uint32 paceMs) (uint32 (now - at))))

    /// Once deletion starts, restoring the button is independent of cancellation.
    /// Retry only addition, and stop if the original window is no longer safe.
    let reRegister attempts canRetry delete add =
        let mutable added = false
        let deleted =
            try
                try delete () with _ -> false
            finally
                let mutable attempt = 0
                while not added && attempt < attempts && (attempt = 0 || canRetry ()) do
                    attempt <- attempt + 1
                    added <- try add () with _ -> false
        deleted && added

    type Decision = Wait of int | Execute | Ignore

    let decide settleMs changedAt now front members previous =
        if Set.count members < 2 || not (Set.contains front members) then Ignore
        else
            let remaining = int64 settleMs - (now - changedAt)
            if remaining > 0L then Wait (int remaining)
            elif previous = Some(front, members) then Ignore
            else Execute

    let normalizeMode mode =
        if mode = "active" || mode = "position" then mode else "none"

    let loadMode mode legacy =
        match mode with
        | Some value -> normalizeMode value
        | None -> if legacy = Some true then "active" else "position"

    /// Explicit strip notifications compare values, never CellScope versions.
    let orderChanged before after = before <> after

    /// Input is already in visual order within each edge. Keep that order stable.
    let tabOrder tabs =
        tabs |> List.sortBy (fun (_, edgeRank) -> edgeRank) |> List.map fst

    /// Virtual-screen centers, with a stable group identity tie break.
    let groupOrder groups =
        groups |> List.sortBy (fun (id, x, y, width, height) -> 2L * x + width, 2L * y + height, id)
               |> List.map (fun (id, _, _, _, _) -> id)

    /// Snapshots are collected on their owning UI threads. Duplicate pinned
    /// members belong to the first visible group in stable spatial order.
    let positionOrder groups =
        groups
        |> List.sortBy (fun (id, x, y, width, height, _) -> 2L * x + width, 2L * y + height, id)
        |> List.collect (fun (_, _, _, _, _, tabs) -> tabs)
        |> List.distinct

    /// Five retries cover transient startup readiness without endless button churn.
    /// Backoff is capped at four seconds to keep recovery responsive.
    let positionRetryLimit = 5

    let positionRetry completed canceled retries =
        if completed || canceled || retries >= positionRetryLimit then None
        else Some (min 4000 (1000 * (1 <<< max 0 retries)))

    /// Each button has an initial attempt and five retries. Notifications can
    /// permit one more attempt without replenishing an exhausted budget.
    let positionButtonCanAttempt notification failures =
        notification || failures <= positionRetryLimit

    /// Only an observed readiness transition replenishes the budget.
    /// Repeated requests while blocked or continuously ready remain bounded.
    let positionReadyAttempts previous ready attempts =
        if previous = Some false && ready then 0 else attempts

    /// Reordering, merging or removing a blocked member must retain the observation.
    let positionPreviousReady previous members =
        let overlapping = previous |> List.filter (fun (old, _) -> not (Set.isEmpty (Set.intersect old members)))
        if overlapping.IsEmpty then None else Some(overlapping |> List.forall snd)

    type OrderRebuildState = OrderRebuild | OrderRestorePin | OrderPreserve | OrderPending

    let orderRebuildState position owned windowPinned ordinary canRestore =
        if ordinary then OrderRebuild
        elif position && not owned && windowPinned then
            if canRestore then OrderRestorePin else OrderPreserve
        else OrderPending

    /// Restore the user's setting independently of order cancellation, at most twice.
    let restoreOrderPin sameWindow apply read =
        let mutable restored = sameWindow () && (try read () with _ -> false)
        let mutable attempts = 0
        while not restored && attempts < 2 && sameWindow () do
            attempts <- attempts + 1
            try apply () |> ignore with _ -> ()
            restored <- sameWindow () && (try read () with _ -> false)
        restored

    /// Only exhausted, newly ready buttons spend the allowance between successes.
    let positionRecoveryAttempts changed refills attempts =
        if changed && refills < 2 && attempts > positionRetryLimit then 0, refills + 1
        else attempts, refills

    let orderPinIdentity expectedPid (expectedStarted: int64 option) expectedCookie alive pid started cookie =
        alive && expectedPid <> 0u && pid = expectedPid &&
        expectedStarted.IsSome && started = expectedStarted &&
        expectedCookie <> 0 && cookie = expectedCookie

    let positionRecoveryReady previous ready settling notified =
        not notified && not settling && previous = Some false && ready

    let positionRecoveryRefills succeeded refills = if succeeded then 0 else refills

    let orderPinStartupRecovery journal marked = journal || marked

    /// Missing, legacy, future and older-than-ten-minute marks cannot restore pins.
    let orderPinRecoverable (now: int64) markedAt =
        markedAt > 0L && markedAt <= now && now - markedAt <= 600L

    /// Cleanup never applies a pin. Re-read after removal, retrying transient failures.
    let clearOrderPinMarker same invalidate remove =
        for attempt in 1 .. 2 do
            if same () then
                invalidate ()
                remove ()
        not (same ())

    type OrderPinStatus = PinPending | PinRestored | PinExpired

    let orderPinStatus pinned attempts =
        if pinned then PinRestored
        elif attempts >= 6 then PinExpired
        else PinPending

    /// Shutdown may expedite a pending attempt, never revive an expired one.
    let orderPinRetryDelay attempts =
        if attempts >= 6 then None else Some(min 4000 (1000 * (1 <<< max 0 (attempts - 1))))

    let orderPinDue final now at attempts =
        orderPinRetryDelay attempts |> Option.exists (fun delay -> final || uint32 (now - at) >= uint32 delay)

    type PositionPeer = Eligible | Excluded | Pending

    /// Only positive evidence of a different button excludes a member.
    let positionPeer sameButton ready =
        match sameButton with
        | Some false -> Excluded
        | Some true when ready -> Eligible
        | _ -> Pending

    let positionPeers peers =
        if peers |> List.exists (fun (_, state) -> state = Pending) then None
        else Some (peers |> List.choose (fun (memberId, state) -> if state = Eligible then Some memberId else None))

    type PositionButton<'a> = { members: 'a list; certain: bool }

    /// Isolate unknown windows before checking the known button partition.
    let positionButtons relation ordered =
        let unknown memberId =
            relation memberId memberId = None ||
            ((ordered |> List.exists (fun other -> other <> memberId && relation memberId other = None)) &&
             not (ordered |> List.exists (fun other -> other <> memberId && relation memberId other = Some true)))
        let uncertain, known = ordered |> List.partition unknown
        let rec split remaining =
            match remaining with
            | [] -> []
            | first :: rest ->
                let same, other = rest |> List.partition (fun memberId -> relation first memberId = Some true)
                (first :: same) :: split other
        let buttons = split known |> List.map (fun members ->
            let outside = known |> List.filter (fun memberId -> not (List.contains memberId members))
            let certain = members |> List.forall (fun memberId ->
                outside |> List.forall (fun other -> relation memberId other = Some false))
            { members = members; certain = certain })
        (buttons @ (uncertain |> List.map (fun h -> { members = [h]; certain = false })))
        |> List.sortBy (fun b -> ordered |> List.findIndex ((=) b.members.Head))

    /// Revalidate the entire partition, including buttons not started yet.
    let positionPlanUnchanged identities before after = identities && before = after

    let positionInterrupted moving before after = moving || before <> after

    /// A merge or split must not replenish a failed button's retry budget.
    let positionInheritedAttempts previous members =
        previous |> List.fold (fun count (old, spent) ->
            if old |> List.exists (fun h -> List.contains h members) then max count spent else count) 0

    let positionCountFailure canceled interrupted succeeded = not canceled && not interrupted && not succeeded

    let positionCollectionCurrent enabled collectedGeneration generation remaining =
        enabled && collectedGeneration = generation && remaining = 0

    let positionMovingRetry checks = checks < positionRetryLimit

    let positionResolvedAttempts wasUncertain certain attempts =
        if wasUncertain && certain then 0 else attempts

    let positionButtonNotified desktop changed members =
        desktop || (members |> List.exists (fun h -> Set.contains h changed))

    let positionButtonUnchanged relation latest members =
        positionButtons relation latest |> List.exists (fun b -> b.certain && b.members = members)

    let pendingPositionButtons completed buttons =
        buttons |> List.filter (fun button -> button.certain && button.members.Length > 1 && not (List.contains button.members completed))

    let positionButtonsComplete completed buttons =
        buttons |> List.forall (fun button -> button.certain && (button.members.Length < 2 || List.contains button.members completed))

    /// Prime the first peer before the final ordered pass. Appending it afterwards
    /// (the active-only workaround) would rotate the requested peer order.
    let registrationPeers position peers =
        match peers with
        | first :: _ when position -> first :: peers
        | first :: _ -> peers @ [first]
        | [] -> []

#if DEBUG
/// Queue diagnostics away from the UI and shell worker; never record window text.
module TaskbarOrderTrace =
    let private clock = System.Diagnostics.Stopwatch.StartNew()
    let private gate = obj()
    let mutable private sequence = 0L
    let private emit (path, line: string) =
        try System.Diagnostics.Debug.WriteLine(line) with _ -> ()
        try
            if not (System.String.IsNullOrWhiteSpace(path)) then
                let file = System.IO.FileInfo(path)
                if file.Exists && file.Length > 5L * 1024L * 1024L then
                    let previous = path + ".1"
                    if System.IO.File.Exists(previous) then System.IO.File.Replace(path, previous, null)
                    else System.IO.File.Move(path, previous)
                System.IO.File.AppendAllText(path, line + System.Environment.NewLine)
        with _ -> ()

    let private writer = lazy (
        MailboxProcessor<string * string>.Start(fun inbox ->
            let rec loop () = async {
                let! entry = inbox.Receive()
                emit entry
                return! loop () }
            loop ()))

    let handles (members: System.IntPtr list) =
        members |> List.map (fun hwnd -> sprintf "%X" (hwnd.ToInt64())) |> String.concat ","

    let write (group: System.IntPtr) event detail =
        try
            lock gate (fun () ->
                sequence <- sequence + 1L
                let path = System.Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_TASKBARORDER_LOG")
                let time = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)
                writer.Value.Post(path, sprintf "[TaskbarOrder] seq=%d elapsedMs=%d time=%s group=%X event=%s %s"
                    sequence clock.ElapsedMilliseconds time (group.ToInt64()) event detail))
        with _ -> ()
#endif

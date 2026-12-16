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
        | None -> if legacy = Some true then "active" else "none"

    /// Explicit strip notifications compare values, never CellScope versions.
    let orderChanged before after = before <> after

    /// Input is already in visual order within each edge. Keep that order stable.
    let tabOrder tabs =
        tabs |> List.sortBy (fun (_, edgeRank) -> edgeRank) |> List.map fst

    /// Specification only: shell ordering between groups is not established.
    let groupOrder groups =
        groups |> List.sortBy (fun (_, x, y, width, height) -> 2L * x + width, 2L * y + height)
               |> List.map (fun (id, _, _, _, _) -> id)

    let decidePosition settleMs changedAt now ordered previous =
        if List.length ordered < 2 || previous = Some ordered then Ignore
        else
            let remaining = int64 settleMs - (now - changedAt)
            if remaining > 0L then Wait (int remaining) else Execute

    /// Five retries cover transient startup readiness without endless button churn.
    /// Backoff is capped at four seconds to keep recovery responsive.
    let positionRetryLimit = 5

    let positionRetry completed canceled retries =
        if completed || canceled || retries >= positionRetryLimit then None
        else Some (min 4000 (1000 * (1 <<< max 0 retries)))

    /// A force request can resume unfinished work, but cannot restart a completed
    /// order, duplicate pending work, or refill an exhausted retry budget.
    let positionRequest force ordered observed completed busy retries =
        if observed <> Some ordered then true
        elif completed = Some ordered || busy || retries >= positionRetryLimit then false
        else force || completed <> Some ordered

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

    let positionRetryCount ordered observed retries =
        if observed = Some ordered then retries else 0

    /// A desktop return may try an exhausted order once, without refilling its budget.
    let positionReturnRequest ordered observed completed busy retries =
        observed = Some ordered && completed <> Some ordered && not busy && retries >= positionRetryLimit

    /// Reapplying even the same ID can change shell order: discard its old proof.
    let positionProgressAfterNotification source progress =
        if source = "id-applied" then None else Some progress

    /// External notifications permit one attempt after exhaustion, not a new budget.
    let positionNotificationRequest source ordered observed completed busy retries =
        (source = "desktop" || source = "id-applied") &&
        positionReturnRequest ordered observed completed busy retries

    type PositionButton<'a> = { members: 'a list; certain: bool }

    /// Preserve first occurrence between buttons and tab order within each button.
    /// Unknown cross-button relations must not silently turn members into singletons.
    let positionButtons relation ordered =
        let rec split remaining =
            match remaining with
            | [] -> []
            | first :: rest ->
                let same, other = rest |> List.partition (fun memberId -> relation first memberId = Some true)
                (first :: same) :: split other
        split ordered |> List.map (fun members ->
            let outside = ordered |> List.filter (fun memberId -> not (List.contains memberId members))
            let certain = members |> List.forall (fun memberId ->
                outside |> List.forall (fun other -> relation memberId other = Some false))
            { members = members; certain = certain })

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

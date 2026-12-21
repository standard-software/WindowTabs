namespace Bemo

open System

module ClosedTabClaim =
    type RestoreMode = FullState | ColorsAndName

    // Applies to consumed cache records, not temporarily untabbed live windows.
    let restoreMode isRestoreSeed wasHiddenAlive sameHandle =
        if isRestoreSeed || (wasHiddenAlive && sameHandle) then FullState else ColorsAndName

    // Per-app opt-in only affects runtime claims; restart restoration keeps restoreMode.
    let restoreModeForApp restoreClosedTabPosition isRestoreSeed wasHiddenAlive sameHandle =
        if restoreClosedTabPosition then FullState
        else restoreMode isRestoreSeed wasHiddenAlive sameHandle

    let sameIdentity (path, title) (otherPath, otherTitle) =
        AppPath.sameApp path otherPath && title = otherTitle

    // Re-evaluate only quarantined entries. Ordinary same-group twins and
    // shared-window claims retain their existing policy. Callers remove expired
    // entries first, so an expired competitor cannot hold a survivor forever.
    let heldIndices (entries: ((string * string) * 'group * bool) list) =
        entries |> List.indexed |> List.choose (fun (i, (identity, group, held)) ->
            if held && entries |> List.exists (fun (other, otherGroup, _) ->
                otherGroup <> group && sameIdentity identity other) then Some i else None)
        |> Set.ofList

    let matchingIndices identity (entries: ((string * string) * bool) list) =
        entries |> List.indexed |> List.choose (fun (i, (other, held)) ->
            if not held && sameIdentity identity other then Some i else None)

    // Any identity with several saved records uses the shared position policy.
    let resolve identity observation (entries: ((string * string) * bool * RestorePosition.Candidate) list) =
        let matching = entries |> List.filter (fun (other,_,_) -> sameIdentity identity other)
        if matching.Length > 1 || matching |> List.exists (fun (_,held,_) -> held) then
            let decision = RestorePosition.choose observation (matching |> List.map (fun (_,_,c) -> c))
            match decision with
            | RestorePosition.Selected(index,_,_,_)
            | RestorePosition.Ordered(index,_,_) -> [index], Some decision
            | RestorePosition.Held _ -> [], Some decision
        else matching |> List.map (fun (_,_,c) -> c.index), None

    // Batch all currently available arrivals before taking a particular claim.
    // The caller supplies saved order and deterministic live-handle order.
    let resolveMany (observations: RestorePosition.Observation list)
                    (candidates: RestorePosition.Candidate list) =
        RestorePosition.assign (candidates |> List.map (fun c -> c.center))
                               (observations |> List.map (fun w -> w.center))
        |> List.map (fun pair -> candidates.[pair.savedIndex].index, pair)

    // The caller supplies normalized titles and only live group members.
    let canRecord closing identity liveTabs =
        liveTabs |> List.exists (fun (hwnd, other) -> hwnd <> closing && sameIdentity identity other) |> not

    type Decision = AlreadyClaimed | NoMatch | Claim of int

    // Cache order is authoritative for both closed records and restore seeds.
    // The first offered unclaimed window takes the first matching entry.
    let decide hwnd claimed (matches: int list) =
        if Set.contains hwnd claimed then AlreadyClaimed
        else
            match matches with
            | index :: _ -> Claim index
            | [] -> NoMatch

    // Recheck the exact entry and the window immediately before committing
    // the claim. A stale index must never consume the next available record.
    // The main thread consumes both before posting any placement or detachment;
    // that work continues this claim rather than making a second claim.
    let take hwnd isEntry claimed entries =
        if Set.contains hwnd claimed then None
        else
            entries |> List.tryFindIndex isEntry |> Option.map (fun index ->
                let entry = entries.[index]
                let remaining = entries |> List.indexed |> List.choose (fun (i, e) -> if i = index then None else Some e)
                entry, Set.add hwnd claimed, remaining)

    let forget hwnd claimed = Set.remove hwnd claimed

    let mayPlace isRestoreSeed inFormerGroup canBindSavedGroup =
        inFormerGroup || (isRestoreSeed && canBindSavedGroup)

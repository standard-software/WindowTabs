namespace Bemo

open System

// Protection expires; launch provenance permits full state replacement.
module ExplicitLaunch =
    [<Literal>]
    let explicitProtectionSeconds = 15

    type Request<'destination> = {
        id: Guid
        exePath: string
        startedAt: DateTime
        existing: Set<IntPtr>
        reserved: IntPtr option
        destination: 'destination
    }

    // Measure from the request, not from the first observed window/title.
    let active now (request: Request<'a> option) =
        request |> Option.filter (fun r ->
            now < r.startedAt.AddSeconds(float explicitProtectionSeconds))

    // Called after suppression: explicit arrivals overwrite even user changes.
    let canClaimState request pristine =
        Option.isSome request || pristine

    // Before a new batch, bind already visible, unclaimed arrivals to older
    // requests. Later arrivals cannot steal those requests during a Z-order scan.
    let reserve now isBatch processed windows (pending: Request<'a> list) =
        let fresh = pending |> List.filter (fun r -> (now - r.startedAt).TotalSeconds < 30.0)
                    |> List.map (fun r ->
                        if r.reserved |> Option.exists (fun hwnd -> Set.contains hwnd processed) then
                            { r with reserved = None }
                        else r)
        let windows = windows |> List.filter (fun (hwnd, _) -> not (Set.contains hwnd processed))
        let eligible hwnd path r =
            isBatch r.destination && r.reserved.IsNone && not (r.existing.Contains hwnd) &&
            String.Equals(r.exePath, path, StringComparison.OrdinalIgnoreCase)
        // Bind the windows with the fewest possible owners first.
        windows |> List.sortBy (fun (hwnd, path) -> fresh |> List.filter (eligible hwnd path) |> List.length)
        |> List.fold (fun requests (hwnd, path) ->
            if requests |> List.exists (fun r -> r.reserved = Some hwnd) then requests
            else
                let candidate = requests |> List.tryFind (eligible hwnd path)
                requests |> List.map (fun r ->
                    if candidate |> Option.exists (fun c -> c.id = r.id) then { r with reserved = Some hwnd }
                    else r)) fresh

    let takeForBatches isBatch now exePath hwnd (pending: Request<'a> list) =
        let fresh = pending |> List.filter (fun r -> (now - r.startedAt).TotalSeconds < 30.0)
        let owner = fresh |> List.tryFind (fun r -> r.reserved = Some hwnd)
        let candidates = fresh |> List.filter (fun r ->
            (match owner with Some bound -> r.id = bound.id | None -> r.reserved.IsNone) &&
            not (r.existing.Contains hwnd) &&
            String.Equals(r.exePath, exePath, StringComparison.OrdinalIgnoreCase))
        // A path can be temporarily unreadable during reservation. Prefer a
        // later batch that excludes additional windows, leaving earlier
        // requests available for those windows when their paths become readable.
        // Equal snapshots retain FIFO order; ordinary routes keep their order.
        let matched = candidates |> List.fold (fun chosen candidate ->
            match chosen with
            | None -> Some candidate
            | Some previous when isBatch previous.destination && isBatch candidate.destination &&
                                 not (Set.isSubset candidate.existing previous.existing) -> Some candidate
            | _ -> chosen) None
        matched, (fresh |> List.filter (fun r -> matched |> Option.forall (fun m -> m.id <> r.id)))

    let take now exePath hwnd pending = takeForBatches (fun _ -> false) now exePath hwnd pending

    // Use exactly the same normalized title as ordinary restore. Never delete
    // entries created after this operation, even if the title changes later.
    let suppressWith sameApp now request title identity entries =
        match active now request with
        | None -> false, entries
        | Some(r) ->
            true, (entries |> List.filter (fun entry ->
                let path, savedTitle, closedAt = identity entry
                not (title <> "" && closedAt <= r.startedAt &&
                     sameApp path r.exePath &&
                     savedTitle = title)))

    let suppress now request title identity entries =
        suppressWith (fun a b -> String.Equals(a, b, StringComparison.OrdinalIgnoreCase)) now request title identity entries

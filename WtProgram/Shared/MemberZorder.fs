namespace Bemo

module MemberZorder =
    // Keep layer slots from the last logical order; sort within each layer.
    // Homogeneous groups retain the exact legacy OS order, including ties.
    let selection isTopmost previous foreground nativeOrder =
        let top, normal = nativeOrder |> List.partition isTopmost
        if List.isEmpty top || List.isEmpty normal then nativeOrder
        else
            let members = Set.ofList nativeOrder
            let retained = previous |> List.filter (fun h -> Set.contains h members) |> List.distinct
            let slots = retained @ (nativeOrder |> List.filter (fun h -> not (List.contains h retained)))
            let rec merge slots top normal =
                match slots, top, normal with
                | [], _, _ -> []
                | h :: rest, t :: ts, _ when isTopmost h -> t :: merge rest ts normal
                | _ :: rest, _, n :: ns -> n :: merge rest top ns
                | _ -> []
            let ordered = merge slots top normal
            match foreground with
            | Some h when Set.contains h members -> h :: (ordered |> List.filter ((<>) h))
            | _ -> ordered

    // Only successful placements advance the anchor of that member's layer.
    let layerAnchor topAnchor layer anchors =
        match Map.tryFind layer anchors with
        | Some anchor -> Some anchor
        | None when layer -> None
        | None -> Some topAnchor

    let recordPlacement layer hwnd succeeded anchors =
        if succeeded then Map.add layer hwnd anchors else anchors

    // A batch anchor may be a strip, guard or external window. Never carry
    // its layer across to a body; use the preceding peer in the same layer.
    let placements topAnchor isTopmost order =
        order |> List.mapi (fun i h ->
            if i = 0 then None
            else
                let before = order |> List.take i |> List.rev
                let anchor =
                    if List.head before = topAnchor then Some topAnchor
                    else
                        match before |> List.tryFind (fun p -> p <> topAnchor && isTopmost p = isTopmost h) with
                        | Some peer -> Some peer
                        | None when isTopmost h -> None
                        | None -> Some topAnchor
                anchor |> Option.map (fun peer -> peer, h)) |> List.choose id

// Single-insert planning against the previous append/move/normalize rules.
// Synthetic tab ids and app numbers only; no windows or settings are read.
#load "TabOrder.fs"
open Bemo

let mutable checks = 0
let check name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

type T = { id: int; app: int; edge: int; left: bool; pin: bool }
let tab id app edge left pin = { id = id; app = app; edge = edge; left = left; pin = pin }
let effective centered t = centered || t.left
let zone centered t = t.edge * 4 + TabOrder.zoneOf (effective centered t) t.pin
let state centered t : TabOrder.DockState<bool> =
    { alignment = effective centered t; pinned = t.pin; zone = zone centered t }
let anchorFor arrival peers =
    peers |> List.tryFindBack (fun t -> t.edge = arrival.edge && t.app = arrival.app)
let singleInsert centered eligible arrival peers =
    let dock =
        (if eligible then anchorFor arrival peers else None)
        |> Option.bind (fun anchor ->
            TabOrder.planDock (state centered arrival) anchor (state centered)
                (fun t -> t.edge = arrival.edge)
                (fun left pin -> arrival.edge * 4 + TabOrder.zoneOf left pin) peers)
    match dock with
    | None -> TabOrder.addTab arrival (zone centered arrival) None (zone centered) peers
    | Some(final, index) ->
        let arrival = { arrival with left = (if centered then arrival.left else final.alignment); pin = final.pinned }
        TabOrder.addTabAt arrival final.zone index (zone centered) peers

// Reference model of the committed two-step path. Keep its splice and
// neighbor searches independent from planDock's direct index arithmetic.
let previous centered eligible arrival peers =
    let added = TabOrder.addTab arrival (zone centered arrival) None (zone centered) peers
    match (if eligible then anchorFor arrival peers else None) with
    | None -> added
    | Some anchor ->
        let current = added |> List.findIndex (fun t -> t.id = arrival.id)
        let at = added |> List.findIndex (fun t -> t.id = anchor.id)
        if current = at + 1 && effective centered arrival = effective centered anchor then added
        else
            let arrival = { arrival with left = if centered then arrival.left else anchor.left }
            let target = (peers |> List.findIndex (fun t -> t.id = anchor.id)) + 1
            let before, after = List.splitAt target peers
            let inBand t = t.edge = arrival.edge && effective centered t = effective centered arrival
            let left = before |> List.filter inBand |> List.tryLast
            let right = after |> List.tryFind inBand
            let pin =
                if arrival.pin then
                    match left with Some t when not t.pin -> false | _ -> true
                else
                    match right with Some t when t.pin -> true | _ -> false
            (before @ [{ arrival with pin = pin }] @ after) |> List.sortBy (zone centered)

let run centered eligible arrival peers =
    let result = singleInsert centered eligible arrival peers
    check "same final state and order as previous path" (previous centered eligible arrival peers) result
    check "one arrival" 1 (result |> List.filter (fun t -> t.id = arrival.id) |> List.length)
    check "peers unchanged" peers (result |> List.filter (fun t -> t.id <> arrival.id))
    check "canonical bands" (result |> List.sortBy (zone centered)) result
    result

let states = [true, true; true, false; false, true; false, false]
for centered in [false; true] do
    for edge in 0 .. 3 do
        for l1,p1 in states do
            for l2,p2 in states do
                for l3,p3 in states do
                    for mask in 0 .. 7 do
                        let app bit = if mask &&& (1 <<< bit) <> 0 then 1 else 2
                        let peers =
                            [tab 1 (app 0) edge l1 p1; tab 2 (app 1) edge l2 p2; tab 3 (app 2) edge l3 p3
                             tab 4 1 ((edge + 1) % 4) false true; tab 5 1 ((edge + 2) % 4) true false]
                            |> List.sortBy (zone centered)
                        for initialLeft,initialPin in states do
                            let arrival = tab 9 1 edge initialLeft initialPin
                            run centered true arrival peers |> ignore
                            run centered false arrival peers |> ignore

// The earlier F,X,F,X failure: saved start alignment, existing end band.
let initial = [tab 0 1 0 false false] @ [for id in 1 .. 5 -> tab (-id) 2 0 false false]
let mutable current = initial
for id in 1 .. 5 do
    current <- run false true (tab id 1 0 true false) current
check "successive AppF arrivals remain adjacent"
    [0; 1; 2; 3; 4; 5; -1; -2; -3; -4; -5] (current |> List.map (fun t -> t.id))

let pinCase name initialPin peers expectedPin expectedIds =
    let result = run false true (tab 9 1 0 false initialPin) peers
    check name expectedPin ((result |> List.find (fun t -> t.id = 9)).pin)
    check (name + " order") expectedIds (result |> List.map (fun t -> t.id))
pinCase "enter pinned band" false [tab 1 1 0 true true; tab 2 2 0 true true] true [1; 9; 2]
pinCase "leave pinned band" true [tab 1 1 0 true false; tab 2 2 0 true false] false [1; 9; 2]
pinCase "boundary keeps unpinned arrival" false [tab 1 1 0 true true; tab 2 2 0 true false] false [1; 9; 2]
pinCase "adjacent arrival skips smart-pin" false [tab 1 1 0 false true] false [1; 9]
check "empty group appends" [tab 9 1 0 true false] (singleInsert false true (tab 9 1 0 true false) [])
check "missing anchor yields no plan" None
    (TabOrder.planDock (state false (tab 9 1 0 true false)) (tab 8 1 0 true false)
        (state false) (fun _ -> true) (fun left pin -> TabOrder.zoneOf left pin) initial)
printfn "NewWindowDock: %d checks passed" checks

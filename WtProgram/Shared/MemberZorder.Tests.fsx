#load "MemberZorder.fs"
open Bemo.MemberZorder
let mutable checks = 0
let equal label expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual
let top h = h = "T" || h = "U"
equal "foreground ordinary member" ["A";"T"] (selection top ["T";"A"] (Some "A") ["T";"A"])
equal "external foreground preserves slots" ["A";"T"] (selection top ["A";"T"] (Some "X") ["T";"A"])
equal "absent foreground preserves slots" ["A";"T"] (selection top ["A";"T"] None ["T";"A"])
equal "clicked topmost member" ["T";"A"] (selection top ["A";"T"] (Some "T") ["T";"A"])
equal "all topmost uses OS" ["U";"T"] (selection top ["T";"U"] None ["U";"T"])
equal "same layer follows OS within slots" ["B";"U";"A";"T"]
    (selection top ["A";"T";"B";"U"] None ["U";"T";"B";"A"])
equal "removed members disappear and new members join" ["B";"U";"T"]
    (selection top ["A";"B";"T"] None ["U";"T";"B"])
equal "empty" [] (selection top ["A"] None [])
let rec permutations = function
    | [] -> [[]]
    | xs -> [for x in xs do for tail in permutations (List.filter ((<>) x) xs) do yield x :: tail]
for nativeOrder in permutations ["A";"B";"C";"D"] do
    for previous in permutations ["A";"B";"C";"D"] do
        for foreground in [None;Some "A";Some "X"] do
            equal "ordinary selection exactly equals legacy" nativeOrder (selection top previous foreground nativeOrder)
    equal "ordinary batch exactly equals legacy pairs" (List.pairwise nativeOrder) (placements "TOP" top nativeOrder)
    equal "ordinary raised batch equals legacy pairs" (List.pairwise ("TOP" :: nativeOrder))
        (placements "TOP" top ("TOP" :: nativeOrder))
equal "mixed batch uses preceding same-layer peer" [("TOP","A");("T","U");("A","B")]
    (placements "TOP" top ["T";"A";"U";"B"])
equal "topmost body is not moved behind normal body" [("A","B")]
    (placements "TOP" top ["A";"T";"B"])
for order in permutations ["T";"U";"A";"B"] do
    for anchor, h in placements "TOP" top order do
        equal "each native insertion preserves layer" true (anchor = "TOP" || top anchor = top h)
let beforeAdditional = checks
let mutable selectionCases = 0
let verifySelection isTopmost previous foreground nativeOrder =
    selectionCases <- selectionCases + 1
    let actual = selection isTopmost previous foreground nativeOrder
    equal "mixed selection is a permutation without duplicates" (List.sort nativeOrder) (List.sort actual)
    let memberForeground = foreground |> Option.filter (fun h -> List.contains h nativeOrder)
    match memberForeground with
    | Some h -> equal "member foreground leads" h (List.head actual)
    | None -> ()
    for layer in [false; true] do
        let remaining order = order |> List.filter (fun h -> isTopmost h = layer && Some h <> memberForeground)
        equal "layer order except foreground matches native order" (remaining nativeOrder) (remaining actual)

// Exhaust the bounded domain: 2..5 live symbols, every mixed layer assignment,
// every partial permutation with one removable symbol, and one duplicate of
// each retained symbol appended. Missing live symbols represent new members.
let rec partialPermutations xs =
    [ yield []
      for x in xs do
          for tail in partialPermutations (List.filter ((<>) x) xs) do yield x :: tail ]
for count in 2..5 do
    let members = [1..count]
    let previousOrders =
        partialPermutations (0 :: members)
        |> List.collect (fun order -> order :: (order |> List.map (fun h -> order @ [h])))
    for mask in 1..(1 <<< count) - 2 do
        let isTopmost h = h > 0 && (mask &&& (1 <<< (h - 1))) <> 0
        let nativeOrder = List.filter isTopmost members @ List.filter (isTopmost >> not) members
        let foregrounds = None :: Some -1 :: (members |> List.map Some)
        for previous in previousOrders do
            for foreground in foregrounds do
                verifySelection isTopmost previous foreground nativeOrder
        // Every old layer assignment, including homogeneous groups, may become
        // the current mixed assignment. Feed its actual saved selection forward.
        for oldMask in 0..(1 <<< count) - 1 do
            let oldTop h = h > 0 && (oldMask &&& (1 <<< (h - 1))) <> 0
            let oldNative = List.filter oldTop members @ List.filter (oldTop >> not) members
            for foreground in foregrounds do
                let previous = selection oldTop (List.rev members) foreground oldNative
                verifySelection isTopmost previous foreground nativeOrder

let auxiliaryTop h = List.contains h ["S";"G";"X"]
equal "topmost strip and guard do not promote body"
    [("TOP","S");("S","G");("TOP","A")]
    (placements "TOP" auxiliaryTop ["TOP";"S";"G";"A"])
equal "external topmost anchor does not promote normal stack"
    [("TOP","S");("S","G");("G","A")]
    (placements "TOP" ((=) "X") ["X";"S";"G";"A"])
equal "normal auxiliary windows do not demote topmost body"
    [("TOP","S");("S","G")]
    (placements "TOP" top ["TOP";"S";"G";"T"])
equal "only strip topmost keeps normal guard and body chained"
    [("TOP","S");("TOP","G");("G","A")]
    (placements "TOP" ((=) "S") ["TOP";"S";"G";"A"])
equal "only guard topmost keeps body behind normal strip"
    [("TOP","S");("S","A")]
    (placements "TOP" ((=) "G") ["TOP";"S";"G";"A"])
let chain isTopmost front steps =
    let mutable anchors = Map.ofList [(isTopmost front, front)]
    [for h, succeeded in steps do
        let layer = isTopmost h
        let anchor = layerAnchor "TOP" layer anchors
        // A skipped insertion succeeds and becomes the peer for later members.
        anchors <- recordPlacement layer h (anchor.IsNone || succeeded) anchors
        match anchor with
        | Some peer -> yield peer, h
        | None -> ()]
equal "A T B keeps B behind A" [("A","B")]
    (chain top "A" ["T",true;"B",true])
equal "T A B chains normal members" [("TOP","A");("A","B")]
    (chain top "T" ["A",true;"B",true])
equal "T A U keeps U behind T" [("TOP","A");("T","U")]
    (chain top "T" ["A",true;"U",true])
for isTopmost in [(fun _ -> false); (fun _ -> true)] do
    equal "homogeneous chain matches legacy" [("A","B");("B","C")]
        (chain isTopmost "A" ["B",true;"C",true])
    equal "failed insertion retains last successful anchor" [("A","B");("A","C");("C","D")]
        (chain isTopmost "A" ["B",false;"C",true;"D",true])
equal "skipped topmost insertion succeeds and seeds its layer" [("A","B");("T","U")]
    (chain top "A" ["T",false;"B",true;"U",true])
equal "failed normal insertion does not seed its layer" [("TOP","A");("T","U");("TOP","B")]
    (chain top "T" ["A",false;"U",true;"B",true])
equal "failure retains each independent layer" [("TOP","A");("T","U");("A","B")]
    (chain top "T" ["A",true;"U",false;"B",true])
equal "topmost member with normal anchor is excluded" []
    (placements "TOP" top ["A";"T"])
equal "explicit TOP still raises topmost member" [("TOP","T")]
    (placements "TOP" top ["TOP";"T"])
equal "normal member with topmost anchor uses TOP" [("TOP","A")]
    (placements "TOP" top ["T";"A"])
equal "skipped member still anchors next topmost member" [("T","U")]
    (placements "TOP" top ["A";"T";"U"])
equal "missing topmost layer means no native call" None
    (layerAnchor "TOP" true (Map.ofList [(false,"A")]))
equal "missing normal layer uses TOP" (Some "TOP")
    (layerAnchor "TOP" false (Map.ofList [(true,"T")]))
for isTopmost in [(fun _ -> false); (fun _ -> true)] do
    for order in permutations ["A";"B";"C";"D"] do
        equal "homogeneous batch retains every legacy pair" (List.pairwise order)
            (placements "TOP" isTopmost order)
        equal "homogeneous explicit raise retains every legacy pair" (List.pairwise ("TOP" :: order))
            (placements "TOP" isTopmost ("TOP" :: order))
printfn "%d mixed selection cases; %d additional checks; %d total checks passed" selectionCases (checks - beforeAdditional) checks

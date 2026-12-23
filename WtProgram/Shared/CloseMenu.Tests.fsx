// TestRuntime: Manual
#r "../../Newtonsoft.Json.dll"
#load "TabOrder.fs"
#load "SavedTabState.fs"
#load "SnapGeometry.fs"
#load "TabBehaviorPolicy.fs"
#load "TabEdges.fs"
open Bemo.TabEdges
let mutable checks = 0
let equal label expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual
let tabs = [1, Edge.Top; 2, Edge.Left; 3, Edge.Right; 4, Edge.Bottom]
let ids = tabs |> List.map fst
for mask in 0 .. 15 do
    let selection = ids |> List.filter (fun id -> mask &&& (1 <<< (id - 1)) <> 0) |> Set.ofList
    let selected, enabled = selectedCloseMenuTargets ids selection
    let others, sections = closeMenuTargets priority tabs selection
    equal "selected targets" (ids |> List.filter selection.Contains) selected
    equal "partition preserves every tab" (Set.ofList ids) (Set.ofList (selected @ others))
    equal "partial selection only" (mask > 0 && mask < 15) enabled
    for _, targets, unselected in sections do
        let chosen, partial = selectedCloseMenuTargets targets selection
        equal "edge targets" (targets |> List.filter selection.Contains) chosen
        equal "existing edge rule" (not chosen.IsEmpty && not unselected.IsEmpty) partial
equal "empty group" ([], false) (selectedCloseMenuTargets [] (Set.ofList [1]))
equal "single active tab" ([1], false) (selectedCloseMenuTargets [1] (Set.ofList [1]))
equal "active tab only" ([1], true) (selectedCloseMenuTargets ids (Set.ofList [1]))
equal "cross-edge selection ignores absent ids" ([1; 3], true) (selectedCloseMenuTargets ids (Set.ofList [1; 3; 9]))
let others, sections = closeMenuTargets [Edge.Top] tabs (Set.ofList [1; 3])
equal "group selection spans hidden edges" ([1; 3], true) (selectedCloseMenuTargets ids (Set.ofList [1; 3]))
equal "unselected group targets unchanged" [2; 4] others
equal "edge sections respect allowed edges" [Edge.Top] (sections |> List.map (fun (edge, _, _) -> edge))
let visibleMenu allowed tabs retained =
    let selection = defaultArg retained Set.empty
    let ids = List.map fst tabs
    let others, edges = closeMenuTargets allowed tabs selection
    let item edge kind targets enabled = Some(edge, kind, targets), enabled && not (List.isEmpty targets)
    let selected, partial = selectedCloseMenuTargets ids selection
    let sections =
        [ [ item None 0 ids true
            item None 1 selected partial
            item None 2 others retained.IsSome ] ] @
        (edges |> List.map (fun (edge, targets, unselected) ->
            let chosen, partial = selectedCloseMenuTargets targets selection
            [ item (Some edge) 0 targets true
              item (Some edge) 1 chosen partial
              item (Some edge) 2 unselected partial ]))
    closeMenuItems None sections
let allItem edge targets = Some(edge, 0, targets)
let allOnly =
    [allItem None ids] @
    (tabs |> List.collect (fun (id, edge) -> [None; allItem (Some edge) [id]]))
equal "no selection hides disabled items" allOnly (visibleMenu priority tabs None)
equal "all selected hides disabled items" allOnly (visibleMenu priority tabs (Some(Set.ofList ids)))
let oneEdge = [1, Edge.Right; 2, Edge.Right]
equal "only occupied edge has a section"
    [allItem None [1; 2]; None; allItem (Some Edge.Right) [1; 2]]
    (visibleMenu priority oneEdge None)
equal "empty allowed edges have no separators" [allItem None [1; 2]]
    (visibleMenu [Edge.Top; Edge.Left; Edge.Bottom] oneEdge None)
equal "empty group has no items" [] (visibleMenu priority [] None)
let pairedTabs = priority |> List.mapi (fun index edge -> [(index * 2 + 1, edge); (index * 2 + 2, edge)]) |> List.concat
let pairedIds = List.map fst pairedTabs
let pairedSelection = Set.ofList [1; 3; 5; 7]
let expectedSection edge targets =
    [ allItem edge targets
      Some(edge, 1, List.filter pairedSelection.Contains targets)
      Some(edge, 2, List.filter (fun id -> not (pairedSelection.Contains id)) targets) ]
let expectedAll =
    expectedSection None pairedIds @
    (priority |> List.collect (fun edge ->
        None :: expectedSection (Some edge) (pairedTabs |> List.choose (fun (id, e) -> if e = edge then Some id else None))))
equal "all enabled items retain order and targets" expectedAll (visibleMenu priority pairedTabs (Some pairedSelection))
equal "empty sections leave no leading trailing or repeated separators"
    [1; 0; 3]
    (closeMenuItems 0 [[(9, false)]; [1, true; 2, false]; []; [(8, false)]; [(3, true)]; [(7, false)]])
equal "all disabled sections disappear" [] (closeMenuItems 0 [[(1, false)]; []; [(2, false)]])
for mask in 0 .. 255 do
    let selection = pairedIds |> List.filter (fun id -> mask &&& (1 <<< (id - 1)) <> 0) |> Set.ofList
    let menu = visibleMenu priority pairedTabs (Some selection)
    equal "no leading separator" false (List.head menu = None)
    equal "no trailing separator" false (List.last menu = None)
    equal "no consecutive separators" false (menu |> List.pairwise |> List.exists (fun (a, b) -> a = None && b = None))
printfn "PASS %d close menu checks" checks

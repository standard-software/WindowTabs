#r "../../Newtonsoft.Json.dll"
#load "TabOrder.fs"
#load "SavedTabState.fs"
#load "SnapGeometry.fs"
#load "TabBehaviorPolicy.fs"
#load "TabEdges.fs"
open Bemo

let mutable checks = 0
let equal label expected actual =
    checks <- checks + 1
    if actual <> expected then failwithf "%s: expected %A, got %A" label expected actual

let members = Set.ofList [1; 3; 4]
let moving pivot block = TabOrder.dropMembers members.Contains pivot block
equal "departed single pivot" [] (moving 2 [])
equal "retained single pivot" [3] (moving 3 [])
equal "departed selected member" [3; 1] (moving 3 [3; 2; 1])
equal "departed pivot retains selected members" [3; 1] (moving 2 [2; 3; 1])
equal "all departed does not fall back to pivot" [] (moving 2 [2; 5])
equal "empty membership" [] (TabOrder.dropMembers (fun _ -> false) 2 [2; 3])
equal "unchanged block order" [4; 1; 3] (moving 1 [4; 1; 3])
equal "foreign arrival already admitted" [3; 4] (moving 3 [3; 4])

for edge in TabEdges.priority do
    for centered in [Set.empty; Set.singleton edge] do
        let before = [1; 3; 4] |> List.map (fun id -> TabEdges.placed id edge TabEdges.AlignStart false)
        for pivot, block in [2, []; 2, [2; 3]; 3, [3; 2]; 2, [2; 5]] do
            let carried = moving pivot block
            let after = TabEdges.moveIntoStripWithCentered centered edge carried 0 None before
            equal "edge drop preserves membership" members (after |> List.map (fun p -> p.id) |> Set.ofList)
            equal "edge drop retains member count" before.Length after.Length
            if carried.IsEmpty then equal "departed block leaves order unchanged" before after

for edge in [TabEdges.Edge.Left; TabEdges.Edge.Right; TabEdges.Edge.Bottom] do
    for alignment in [TabEdges.AlignStart; TabEdges.AlignEnd] do
        for centered in [Set.empty; Set.singleton edge] do
            let before = [1; 3; 4] |> List.map (fun id -> TabEdges.placed id edge alignment false)
            let carried = moving 2 [2; 3; 1]
            let after = TabEdges.moveIntoStripWithCentered centered edge carried 0 (Some alignment) before
            equal "departed pivot uses remaining committed alignment" (Some alignment)
                (TabEdges.alignmentAfterDrop 2 carried after)
            equal "empty carried block has no alignment" None
                (TabEdges.alignmentAfterDrop 2 [] after)
            equal "missing carried entry is skipped" (Some alignment)
                (TabEdges.alignmentAfterDrop 2 [5; 3] after)
    let mixed = [TabEdges.placed 1 edge TabEdges.AlignStart false; TabEdges.placed 3 edge TabEdges.AlignEnd false]
    equal "live pivot keeps its own alignment" (Some TabEdges.AlignEnd)
        (TabEdges.alignmentAfterDrop 3 [1; 3] mixed)
    equal "departed pivot follows carried order" (Some TabEdges.AlignStart)
        (TabEdges.alignmentAfterDrop 2 [1; 3] mixed)
    equal "departed pivot follows reversed carried order" (Some TabEdges.AlignEnd)
        (TabEdges.alignmentAfterDrop 2 [3; 1] mixed)

printfn "GhostTab: %d checks passed" checks

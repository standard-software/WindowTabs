// Pure selection policy checks; no windows or processes are created.
#load "TabButtonPolicy.fs"
open Bemo
let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let order = [3; 1; 4; 2]
for confirm in [false; true] do
    for active in [None; Some 1; Some 2; Some 9] do
        for mask in 0..31 do
            let selected = [1..5] |> List.filter (fun i -> mask &&& (1 <<< (i-1)) <> 0) |> Set.ofList
            let targets = CloseAllButtonPolicy.selectedTargets confirm order active selected
            let expected = order |> List.filter (fun i -> Some i = active || selected.Contains i) |> Set.ofList
            let multi = confirm && (active |> Option.exists (fun i -> List.contains i order)) && expected.Count > 1
            check "multi-selection gate" multi targets.IsSome
            check "count includes active once" (if multi then Some expected.Count else None) (CloseAllButtonPolicy.selectedCount targets)
            check "initial checks preserve row order" (order |> List.map (fun i -> not multi || expected.Contains i)) (CloseAllButtonPolicy.initialChecks order targets)
check "empty group" None (CloseAllButtonPolicy.selectedTargets true [] (Some 1) (Set.singleton 2))
check "stale selection" None (CloseAllButtonPolicy.selectedTargets true order (Some 1) (Set.singleton 9))
check "active alone explicitly selected" None (CloseAllButtonPolicy.selectedTargets true order (Some 1) (Set.singleton 1))
check "all selected" [true;true;true;true] (CloseAllButtonPolicy.initialChecks order (Some(Set.ofList order)))
printfn "PASS close-all selection policy"

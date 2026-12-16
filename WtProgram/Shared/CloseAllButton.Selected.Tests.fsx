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

for isOpen in [false; true] do
    for hasWindows in [false; true] do
        for confirm in [false; true] do
            let expected =
                if isOpen then CloseAllButtonPolicy.CancelDialog
                elif not hasWindows then CloseAllButtonPolicy.Ignore
                elif confirm then CloseAllButtonPolicy.OpenDialog
                else CloseAllButtonPolicy.CloseImmediately
            check "toggle policy" expected (CloseAllButtonPolicy.dialogAction isOpen hasWindows confirm)
let valid alive current existing target =
    CloseAllButtonPolicy.validTarget alive (Set.ofList current) (fun item -> List.contains item existing) target
check "current live member" true (valid true [1;2;4] [1;2;4] 1)
check "departed member" false (valid true [2;4] [1;2;4] 1)
check "destroyed window" false (valid true [1;2] [2] 1)
check "destroyed group" false (valid false [1;2] [1;2] 1)
check "merged source" false (valid true [] [1;2] 1)
check "independent group opens" CloseAllButtonPolicy.OpenDialog (CloseAllButtonPolicy.dialogAction false true true)
printfn "PASS close-all modeless policy"

for button in [false; true] do
    for active in [false; true] do
        for neverDeactivated in [false; true] do
            for userClosing in [false; true] do
                for shuttingDown in [false; true] do
                    for exists in [false; true] do
                        for closing in [false; true] do
                            check "focus return requires uninterrupted activation and a surviving target"
                                (button && active && neverDeactivated && userClosing && not shuttingDown && exists && not closing)
                                (CloseAllButtonPolicy.shouldRestoreFocus button active neverDeactivated userClosing shuttingDown exists closing)
check "uninterrupted active cancel can restore" true
    (CloseAllButtonPolicy.shouldRestoreFocus true true true true false true false)
check "reactivated dialog cannot restore its original target" false
    (CloseAllButtonPolicy.shouldRestoreFocus true true false true false true false)
printfn "PASS close-all focus policy"

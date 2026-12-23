#load "RestoreFrontPolicy.fs"
open Bemo

let mutable checks = 0
let check name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

// Full decision table, including cleared holds and nonmember targets.
for hasHold in [false; true] do
    for user in [false; true] do
        for memberNow in [false; true] do
            for memberAtStart in [false; true] do
                for chosenIsHeld in [false; true] do
                    let expected =
                        match hasHold, user, memberNow, memberAtStart, chosenIsHeld with
                        | true, _, true, false, _ -> true
                        | true, true, true, true, false -> true
                        | _ -> false
                    check "cancellation decision" expected
                        (RestoreFrontPolicy.shouldCancel hasHold user memberNow memberAtStart chosenIsHeld)

// A delayed sibling foreground event and timer cannot revive a cancelled hold.
let mutable held = true
let activate user memberNow memberAtStart =
    if RestoreFrontPolicy.shouldCancel held user memberNow memberAtStart false then held <- false
activate false true true
check "surfacing original sibling preserves hold" true held
activate false false false
check "outside foreground preserves hold" true held
activate true true true
check "explicit existing tab selection clears hold" false held
activate false true true
check "late sibling event leaves hold cleared" false held
check "backstop has no target to reassert" false held
held <- true
activate false true false
check "foreground newcomer clears hold" false held
held <- true
activate true true true
check "a fresh hold can independently be cancelled" false held
for action in ["click"; "drag start"; "hover activation"; "file drag-over"] do
    check (action + " on held tab preserves hold") false
        (RestoreFrontPolicy.shouldCancel true true true true true)
    check (action + " on another tab releases hold") true
        (RestoreFrontPolicy.shouldCancel true true true true false)
check "held target does not weaken newcomer rule" true
    (RestoreFrontPolicy.shouldCancel true false true false true)
printfn "RestoreFrontPolicy: %d checks passed" checks

// Run with .NET Framework FSI. No windows or processes are created.
#r "System.Drawing"
#load "AddTabButton.fs"
#load "ExplicitLaunch.fs"
open System
open Bemo
let mutable checks = 0
let check name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let order = [1; 2; 3; 4]
let selected = Set.ofList [2; 3]
let targets = AddTabButton.launchTargets order (Some 1) selected
let retained = AddTabButton.selectionToRetain order (Some 1) selected
check "active plus selected" [1; 2; 3] targets
check "retain active plus selected" [1; 2; 3] retained
check "visual order before active" [1; 2; 3] (AddTabButton.launchTargets order (Some 3) (Set.ofList [2; 1]))
check "empty group" [] (AddTabButton.launchTargets [] None Set.empty)
check "single active launch" [1] (AddTabButton.launchTargets order (Some 1) Set.empty)
check "single active retention unchanged" [] (AddTabButton.selectionToRetain order (Some 1) Set.empty)
check "explicit active not duplicated" [1] (AddTabButton.launchTargets order (Some 1) (Set.singleton 1))
check "explicit active alone not multi" [] (AddTabButton.selectionToRetain order (Some 1) (Set.singleton 1))
check "stale selection ignored" [] (AddTabButton.selectionToRetain order (Some 1) (Set.singleton 9))
check "no active multi-selection" [2; 3] (AddTabButton.launchTargets order None selected)
let paths = Map.ofList [1, "app.exe"; 2, "app.exe"; 3, "app.exe"]
check "same executable launched three times" ["app.exe"; "app.exe"; "app.exe"] (AddTabButton.launchPrograms targets paths |> List.map snd)
check "unreadable executable skipped in order" [1; 3]
    (AddTabButton.launchPrograms targets (paths |> Map.add 2 " ") |> List.map fst)
check "missing path skipped" [1; 3]
    (AddTabButton.launchPrograms targets (paths |> Map.remove 2) |> List.map fst)
check "no executable yields no launch" [] (AddTabButton.launchPrograms targets Map.empty)
let now = DateTime(2000, 1, 1)
let request index path : ExplicitLaunch.Request<int list> = {
    id = Guid.Parse(sprintf "00000000-0000-0000-0000-%012d" index)
    exePath = path; startedAt = now; existing = Set.ofList [IntPtr 1; IntPtr 2; IntPtr 3]
    reserved = None; destination = retained
}
let mutable pending = [request 1 "app.exe"; request 2 "app.exe"; request 3 "other.exe"]
for hwnd, path in [5, "other.exe"; 6, "APP.EXE"; 7, "app.exe"] do
    let matched, rest = ExplicitLaunch.take (now.AddSeconds 1.) path (IntPtr hwnd) pending
    check "every arrival retains same originals" (Some retained) (matched |> Option.map (fun r -> r.destination))
    check "only one request consumed" (pending.Length - 1) rest.Length
    pending <- rest
check "all three requests consumed" [] pending

let state : AddTabButton.Retention<int> = {
    originalActive = 1; selected = Set.ofList [2; 3]; arrival = None
}
let members = Set.ofList [1..8]
let step active selection pending =
    match pending with
    | None -> selection, None
    | Some r -> AddTabButton.advanceRetention members active false selection r
let observed = AddTabButton.observeArrival 5 state
let before, waiting = step (Some 1) selected (Some observed)
check "background arrival does not select active" selected before
check "background arrival waits outside selection" (Some observed) waiting
let after, consumed = step (Some 5) before waiting
check "first activation selects original active" (Set.ofList [1; 2; 3]) after
check "first activation consumes retention" None consumed
check "later arrival cannot restore user selection" (Set.empty, None) (step (Some 6) Set.empty consumed)
check "user change before activation cancels" (Set.singleton 2, None) (step (Some 5) (Set.singleton 2) waiting)
check "explicit cancellation stays cancelled" (selected, None) (step (Some 5) selected None)
check "ordinary activation cancels transfer" (selected, None) (step (Some 4) selected waiting)
check "closed original active cannot be restored" (selected, None)
    (AddTabButton.advanceRetention (Set.remove 1 members) (Some 5) false selected observed)
check "moved selected member is not restored" (Set.ofList [1; 3], None)
    (AddTabButton.advanceRetention (Set.remove 2 members) (Some 5) false (Set.singleton 3) observed)
let secondObserved = AddTabButton.observeArrival 6 observed
check "residual request cannot rearm background arrival" observed secondObserved
check "unrelated residual arrival cannot transfer selection" (selected, None)
    (step (Some 6) selected (Some secondObserved))
check "active always removed from explicit set" (Set.ofList [1; 2; 3], None)
    (step (Some 5) (Set.add 5 selected) (Some observed))
check "next click includes new active" [1; 2; 3; 5]
    (AddTabButton.launchTargets [1; 2; 3; 5] (Some 5) after)

let h (i: int) = IntPtr i
let first = request 10 "app.exe"
let later = { request 11 "app.exe" with existing = Set.add (h 5) first.existing }
// Reproduce the reported hole: newest window consumes the oldest request.
let _, brokenRest = ExplicitLaunch.take now "app.exe" (h 6) [first; later]
check "different exclusions reproduce old hole" None (fst (ExplicitLaunch.take now "app.exe" (h 5) brokenRest))
let reserve windows pending = ExplicitLaunch.reserve now (fun _ -> true) Set.empty windows pending
let bound = reserve [(h 5, "app.exe")] [first]
check "next click binds earlier visible arrival" (Some(h 5)) bound.Head.reserved
for arrivals in [[5; 6]; [6; 5]] do
    let mutable pending = bound @ [later]
    for hwnd in arrivals do
        let matched, rest = ExplicitLaunch.take now "app.exe" (h hwnd) pending
        check "overlap keeps correct owner" (Some(if hwnd = 5 then first.id else later.id)) (matched |> Option.map (fun r -> r.id))
        pending <- rest
    check "both overlapping clicks fully consumed" [] pending
// The same batch shares its initial snapshot even after a window is born.
for arrivals in [[5;6;7]; [7;6;5]; [6;5;7]; [5;7;6]; [6;7;5]; [7;5;6]] do
    let mutable pending = [request 20 "app.exe"; request 21 "app.exe"; request 22 "app.exe"]
    for hwnd in arrivals do
        let matched, rest = ExplicitLaunch.take now "app.exe" (h hwnd) pending
        check "shared exclusions accept every scan order" true matched.IsSome
        pending <- rest
    check "shared batch fully consumed" [] pending
let third = { request 12 "app.exe" with existing = later.existing.Add(h 6) }
for snapshot in [[h 6,"app.exe";h 5,"app.exe"];[h 5,"app.exe";h 6,"app.exe"]] do
    let pending = reserve snapshot [first;later]
    check "restrictive candidate reserved first" [Some(h 5);Some(h 6)] (pending |> List.map (fun r -> r.reserved))
    let pending = reserve snapshot pending
    check "reservation is stable on repeated clicks" [Some(h 5);Some(h 6)] (pending |> List.map (fun r -> r.reserved))
    let mutable pending = pending @ [third]
    for hwnd in [7;6;5] do
        let matched, rest = ExplicitLaunch.take now "app.exe" (h hwnd) pending
        check "third click cannot steal earlier arrivals" (Some(if hwnd=5 then first.id elif hwnd=6 then later.id else third.id)) (matched |> Option.map (fun r -> r.id))
        pending <- rest
    check "three overlapping batches fully consumed" [] pending
check "reserved request still expires at thirty seconds" (None, [])
    (ExplicitLaunch.take (now.AddSeconds 30.) "app.exe" (h 5) bound)
check "other paths cannot consume a reservation" (None,bound)
    (ExplicitLaunch.take now "other.exe" (h 5) bound)
check "non-batch routes are not reserved" [first]
    (ExplicitLaunch.reserve now (fun _ -> false) Set.empty [(h 5,"app.exe")] [first])
check "existing windows are never reserved" [first] (reserve [(h 1,"app.exe")] [first])
// A failed process-path read at the next click must not recreate the hole.
for arrivals in [[5;6];[6;5]] do
    let mutable pending = [first;later]
    for hwnd in arrivals do
        let matched, rest = ExplicitLaunch.takeForBatches (fun _ -> true) now "app.exe" (h hwnd) pending
        check "unreserved overlap keeps eligible owner" (Some(if hwnd=5 then first.id else later.id))
            (matched |> Option.map (fun r -> r.id))
        pending <- rest
    check "unreserved overlap fully consumed" [] pending
let sameSnapshot = request 13 "app.exe"
check "equal snapshots remain FIFO" (Some first.id)
    (ExplicitLaunch.takeForBatches (fun _ -> true) now "app.exe" (h 5) [first;sameSnapshot]
     |> fst |> Option.map (fun r -> r.id))
check "original active cannot be inserted even for an invalid arrival" selected
    (step (Some 1) selected (Some(AddTabButton.observeArrival 1 state)) |> fst)
// A consumed first arrival is visible at the next click, but cannot reserve
// another request. An already grouped, non-explicit window is excluded too.
let originalBatch = [request 30 "app.exe"; request 31 "app.exe"; request 32 "app.exe"]
let taken, unreservedRemaining = ExplicitLaunch.take now "app.exe" (h 5) originalBatch
check "first arrival consumed before next click" true taken.IsSome
let processed = Set.ofList [h 5; h 9]
let observedAgain = [(h 5,"app.exe"); (h 9,"app.exe"); (h 6,"app.exe")]
let remaining = ExplicitLaunch.reserve now (fun _ -> true) processed observedAgain unreservedRemaining
check "processed and grouped windows cannot reserve requests" [Some(h 6);None]
    (remaining |> List.map (fun r -> r.reserved))
let nextBatch = [40..43] |> List.map (fun index ->
    { request index "app.exe" with existing = Set.ofList [h 1; h 2; h 3; h 5; h 6; h 9] })
for arrivals in [[6;7;10;11;12;13]; [13;12;11;10;7;6]; [10;6;11;7;12;13]] do
    let mutable pending = remaining @ nextBatch
    for hwnd in arrivals do
        let matched, rest = ExplicitLaunch.takeForBatches (fun _ -> true) now "app.exe" (h hwnd) pending
        check "partial arrival then reclick retains every destination" (Some retained)
            (matched |> Option.map (fun r -> r.destination))
        pending <- rest
    check "no request dies after partial arrival and reclick" [] pending
let stale = { request 50 "app.exe" with reserved = Some(h 5) }
let cleaned = ExplicitLaunch.reserve now (fun _ -> true) processed [(h 5,"app.exe")] [stale]
check "processed reservation is released" [None] (cleaned |> List.map (fun r -> r.reserved))
check "released request accepts later arrival" true (ExplicitLaunch.take now "app.exe" (h 7) cleaned |> fst |> Option.isSome)

// The second click retains D even if the first batch's E activates first.
let secondClick : AddTabButton.Retention<int> = {
    originalActive = 5; selected = Set.ofList [1;2;3]; arrival = None
}
let originalSelection = Set.ofList [1;2;3]
let stepBatch active selection retention = AddTabButton.advanceRetention members active true selection retention
let unchanged, pendingSecond = stepBatch (Some 6) originalSelection secondClick
check "earlier batch leaves second selection untouched" originalSelection unchanged
check "earlier batch cannot cancel second wait" (Some secondClick) pendingSecond
let secondArrival = AddTabButton.observeArrival 7 (Option.get pendingSecond)
let beforeSecond, registeredSecond = stepBatch (Some 6) unchanged secondArrival
check "registration before foreground keeps second wait" (Some secondArrival) registeredSecond
let afterSecond, consumedSecond = stepBatch (Some 7) beforeSecond (Option.get registeredSecond)
check "second batch retains D on its own arrival" (Set.ofList [1;2;3;5]) afterSecond
check "second batch consumes once" None consumedSecond
check "selection edits cancel even during batch arrivals" (Set.singleton 1,None)
    (stepBatch (Some 6) (Set.singleton 1) secondClick)
check "ordinary foreground still cancels second wait" (originalSelection,None)
    (AddTabButton.advanceRetention members (Some 4) false originalSelection secondClick)
// Ordinary Alt+Tab never changes the explicit set, even with a pending wait.
let onB, ordinaryWait = step (Some 2) selected (Some observed)
check "foregrounding selected B preserves B and C" selected onB
check "ordinary foreground cancels only retention" None ordinaryWait
check "returning to A preserves B and C" (selected,None) (step (Some 1) onB ordinaryWait)
check "cancelled retention does not normalize active selection" (Set.singleton 2,None)
    (step (Some 2) (Set.singleton 2) (Some observed))
printfn "AddTabButton.MultiSelect: %d checks passed" checks

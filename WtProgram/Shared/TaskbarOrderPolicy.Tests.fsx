#load "TaskbarOrderPolicy.fs"
open Bemo.TaskbarOrderPolicy

let check name expected actual = if expected <> actual then failwith name
let members = Set.ofList [1; 2; 3]
check "initial wait" (Wait 3000) (decide 3000 0L 0L 1 members None)
check "before deadline" (Wait 1) (decide 3000 0L 2999L 1 members None)
check "at deadline" Execute (decide 3000 0L 3000L 1 members None)
check "late callback" Execute (decide 3000 0L 5000L 1 members None)
check "change postpones" (Wait 2500) (decide 3000 2500L 3000L 2 members None)
for changed in [1000L; 2000L; 3000L; 4000L] do
    check "busy changes wait" (Wait 2999) (decide 3000 changed (changed + 1L) 2 members None)
check "quiet after burst" Execute (decide 3000 4000L 7000L 2 members None)
check "same front and members" Ignore (decide 3000 0L 3000L 1 members (Some(1, members)))
check "new front" Execute (decide 3000 0L 3000L 2 members (Some(1, members)))
check "new member" Execute (decide 3000 0L 3000L 1 (members.Add 4) (Some(1, members)))
check "removed member" Execute (decide 3000 0L 3000L 1 (members.Remove 3) (Some(1, members)))
check "empty group" Ignore (decide 3000 0L 3000L 1 Set.empty None)
check "single member" Ignore (decide 3000 0L 3000L 1 (Set.singleton 1) None)
check "front removed" Ignore (decide 3000 0L 3000L 4 members None)
check "fixed registration interval" 300 paceMs
check "bounded additions" 3 addAttempts
check "first registration is immediate" 0 (paceRemaining 0 None)
check "registration waits" 300 (paceRemaining 10 (Some 10))
check "registration almost due" 1 (paceRemaining 309 (Some 10))
check "registration due" 0 (paceRemaining 310 (Some 10))
check "wrapped tick count" 290 (paceRemaining (System.Int32.MinValue + 4) (Some (System.Int32.MaxValue - 5)))

let exercise failCount canceled throwDelete throwAdd safe =
    let mutable deletes = 0
    let mutable adds = 0
    use source = new System.Threading.CancellationTokenSource()
    let token = source.Token
    let result = reRegister addAttempts (fun () -> safe)
                    (fun () ->
                        deletes <- deletes + 1
                        if canceled then source.Cancel(); source.Dispose()
                        if throwDelete then failwith "delete"
                        true)
                    (fun () ->
                        adds <- adds + 1
                        if throwAdd && adds <= failCount then failwith "add"
                        adds > failCount)
    result, deletes, adds, token.IsCancellationRequested
check "success" (true, 1, 1, false) (exercise 0 false false false true)
check "retry addition only" (true, 1, 3, false) (exercise 2 false false false true)
check "bounded failure" (false, 1, 3, false) (exercise 5 false false false true)
check "cancellation still restores" (true, 1, 3, true) (exercise 2 true false false true)
check "add exceptions retry" (true, 1, 3, false) (exercise 2 false false true true)
check "delete exception still restores" (false, 1, 1, false) (exercise 0 false true false true)
check "changed identity stops retries" (false, 1, 1, false) (exercise 2 false false false false)

check "blocked budget remains exhausted" 6 (positionReadyAttempts (Some false) false 6)
check "ready transition refills" 0 (positionReadyAttempts (Some false) true 6)
check "continuously ready does not refill" 6 (positionReadyAttempts (Some true) true 6)
check "first observation does not refill inherited budget" 6 (positionReadyAttempts None true 6)
let mutable budget = positionReadyAttempts (Some false) true 6
for attempt in 0 .. positionRetryLimit do
    check "recovered attempt allowed" true (positionButtonCanAttempt false budget)
    budget <- positionReadyAttempts (Some true) true (budget + 1)
check "recovered failures stop again" false (positionButtonCanAttempt false budget)
for position in [false; true] do
    check "ordinary registration unchanged" OrderRebuild (orderRebuildState position false false true false)
check "user pin restored" OrderRestorePin (orderRebuildState true false true false true)
check "unsupported pin preserved" OrderPreserve (orderRebuildState true false true false false)
check "owned pin untouched" OrderPending (orderRebuildState true true true false false)
check "app pin untouched" OrderPending (orderRebuildState true false false false false)
check "active pin behavior unchanged" OrderPending (orderRebuildState false false true false false)
let restore successAt safe throws =
    let mutable calls = 0
    let result = restoreOrderPin (fun () -> safe)
                    (fun () -> calls <- calls + 1; if throws then failwith "apply" else true)
                    (fun () -> calls >= successAt)
    result, calls
check "pin restored immediately" (true, 1) (restore 1 true false)
check "pin restored on second try" (true, 2) (restore 2 true false)
check "pin failure bounded" (false, 2) (restore 3 true false)
check "pin exception still verified" (true, 2) (restore 2 true true)
check "reused window not pinned" (false, 0) (restore 1 false false)
// Removing any preserved pin leaves the same relative order for ordinary windows.
for preserved in [[1]; [2]; [3]; [1; 2; 3]] do
    let eligible = [1; 2; 3] |> List.filter (fun h -> not (List.contains h preserved))
    let requests = match eligible with [] -> [] | _ :: rest -> registrationPeers true rest
    let final = requests |> List.fold (fun state h -> (state |> List.filter ((<>) h)) @ [h]) [3; 2; 1]
    check "preserved pins never registered" false (requests |> List.exists (fun h -> List.contains h preserved))
    check "remaining peers in relative order" eligible (final |> List.filter (fun h -> not (List.contains h preserved)))

check "readiness survives reorder" (Some false) (positionPreviousReady [(Set.ofList [1; 2; 3], false)] (Set.ofList [3; 1; 2]))
check "blocked member removal recovers" 0 (positionReadyAttempts (positionPreviousReady [(Set.ofList [1; 2; 3], false)] (Set.ofList [1; 2])) true 6)
check "unrelated button cannot refill" None (positionPreviousReady [(Set.ofList [1; 2], false)] (Set.ofList [3; 4]))
check "merge retains blocked evidence" (Some false) (positionPreviousReady [Set.singleton 1, true; Set.singleton 2, false] (Set.ofList [1; 2]))

// Reading a retained pin must avoid PinView, including a no-op registration.
check "retained pin needs no apply" (true, 0) (restore 0 true false)
let mutable owner = 10u
let mutable generation = 7
let mutable started = Some 100L
let mutable pinCalls = 0
let sameIdentity () = orderPinIdentity 10u (Some 100L) 7 true owner started generation
let restoreAfterRead change =
    pinCalls <- 0
    owner <- 10u; started <- Some 100L; generation <- 7
    let result = restoreOrderPin sameIdentity (fun () -> pinCalls <- pinCalls + 1; true)
                    (fun () -> change (); false)
    result, pinCalls
check "owner changes after read before apply" (false, 0) (restoreAfterRead (fun () -> owner <- 11u))
check "same process reused handle" (false, 0) (restoreAfterRead (fun () -> generation <- 8))
check "process reused pid" (false, 0) (restoreAfterRead (fun () -> started <- Some 101L))
check "unknown start is never identity" false (orderPinIdentity 10u None 7 true 10u None 7)
check "closed window is never identity" false (orderPinIdentity 10u (Some 100L) 7 false 10u (Some 100L) 7)

// A failed immediate pass remains an obligation after the order request ends.
let mutable outstanding = true
let mutable pinPasses = 1
let mutable lastPinPass = 0
let retryPin final now succeeds =
    if outstanding && orderPinDue final now lastPinPass pinPasses then
        outstanding <- orderPinStatus succeeds (pinPasses + 1) = PinPending
        pinPasses <- pinPasses + 1
        lastPinPass <- now
retryPin false 999 false
check "failed restoration waits" (true, 1) (outstanding, pinPasses)
retryPin false 1000 false
check "retry independent of canceled order" (true, 2) (outstanding, pinPasses)
for now in [3000; 7000; 11000; 15000; 19000; 23000] do retryPin false now false
check "automatic recovery expires" (false, 6) (outstanding, pinPasses)
retryPin true 23001 true
check "shutdown cannot revive expired obligation" (false, 6) (outstanding, pinPasses)
check "tick wrap pin retry" true (orderPinDue false (System.Int32.MinValue + 999) System.Int32.MaxValue 1)

// Exercise the same transition and notification functions used by the planner.
for partial in 0 .. positionRetryLimit do
    check "partial budget does not spend refill" (partial, 0) (positionRecoveryAttempts true 0 partial)
let mutable spent = 0
let mutable failures = 6
let mutable previous = Some false
for notification in 1 .. 5 do
    let changed = positionRecoveryReady previous false false true
    let next, allowance = positionRecoveryAttempts changed spent failures
    check "blocked notification retains recovery allowance" (failures, 0) (next, allowance)
    check "desktop notification still permits one attempt" true (positionButtonCanAttempt (positionButtonNotified true Set.empty [1; 2]) next)
    failures <- next + 1
    spent <- allowance
let recovered, allowance = positionRecoveryAttempts (positionRecoveryReady previous true false false) spent failures
check "unblocked movement recovers after notifications" (0, 1) (recovered, allowance)
check "id applied permits exhausted attempt" true (positionButtonCanAttempt (positionButtonNotified false (Set.singleton 1) [1; 2]) 20)
check "no notification stops exhausted attempts" false (positionButtonCanAttempt false 20)
check "settling cannot refill" false (positionRecoveryReady (Some false) true true false)
check "desktop or id notification does not refill on return" false (positionRecoveryReady (Some false) true false true)
check "continuously ready cannot refill" false (positionRecoveryReady (Some true) true false false)
for cycle in 1 .. 100 do
    let _, allowance = positionRecoveryAttempts true spent 6
    spent <- allowance
check "failure cycles have finite allowance" 2 spent
spent <- positionRecoveryRefills true spent
check "success restores allowance" (0, 1) (positionRecoveryAttempts true spent 6)
check "failure retains allowance" 2 (positionRecoveryRefills false 2)
check "resolved unknown keeps develop behavior" 0 (positionResolvedAttempts true true 6)

// A window property outlives the process; the worker adopts its cookie at startup.
let mutable marker = 7
let mutable pending = false
let mutable pinned = false
let mutable applications = 0
let restart () =
    if marker <> 0 then
        pending <- true
        let restored = restoreOrderPin
                            (fun () -> orderPinIdentity 10u (Some 100L) 7 true 10u (Some 100L) marker)
                            (fun () -> applications <- applications + 1; pinned <- true; true)
                            (fun () -> pinned)
        if orderPinStatus restored 1 <> PinPending then pending <- false; marker <- 0
restart ()
check "startup restores marked unpinned window and removes marker" (true, false, 0, 1) (pinned, pending, marker, applications)
restart ()
check "later startup has no obligation" 1 applications
marker <- 7
restart ()
check "startup already pinned clears without apply" (0, 1) (marker, applications)
let observePending attempts =
    if orderPinStatus pinned attempts <> PinPending then pending <- false; marker <- 0
marker <- 7; pending <- true; pinned <- true
observePending 3
check "user restored pending pin clears obligation and marker" (false, 0) (pending, marker)
pinned <- false
restart ()
check "manual unpin after observed restoration is retained" (false, 1) (pinned, applications)
marker <- 7; pending <- true
observePending 6
restart ()
check "expiry clears marker and prevents later startup repin" (false, false, 0, 1) (pinned, pending, marker, applications)
check "last failure removes pending and marker" PinExpired (orderPinStatus false 6)
check "shutdown does not restore after expiry and manual unpin" false (orderPinDue true 20000 0 6)
check "shutdown expedites live obligation" true (orderPinDue true 1 0 1)
check "off without journal or marks needs no worker" false (orderPinStartupRecovery false false)
check "journal still starts recovery" true (orderPinStartupRecovery true false)
check "marks without journal start recovery" true (orderPinStartupRecovery false true)
for age, expected in [0L, true; 599L, true; 600L, true; 601L, false; 86400L, false; -1L, false] do
    check "UTC recovery age boundary" expected (orderPinRecoverable 100000L (100000L - age))
check "legacy or invalidated timestamp cannot restore" false (orderPinRecoverable 100000L 0L)
check "negative timestamp cannot restore" false (orderPinRecoverable 100000L -1L)
// No observation runs while stopped; an old mark must not undo a manual unpin.
let startup now markedAt =
    let mutable calls = 0
    if orderPinRecoverable now markedAt then
        restoreOrderPin (fun () -> true) (fun () -> calls <- calls + 1; true) (fun () -> calls > 0) |> ignore
    calls
check "stopped manual pin then unpin after deadline is preserved" 0 (startup 100000L 99399L)
check "recent interrupted registration is restored" 1 (startup 100000L 99400L)
// Failed RemoveProp leaves only cleanup work; invalidation survives a restart.
let mutable cleanupMark = true
let mutable cleanupTime = 99999L
let mutable removes = 0
let cleanup fail = clearOrderPinMarker (fun () -> cleanupMark)
                        (fun () -> cleanupTime <- 0L)
                        (fun () -> removes <- removes + 1; if not fail then cleanupMark <- false)
check "failed deletion stays in cleanup" false (cleanup true)
check "failed deletion has bounded immediate retry" 2 removes
check "leftover invalidated mark cannot repin at restart" 0 (startup 100000L cleanupTime)
check "cleanup retry completes without pinning" true (cleanup false)
check "removed marker confirmed" false cleanupMark
printfn "Taskbar order policy and recovery tests passed."

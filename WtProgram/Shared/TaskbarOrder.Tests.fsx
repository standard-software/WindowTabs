#load "TaskbarOrderPolicy.fs"
#load "TaskbarAppIdPolicy.fs"
open Bemo.TaskbarOrderPolicy

let check name expected actual = if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
check "legacy true" "active" (loadMode None (Some true))
check "legacy false" "position" (loadMode None (Some false))
check "legacy absent" "position" (loadMode None None)
for mode in ["none"; "active"; "position"] do
    check "new key wins" mode (loadMode (Some mode) (Some true))
check "invalid new key wins" "none" (loadMode (Some "invalid") (Some true))
let ordered = tabOrder [30, 2; 10, 0; 40, 3; 21, 1; 11, 0; 20, 1; 31, 2; 41, 3]
check "top left right bottom, stable within bands" [10; 11; 21; 20; 30; 31; 40; 41] ordered
check "center x before y" [3; 2; 1; 4]
    (groupOrder [1, 0L, 100L, 20L, 20L; 2, 0L, 0L, 20L, 20L; 3, -100L, 500L, 20L, 20L; 4, 0L, -100L, 40L, 20L])
check "half pixel centers" [2; 1] (groupOrder [1, 0L, 0L, 3L, 1L; 2, 0L, 50L, 2L, 1L])
check "legacy rebuild sequence" [2; 3; 2] (registrationPeers false [2; 3])
check "position rebuild sequence" [2; 2; 3] (registrationPeers true [2; 3])
// Model the shell assumption, including the documented first-call no-op.
for initial in [[1; 2; 3; 4]; [4; 3; 2; 1]; [2; 1; 4; 3]] do
    for skipFirst in [false; true] do
        let requests = registrationPeers true [2; 3; 4]
        let requests = if skipFirst then List.tail requests else requests
        let result = requests |> List.fold (fun state id -> (state |> List.filter ((<>) id)) @ [id]) initial
        check "final complete order under shell assumption" [1; 2; 3; 4] result

// Notification decisions use synthetic values, independently of any CellScope.
check "unchanged order does not notify" false (orderChanged [1; 2; 3] [1; 2; 3])
check "reorder notifies without activation" true (orderChanged [1; 2; 3] [2; 1; 3])
check "first join notifies" true (orderChanged [] [1])
check "join notifies" true (orderChanged [1; 2] [1; 3; 2])
check "leave notifies" true (orderChanged [1; 2; 3] [1; 3])
check "last leave notifies" true (orderChanged [1] [])
check "restored order notifies" true (orderChanged [3; 1; 2] [1; 2; 3])
check "pin normalization notifies" true (orderChanged [1; 2; 3] [3; 1; 2])

// Synthetic order identities; no shell or window access is needed.
let requested = [1; 2; 3]
check "skip schedules first retry" (Some 1000) (positionRetry false false 0)
check "retry backoff" [Some 1000; Some 2000; Some 4000; Some 4000; Some 4000; None]
    ([0 .. positionRetryLimit] |> List.map (positionRetry false false))
check "success stops retries" None (positionRetry true false 0)
check "cancellation stops retries" None (positionRetry false true 0)
check "exhaustion stays stopped" None (positionRetry false false (positionRetryLimit + 1))
// Model failures followed by readiness: no activation event is involved.
let mutable retries = 0
for succeeded in [false; false; true] do
    match positionRetry succeeded false retries with
    | Some _ -> retries <- retries + 1
    | None -> check "ready result stops retry chain" true succeeded
check "only failed results consume retries" 2 retries

// Partial readiness must not turn a subset into a completed request.
check "same button ready" Eligible (positionPeer (Some true) true)
check "same button not ready" Pending (positionPeer (Some true) false)
check "unknown button remains pending" Pending (positionPeer None true)
check "known other button is excluded even when not ready" Excluded (positionPeer (Some false) false)
let partial = positionPeers [2, Eligible; 3, Pending; 4, Excluded]
check "partial readiness has no complete plan" None partial
check "partial readiness schedules retry" (Some 1000) (positionRetry partial.IsSome false 0)
let prepared = positionPeers [2, Eligible; 3, Eligible; 4, Excluded]
check "ready peers retain requested order" (Some [2; 3]) prepared
check "completed ready plan stops retries" None (positionRetry prepared.IsSome false 1)
let excludedOnly = positionPeers [2, Excluded; 3, Excluded]
check "excluded only completes without registrations" (Some []) excludedOnly
check "excluded only stops retries" None (positionRetry excludedOnly.IsSome false 0)
check "newly eligible peer invalidates prepared subset" false (prepared = Some [2])
check "lost readiness invalidates completion" false (partial = prepared)
// Synthetic button identities; preserve tab order rather than numeric order.
let buttonOf memberId =
    match memberId with
    | 1 | 4 -> 1
    | 2 | 5 | 7 -> 2
    | _ -> memberId
let relation left right = Some(buttonOf left = buttonOf right)
let buttons = positionButtons relation [3; 5; 4; 2; 1; 7]
check "button order follows first tab occurrence" [[3]; [5; 2; 7]; [4; 1]] (buttons |> List.map (fun b -> b.members))
check "known buttons are certain" true (buttons |> List.forall (fun b -> b.certain))
check "single member button needs no registration" [[5; 2; 7]; [4; 1]] (pendingPositionButtons [] buttons |> List.map (fun b -> b.members))
check "unfinished buttons keep request incomplete" false (positionButtonsComplete [] buttons)
// The earlier button is unready, but the later button has completed its pass.
let partialButtons = [[4; 1]]
check "retry only the unready button" [[5; 2; 7]] (pendingPositionButtons partialButtons buttons |> List.map (fun b -> b.members))
check "partial button success is not group success" false (positionButtonsComplete partialButtons buttons)
check "all buttons done completes group" true (positionButtonsComplete [[5; 2; 7]; [4; 1]] buttons)
check "completed buttons are not repeated" [] (pendingPositionButtons [[5; 2; 7]; [4; 1]] buttons)
check "singletons alone complete without work" true (positionButtonsComplete [] (positionButtons relation [3; 6]))
let unknownRelation left right =
    if (left = 1 && right = 4) || (left = 4 && right = 1) then None else relation left right
let uncertainButtons = positionButtons unknownRelation [1; 2; 4; 5]
check "unknown identity does not hide missing peers" false (positionButtonsComplete [[2; 5]] uncertainButtons)
check "known unrelated button can still proceed" [[2; 5]] (pendingPositionButtons [] uncertainButtons |> List.map (fun b -> b.members))
check "changed button membership invalidates old completion" [[5; 2]] (pendingPositionButtons [[5; 2; 7]] (positionButtons relation [5; 2]) |> List.map (fun b -> b.members))
check "changed within-button order needs a new pass" [[2; 5; 7]] (pendingPositionButtons [[5; 2; 7]] (positionButtons relation [2; 5; 7]) |> List.map (fun b -> b.members))

let ownedId = Bemo.TaskbarAppIdPolicy.prefix + "id-1"
let idPending = Bemo.TaskbarAppIdPolicy.orderIdPending
check "our ID with unassigned member is pending" true (idPending ownedId false false false)
check "declined member stays separate" false (idPending ownedId true false false)
check "stuck member stays separate" false (idPending ownedId false true false)
check "given member stays separate" false (idPending ownedId false false true)
check "application ID stays separate" false (idPending "id-1" false false false)
check "owned ID prefix is case sensitive" false (idPending (ownedId.ToLowerInvariant()) false false false)

#if DEBUG
// Synthetic handles only. Diagnostics must survive an unavailable destination.
let tracePath = System.IO.Path.GetTempFileName()
let traceVariable = "WINDOWTABS_DEBUG_TASKBARORDER_LOG"
let previousTracePath = System.Environment.GetEnvironmentVariable(traceVariable)
try
    System.Environment.SetEnvironmentVariable(traceVariable, tracePath)
    Bemo.TaskbarOrderTrace.write (nativeint 1) "test-first" "count=2 order=2,3"
    Bemo.TaskbarOrderTrace.write (nativeint 1) "test-second" "count=2 order=3,2"
    let readLines () =
        try
            use stream = new System.IO.FileStream(tracePath, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite ||| System.IO.FileShare.Delete)
            use reader = new System.IO.StreamReader(stream)
            reader.ReadToEnd().Split([| '\r'; '\n' |], System.StringSplitOptions.RemoveEmptyEntries)
        with _ -> [||]
    let timer = System.Diagnostics.Stopwatch.StartNew()
    while (readLines ()).Length < 2 && timer.ElapsedMilliseconds < 5000L do
        System.Threading.Thread.Sleep(10)
    let lines = readLines ()
    check "queued trace count" 2 lines.Length
    check "trace sequence" true (lines.[0].StartsWith("[TaskbarOrder] seq=1 elapsedMs="))
    check "trace group and first event" true (lines.[0].Contains("group=1 event=test-first count=2 order=2,3"))
    check "trace FIFO" true (lines.[1].Contains("seq=2 ") && lines.[1].Contains("event=test-second"))
    let timestamp = System.Text.RegularExpressions.Regex.Match(lines.[0], @"time=(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) ")
    let mutable parsedTime = System.DateTime.MinValue
    check "local wall clock format" true (timestamp.Success && System.DateTime.TryParseExact(timestamp.Groups.[1].Value, "yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, &parsedTime))
    // A directory cannot be appended as a file; subsequent writes must still work.
    System.Environment.SetEnvironmentVariable(traceVariable, System.IO.Path.GetDirectoryName(tracePath))
    Bemo.TaskbarOrderTrace.write (nativeint 1) "test-unavailable" "count=0"
    System.Environment.SetEnvironmentVariable(traceVariable, tracePath)
    Bemo.TaskbarOrderTrace.write (nativeint 1) "test-recovered" "count=0"
    timer.Restart()
    while not (readLines () |> Array.exists (fun line -> line.Contains("event=test-recovered"))) && timer.ElapsedMilliseconds < 5000L do
        System.Threading.Thread.Sleep(10)
    check "trace writer survives IO failure" true (readLines () |> Array.exists (fun line -> line.Contains("event=test-recovered")))
    let oversize () =
        let mutable resized = false
        timer.Restart()
        while not resized && timer.ElapsedMilliseconds < 5000L do
            try
                use stream = new System.IO.FileStream(tracePath, System.IO.FileMode.Open, System.IO.FileAccess.Write, System.IO.FileShare.ReadWrite)
                stream.SetLength(5L * 1024L * 1024L + 1L)
                resized <- true
            with :? System.IO.IOException -> System.Threading.Thread.Sleep(10)
        check "oversize fixture ready" true resized
    let waitFor (event: string) =
        let written () =
            let file = System.IO.FileInfo(tracePath)
            file.Exists && file.Length < 5L * 1024L * 1024L &&
                (readLines () |> Array.exists (fun line -> line.Contains(event)))
        timer.Restart()
        while not (written ()) && timer.ElapsedMilliseconds < 5000L do
            System.Threading.Thread.Sleep(10)
        check "rotated writer continues" true (written ())
    oversize ()
    Bemo.TaskbarOrderTrace.write (nativeint 1) "test-rotate-first" "count=0"
    waitFor "event=test-rotate-first"
    check "oversized file moves to backup" true ((System.IO.FileInfo(tracePath + ".1")).Length > 5L * 1024L * 1024L)
    check "new file contains only fresh records" 1 (readLines ()).Length
    oversize ()
    Bemo.TaskbarOrderTrace.write (nativeint 1) "test-rotate-second" "count=0"
    waitFor "event=test-rotate-second"
    check "backup advances on next rotation" true (System.IO.File.ReadAllText(tracePath + ".1").Contains("event=test-rotate-first"))

finally
    System.Environment.SetEnvironmentVariable(traceVariable, previousTracePath)
    System.IO.File.Delete(tracePath)
    System.IO.File.Delete(tracePath + ".1")
#endif

// Entire desktop plans use synthetic handles and virtual-screen geometry.
let spatial = positionOrder [
    3, 0L, 0L, 20L, 20L, [30; 31]
    2, -200L, 100L, 20L, 20L, [21; 20]
    1, 0L, 0L, 20L, 20L, [11; 10]]
check "cross-group center and identity ordering" [21; 20; 11; 10; 30; 31] spatial
let crossButtons = positionButtons (fun a b -> Some(a % 2 = b % 2)) spatial
check "button order crosses groups" [[21; 11; 31]; [20; 10; 30]] (crossButtons |> List.map (fun b -> b.members))
check "unchanged button retained" [[20; 10; 30]]
    (pendingPositionButtons [[21; 11; 31]] crossButtons |> List.map (fun b -> b.members))
check "unknown buttons untouched" [] (pendingPositionButtons [] (positionButtons (fun _ _ -> None) spatial))
check "shared pinned handle occurs once" [1; 2; 3]
    (positionOrder [2, 0L, 0L, 1L, 1L, [1; 3]; 1, -1L, 0L, 1L, 1L, [1; 2]])
check "group tie independent of input" [1; 2] (groupOrder [2, 0L, 0L, 2L, 2L; 1, 0L, 0L, 2L, 2L])

check "button initial plus five retries" [true; true; true; true; true; true; false]
    ([0 .. 6] |> List.map (positionButtonCanAttempt false))
check "notification permits exhausted button once" true (positionButtonCanAttempt true 6)
check "notification does not refill budget" false (positionButtonCanAttempt false 7)
check "another button retains initial attempt" true (positionButtonCanAttempt false 0)
check "exhausted notification has no retry chain" None (positionRetry false false 6)

let isolated = positionButtons (fun a b -> if a = 99 || b = 99 then None else Some(a % 2 = b % 2)) [1; 99; 2; 3; 4]
check "one unknown leaves other buttons pending" [[1; 3]; [2; 4]]
    (pendingPositionButtons [] isolated |> List.map (fun b -> b.members))
check "unknown window remains independent" [{ members = [99]; certain = false }]
    (isolated |> List.filter (fun b -> not b.certain))
let notifiedB = Set.ofList [2; 4]
check "exhausted A ignores B notification" false
    (positionButtonCanAttempt (positionButtonNotified false notifiedB [1; 3]) 6)
check "exhausted B accepts own notification" true
    (positionButtonCanAttempt (positionButtonNotified false notifiedB [2; 4]) 6)
check "desktop return permits exhausted A" true
    (positionButtonCanAttempt (positionButtonNotified true Set.empty [1; 3]) 6)
check "unrelated order preserves running button" true (positionButtonUnchanged relation [2; 5; 4; 1] [4; 1])
check "changed order stops running button" false (positionButtonUnchanged relation [2; 5; 1; 4] [4; 1])
check "changed membership stops running button" false (positionButtonUnchanged relation [2; 5; 1] [4; 1])

check "uncertain budget resets on resolution" 0 (positionResolvedAttempts true true 9)
check "certain exhausted budget is retained" 6 (positionResolvedAttempts false true 6)
check "uncertain polling remains bounded" 6 (positionResolvedAttempts true false 6)

// Movement after the first registration stops without completing or spending budget.
let completedBeforeMove = [[2; 4]]
let attemptsBeforeMove = 3
let interruptedAfterFirstRegistration = positionInterrupted true [0L; 0L; 0L] [1L; 0L; 0L]
let completedAfterMove =
    if not interruptedAfterFirstRegistration then [1; 3; 5] :: completedBeforeMove else completedBeforeMove
let attemptsAfterMove =
    attemptsBeforeMove + (if positionCountFailure false interruptedAfterFirstRegistration false then 1 else 0)
check "movement retains unrelated completion" completedBeforeMove completedAfterMove
check "movement does not complete partial button" [[1; 3; 5]]
    (pendingPositionButtons completedAfterMove (positionButtons (fun a b -> Some(a % 2 = b % 2)) [1; 2; 3; 4; 5]) |> List.map (fun b -> b.members))
check "move ending before continuation still interrupts old work" true (positionInterrupted false [0L; 0L] [1L; 0L])
check "unrelated move leaves continuation intact" false (positionInterrupted false [0L; 0L] [0L; 0L])
check "movement retains retry budget" attemptsBeforeMove attemptsAfterMove
check "desktop cancellation does not count failure" false (positionCountFailure true false false)
check "old collection cannot submit after desktop switch" false (positionCollectionCurrent true 7L 8L 0)
check "new desktop collection can submit" true (positionCollectionCurrent true 8L 8L 0)
check "movement polling has a fixed bound" [true; true; true; true; true; false; false]
    ([0 .. 6] |> List.map positionMovingRetry)

// B joins A without a notification while A is only partly registered.
let originalPartition = positionButtons (fun a b -> Some(a % 2 = b % 2)) [1; 2; 3; 4; 5]
let mergedPartition = positionButtons (fun _ _ -> Some true) [1; 2; 3; 4; 5]
let continuationValid = positionPlanUnchanged false originalPartition mergedPartition
let completedAfterMerge = if continuationValid then [[1; 3; 5]] else []
check "unprocessed merge stops continuation" false continuationValid
check "partial A is not completed after merge" [] completedAfterMerge
check "merged plan retries whole button" [[1; 2; 3; 4; 5]]
    (pendingPositionButtons completedAfterMerge mergedPartition |> List.map (fun b -> b.members))
check "unnotified merge schedules retry" (Some 1000) (positionRetry continuationValid false 0)
check "changed identity alone stops continuation" false (positionPlanUnchanged false originalPartition originalPartition)
check "changed relation alone stops next button" false (positionPlanUnchanged true originalPartition mergedPartition)
check "merge inherits spent attempts" 4 (positionInheritedAttempts [([1; 3; 5], 4); ([2; 4], 2)] [1; 2; 3; 4; 5])
check "split inherits spent attempts" 4 (positionInheritedAttempts [([1; 2; 3; 4; 5], 4)] [2; 4])
check "unrelated button retains budget" 0 (positionInheritedAttempts [([1; 3; 5], 6)] [2; 4])
check "invalid plan retry is bounded" None (positionRetry false false positionRetryLimit)
check "stable plan continues" true (positionPlanUnchanged true originalPartition originalPartition)

printfn "Taskbar order tests passed."

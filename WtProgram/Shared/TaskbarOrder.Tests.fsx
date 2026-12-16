#load "TaskbarOrderPolicy.fs"
#load "TaskbarAppIdPolicy.fs"
open Bemo.TaskbarOrderPolicy

let check name expected actual = if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
check "legacy true" "active" (loadMode None (Some true))
check "legacy false" "none" (loadMode None (Some false))
check "legacy absent" "none" (loadMode None None)
for mode in ["none"; "active"; "position"] do
    check "new key wins" mode (loadMode (Some mode) (Some true))
check "invalid new key wins" "none" (loadMode (Some "invalid") (Some true))
let ordered = tabOrder [30, 2; 10, 0; 40, 3; 21, 1; 11, 0; 20, 1; 31, 2; 41, 3]
check "top left right bottom, stable within bands" [10; 11; 21; 20; 30; 31; 40; 41] ordered
check "center x before y" [3; 2; 1; 4]
    (groupOrder [1, 0L, 100L, 20L, 20L; 2, 0L, 0L, 20L, 20L; 3, -100L, 500L, 20L, 20L; 4, 0L, -100L, 40L, 20L])
check "half pixel centers" [2; 1] (groupOrder [1, 0L, 0L, 3L, 1L; 2, 0L, 50L, 2L, 1L])
check "wait for quiet" (Wait 1) (decidePosition 2000 100L 2099L ordered None)
check "execute after quiet" Execute (decidePosition 2000 100L 2100L ordered None)
check "unchanged sequence" Ignore (decidePosition 2000 100L 2100L ordered (Some ordered))
check "same members different order" Execute (decidePosition 2000 100L 2100L [2; 1] (Some [1; 2]))
check "member added" Execute (decidePosition 2000 100L 2100L [1; 2; 3] (Some [1; 2]))
check "member removed" Execute (decidePosition 2000 100L 2100L [1; 2] (Some [1; 2; 3]))
check "empty" Ignore (decidePosition 2000 0L 2100L [] None)
check "singleton" Ignore (decidePosition 2000 0L 2100L [1] None)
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
for force in [false; true] do
    check "same unfinished order accepted" true (positionRequest force requested (Some requested) None false 0)
    check "completed order stays quiet" false (positionRequest force requested (Some requested) (Some requested) false 0)
    check "pending order not duplicated" false (positionRequest force requested (Some requested) None true 0)
    check "exhausted order not restarted" false (positionRequest force requested (Some requested) None false positionRetryLimit)
check "different order replaces pending work" true (positionRequest false [3; 2; 1] (Some requested) None true 1)
check "different order gets a new budget" true (positionRequest false [3; 2; 1] (Some requested) None false positionRetryLimit)
check "membership change gets a new request" true (positionRequest true [1; 2] (Some requested) None false positionRetryLimit)
check "older completion is unfinished" true (positionRequest false requested (Some requested) (Some [3; 2; 1]) false 0)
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
for retries in [0; 2; positionRetryLimit] do
    check "desktop return retains budget" retries (positionRetryCount requested (Some requested) retries)
    check "changed order renews budget" 0 (positionRetryCount [3; 2; 1] (Some requested) retries)
    check "changed membership renews budget" 0 (positionRetryCount [1; 2] (Some requested) retries)
check "exhausted return allows one attempt" true (positionReturnRequest requested (Some requested) None false positionRetryLimit)
check "return attempt does not schedule another retry" None (positionRetry false false (positionRetryCount requested (Some requested) positionRetryLimit))
check "return never duplicates pending work" false (positionReturnRequest requested (Some requested) None true positionRetryLimit)
check "completed return stays quiet" false (positionReturnRequest requested (Some requested) (Some requested) false positionRetryLimit)
check "unused return budget uses normal requests" false (positionReturnRequest requested (Some requested) None false 2)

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

// ID reapplication invalidates proof even when the order and ID values match.
let completedBeforeNotification = [[5; 2; 7]; [4; 1]]
let afterIdNotification = positionProgressAfterNotification "id-applied" completedBeforeNotification |> Option.defaultValue []
check "ID notification drops completed button proofs" [] afterIdNotification
check "ID notification registers previously completed buttons" [[5; 2; 7]; [4; 1]]
    (pendingPositionButtons afterIdNotification buttons |> List.map (fun b -> b.members))
check "desktop return keeps completed button proofs" (Some completedBeforeNotification)
    (positionProgressAfterNotification "desktop" completedBeforeNotification)
for retries in [0; 2; positionRetryLimit] do
    check "ID notification keeps same-order retry count" retries (positionRetryCount requested (Some requested) retries)
check "exhausted ID notification allows one attempt" true
    (positionNotificationRequest "id-applied" requested (Some requested) None false positionRetryLimit)
check "failed single attempt cannot schedule retries" None
    (positionRetry false false (positionRetryCount requested (Some requested) positionRetryLimit))
check "ordinary request cannot reopen exhausted budget" false
    (positionNotificationRequest "reorder" requested (Some requested) None false positionRetryLimit)
check "ID notification cannot duplicate pending work" false
    (positionNotificationRequest "id-applied" requested (Some requested) None true positionRetryLimit)
check "desktop single-attempt behavior is unchanged" true
    (positionNotificationRequest "desktop" requested (Some requested) None false positionRetryLimit)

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
printfn "Taskbar order tests passed."

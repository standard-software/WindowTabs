#load "TabActivationComparison.fs"
open Bemo.TabActivationComparison
let mutable checks = 0
let equal label expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual
// Symbolic targets exercise both initial activation and a pending retry.
for retry in [false; true] do
    for hung in [false; true] do
        let mutable pending = retry
        let mutable selected = 1
        let calls = ResizeArray<string>()
        let isHung target =
            equal "guard checks requested target" 2 target
            hung
        let cancel () = pending <- false; calls.Add("cancel")
        if allowResponsiveActivation isHung cancel 2 then
            calls.Add("placement")
            calls.Add("activate")
            calls.Add("raise")
            selected <- 2
        equal "hung target only cancels" (if hung then ["cancel"] else ["placement"; "activate"; "raise"]) (List.ofSeq calls)
        equal "hung target cancels pending retry" (retry && not hung) pending
        equal "hung target preserves selection" (if hung then 1 else 2) selected

// Navigation skips unresponsive targets in either direction and wraps once.
equal "forward skips consecutive hung tabs" (Some 3) (responsiveIndex 5 1 true (fun i -> i = 0 || i = 3))
equal "backward skips consecutive hung tabs" (Some 1) (responsiveIndex 5 3 false (fun i -> i = 1 || i = 4))
equal "forward wraps past hung tabs" (Some 1) (responsiveIndex 5 4 true ((=) 1))
equal "backward wraps past hung tabs" (Some 3) (responsiveIndex 5 0 false ((=) 3))
equal "responsive candidate unchanged" (Some 2) (responsiveIndex 5 2 true (fun _ -> true))
equal "all hung does nothing" None (responsiveIndex 5 1 true (fun _ -> false))
equal "all hung backwards does nothing" None (responsiveIndex 5 1 false (fun _ -> false))
equal "empty navigation does not query" None (responsiveIndex 0 0 true (fun _ -> failwith "unexpected query"))
let visited = ResizeArray<int>()
responsiveIndex 5 2 false (fun i -> visited.Add(i); false) |> ignore
equal "each target queried once" [2;1;0;4;3] (List.ofSeq visited)
let mutable selected = [1; 2]
if allowResponsiveActivation (fun _ -> true) ignore 3 then selected <- []
equal "hung click preserves multiple selection" [1; 2] selected
if allowResponsiveActivation (fun _ -> false) ignore 3 then selected <- []
equal "responsive click clears multiple selection" [] selected

equal "eligible click" true (eligible true false 1 2 true true true)
for user, drag, target, previous, memberTarget, memberPrevious, sameThread in
    [false,false,1,2,true,true,true; true,true,1,2,true,true,true;
     true,false,1,1,true,true,true; true,false,1,2,false,true,true;
     true,false,1,2,true,false,true; true,false,1,2,true,true,false] do
    equal "ineligible click" false (eligible user drag target previous memberTarget memberPrevious sameThread)
equal "responsive foreign thread" true (canAttach false 1 2)
for hung, caller, target in [true,1,2; false,1,1; false,0,2; false,1,0] do
    equal "unsafe attachment falls back" false (canAttach hung caller target)
let events = ResizeArray<string>()
let attach result () = events.Add("attach"); result
let detach () = events.Add("detach")
let activate () = events.Add("activate")
equal "attach failure falls back" false (tryAttached (attach false) detach activate)
equal "failed attach has no activation or detach" ["attach"] (List.ofSeq events)
events.Clear()
equal "successful attachment" true (tryAttached (attach true) detach activate)
equal "detach follows activation" ["attach";"activate";"detach"] (List.ofSeq events)
events.Clear()
let mutable threw = false
try tryAttached (attach true) detach (fun () -> activate(); failwith "activation") |> ignore
with _ -> threw <- true
equal "exception propagated" true threw
equal "exception still detaches" ["attach";"activate";"detach"] (List.ofSeq events)
equal "current result accepted" true (acceptResult false 1L 1L)
equal "expired result discarded" false (acceptResult true 1L 1L)
equal "superseded result discarded" false (acceptResult false 1L 2L)
equal "only success skips fallback" true (useAttachedResult Ok)
for result in [Timeout; Busy; Fallback; Failed] do
    equal "unsuccessful result uses fallback" false (useAttachedResult result)
equal "fresh click eligible" true (eligibleNow true false false true true 1 2 true true 3 3)
for click, drag, preview, valid, generation, target, previous, memberTarget, memberPrevious, tid, pid in
    [false,false,false,true,true,1,2,true,true,3,3;
     true,true,false,true,true,1,2,true,true,3,3;
     true,false,true,true,true,1,2,true,true,3,3;
     true,false,false,false,true,1,2,true,true,3,3;
     true,false,false,true,false,1,2,true,true,3,3;
     true,false,false,true,true,1,1,true,true,3,3;
     true,false,false,true,true,1,2,false,true,3,3;
     true,false,false,true,true,1,2,true,false,3,3;
     true,false,false,true,true,1,2,true,true,0,0;
     true,false,false,true,true,1,2,true,true,3,4] do
    equal "changed state rejected" false
        (eligibleNow click drag preview valid generation target previous memberTarget memberPrevious tid pid)

// No native calls: hold a worker operation until its caller has timed out.
let worker = Worker()
let entered = new System.Threading.ManualResetEventSlim(false)
let release = new System.Threading.ManualResetEventSlim(false)
let returned = new System.Threading.ManualResetEventSlim(false)
let mutable lateValid = true
let timed = worker.TryRun(1L, (fun () -> 1L), fun valid ->
    entered.Set()
    release.Wait()
    lateValid <- valid()
    returned.Set()
    Ok)
equal "bounded worker wait" Timeout timed
equal "worker entered" true (entered.Wait(2000))
equal "occupied worker rejects request" Busy (worker.TryRun(2L, (fun () -> 2L), fun _ -> failwith "must not run"))
release.Set()
equal "blocked operation returned" true (returned.Wait(2000))
equal "late activation is invalid" false lateValid
let mutable next = Busy
let deadline = System.Diagnostics.Stopwatch.StartNew()
while next = Busy && deadline.ElapsedMilliseconds < 2000L do
    next <- worker.TryRun(2L, (fun () -> 2L), fun _ -> Failed)
    if next = Busy then System.Threading.Thread.Yield() |> ignore
equal "late success cannot replace next result" Failed next
equal "worker exception falls back" Failed (worker.TryRun(3L, (fun () -> 3L), fun _ -> failwith "activation"))
equal "worker reusable after exception" Ok (worker.TryRun(4L, (fun () -> 4L), fun _ -> Ok))
equal "stale request never activates" Superseded (worker.TryRun(4L, (fun () -> 5L), fun _ -> failwith "must not run"))
let mutable generation = 6L
equal "generation change discards completed result" Superseded
    (worker.TryRun(6L, (fun () -> System.Threading.Interlocked.Read(&generation)), fun valid ->
        System.Threading.Interlocked.Increment(&generation) |> ignore
        equal "generation change invalidates native continuation" false (valid())
        Ok))
for outcome, name in [Ok,"ok";Timeout,"timeout";Busy,"busy";Fallback,"fallback";Failed,"failed"] do
    equal "diagnostic outcome" name (attachName outcome)
let first = observe 12L true false empty
equal "first success" "method=2 firstTryMs=12 retried=0 third=0 totalMs=12" (format (Some 2) first)
let third = observe 7L false true empty
let retried = { third with retried = true } |> observe 25L true false
equal "retry and third member" "method=2 firstTryMs=-1 retried=1 third=1 totalMs=25" (format (Some 2) retried)
equal "timeout comparison" "method=- firstTryMs=-1 retried=0 third=0 totalMs=-1" (format None empty)
equal "first observation retained" first (observe 30L true false first)
equal "third flag retained" true ((observe 30L false false retried).third)
// Completed results win at the deadline, but never over a newer generation.
equal "deadline success retained" Ok (completedResult 1L 1L 150L (Some Ok))
equal "late observed completion retained" Ok (completedResult 1L 1L 151L (Some Ok))
equal "deadline without result times out" Timeout (completedResult 1L 1L 150L None)
equal "new generation overrides success" Superseded (completedResult 1L 2L 150L (Some Ok))
for outcome in [Ok; Failed; Timeout; Busy; Fallback; Superseded] do
    equal "obsolete caller cannot continue" false (canContinue 1L 2L outcome)
equal "superseded result cannot continue" false (canContinue 1L 1L Superseded)
for outcome in [Failed; Timeout; Busy; Fallback] do
    equal "current fallback can continue" true (canContinue 1L 1L outcome)

let retiringWorker = Worker()
let mutable retiredThread: System.Threading.Thread = null
equal "detach failure reported" Failed
    (retiringWorker.TryRun(1L, (fun () -> 1L), fun _ ->
        retiredThread <- System.Threading.Thread.CurrentThread
        DetachFailed))
equal "unsafe thread exits" true (retiredThread.Join(2000))
let mutable replacementThread: System.Threading.Thread = null
equal "replacement worker succeeds" Ok
    (retiringWorker.TryRun(2L, (fun () -> 2L), fun _ ->
        replacementThread <- System.Threading.Thread.CurrentThread
        Ok))
equal "unsafe thread is never reused" false (obj.ReferenceEquals(retiredThread, replacementThread))
equal "replacement is background" true replacementThread.IsBackground

// Retirement still applies when the caller already discarded the result.
let lateRetirement = Worker()
let releaseDetach = new System.Threading.ManualResetEventSlim(false)
let detachStarted = new System.Threading.ManualResetEventSlim(false)
let mutable lateThread: System.Threading.Thread = null
equal "detach operation times out" Timeout
    (lateRetirement.TryRun(1L, (fun () -> 1L), fun _ ->
        lateThread <- System.Threading.Thread.CurrentThread
        detachStarted.Set()
        releaseDetach.Wait()
        DetachFailed))
equal "detach operation started" true (detachStarted.Wait(2000))
releaseDetach.Set()
equal "late unsafe thread exits" true (lateThread.Join(2000))
equal "late retirement permits replacement" Ok
    (lateRetirement.TryRun(2L, (fun () -> 2L), fun _ ->
        equal "late retired thread is not reused" false
            (obj.ReferenceEquals(lateThread, System.Threading.Thread.CurrentThread))
        Ok))

let statusGate = obj()
let status = AttachStatus(statusGate)
equal "unpublished observation is pending" "pending" (statusName (status.Snapshot()))
let publishing = new System.Threading.ManualResetEventSlim(false)
let published = new System.Threading.ManualResetEventSlim(false)
let publisher = System.Threading.Thread(System.Threading.ThreadStart(fun () ->
    publishing.Set()
    status.Publish(Fallback)
    published.Set()))
publisher.IsBackground <- true
lock statusGate (fun () ->
    publisher.Start()
    equal "publisher started" true (publishing.Wait(2000))
    equal "publication shares observation lock" false (published.Wait(20))
    equal "pending is not fallback" None (status.Snapshot()))
equal "publication completes after unlock" true (publisher.Join(2000))
equal "published fallback is distinct" "fallback" (statusName (status.Snapshot()))
equal "superseded diagnostic" "superseded" (statusName (Some Superseded))
printfn "TabActivationComparison: %d checks passed" checks

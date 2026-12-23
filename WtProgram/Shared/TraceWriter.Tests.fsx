// TestRuntime: Manual
#load "RestoreTrace.fs"
open System
open System.Threading
open Bemo

let mutable checks = 0
let check name value =
    checks <- checks + 1
    if not value then failwith name
let inversion name create =
    let callerGate = obj()
    let rows = ResizeArray<string>()
    use held = new ManualResetEventSlim(false)
    use evaluating = new ManualResetEventSlim(false)
    use written = new ManualResetEventSlim(false)
    let log = create (fun text -> rows.Add text; if rows.Count = 4 then written.Set())
    let mutable workerFailure = None
    let run f = Thread(ThreadStart(fun () -> try f() with ex -> workerFailure <- Some ex), IsBackground=true)
    let holder = run (fun () ->
        lock callerGate (fun () ->
            held.Set()
            if not (evaluating.Wait(2000)) then failwith "thunk did not start"
            log (fun () -> "b-1")
            log (fun () -> "b-2")))
    let waiter = run (fun () ->
        if not (held.Wait(2000)) then failwith "caller lock was not acquired"
        log (fun () -> evaluating.Set(); lock callerGate (fun () -> "a-1"))
        log (fun () -> "a-2"))
    holder.Start()
    waiter.Start()
    check (name + ": bounded completion") (holder.Join(3000) && waiter.Join(3000) && written.Wait(3000))
    check (name + ": worker success") workerFailure.IsNone
    check (name + ": ordering") (List.ofSeq rows = ["b-1"; "b-2"; "a-1"; "a-2"])
inversion "synchronous" (fun sink -> let gate = obj() in fun build -> TraceWriter.write gate build sink)
inversion "queued" (fun sink -> let writer = TraceWriter.Queued(sink) in fun build -> writer.Post build)
let gate = obj()
let rows = ResizeArray<string>()
TraceWriter.write gate (fun () -> failwith "symbolic-failure") rows.Add
check "throwing builder is dropped" (rows.Count = 0)
TraceWriter.write gate (fun () -> "x") (fun _ -> failwith "symbolic-failure")
TraceWriter.write gate (fun () -> "after") rows.Add
check "writer failure releases gate" (rows.Count = 1)
let mutable outside = false
TraceWriter.write gate (fun () -> outside <- not (Monitor.IsEntered gate); "probe") rows.Add
check "builder outside gate" outside
let queuedExceptions () =
    use completed = new ManualResetEventSlim(false)
    let writer = TraceWriter.Queued(fun line -> if line = "fail" then failwith "symbolic-failure" else completed.Set())
    writer.Post(fun () -> failwith "symbolic-failure")
    writer.Post(fun () -> "fail")
    writer.Post(fun () -> "after")
    check "queued exceptions do not stop writer" (completed.Wait(3000))
queuedExceptions()
printfn "%d checks, 0 failures" checks

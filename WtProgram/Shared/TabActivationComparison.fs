namespace Bemo

module TabActivationComparison =
    let isResponsive isHung target = not (isHung target)

    // Search at most one full turn, preserving the requested direction.
    let responsiveIndex count start forward isResponsiveAt =
        if count <= 0 || start < 0 || start >= count then None
        else
            let step = if forward then 1 else -1
            Seq.init count (fun offset -> (start + step * offset + count) % count)
            |> Seq.tryFind isResponsiveAt

    let allowResponsiveActivation isHung cancel target =
        if not (isResponsive isHung target) then
            cancel()
            false
        else true

    let eligible userInitiated drag target previous memberTarget memberPrevious sameThread =
        userInitiated && not drag && target <> previous && memberTarget && memberPrevious && sameThread
    let canAttach hung callerThread targetThread =
        not hung && callerThread <> 0 && targetThread <> 0 && callerThread <> targetThread

    let tryAttached attach detach activate =
        if not (attach()) then false
        else
            try
                activate()
                true
            finally
                detach()

    type AttachResult = Ok | Timeout | Busy | Fallback | Failed | Superseded | DetachFailed

    let eligibleNow click drag preview valid sameGeneration target previous memberTarget memberPrevious targetThread previousThread =
        eligible click drag target previous memberTarget memberPrevious
            (targetThread <> 0 && targetThread = previousThread) && not preview && valid && sameGeneration

    let acceptResult expired requested current = not expired && requested = current
    let useAttachedResult = function Ok -> true | _ -> false

    let canContinue requested current result = requested = current && result <> Superseded
    let completedResult requested current elapsed result =
        if requested <> current then Superseded
        else
            match result with
            | Some outcome -> outcome
            | None when elapsed >= 150L -> Timeout
            | None -> Fallback

    // One slot without a queue. Native calls never hold gate or update UI state.
    type Worker() =
        let gate = obj()
        let wake = new System.Threading.AutoResetEvent(false)
        let mutable busy = false
        let mutable pending: (unit -> bool) option = None
        let mutable thread: System.Threading.Thread option = None
        let mutable retiring = false
        let startThread () =
            let t = System.Threading.Thread(System.Threading.ThreadStart(fun () ->
                let mutable running = true
                while running do
                    wake.WaitOne() |> ignore
                    let work = lock gate (fun () -> let w = pending in pending <- None; w)
                    running <- work |> Option.map (fun run -> run()) |> Option.defaultValue true))
            t.IsBackground <- true
            t.Start()
            thread <- Some t

        member _.TryRun(requested, current: unit -> int64, activate: (unit -> bool) -> AttachResult) =
            let clock = System.Diagnostics.Stopwatch.StartNew()
            lock gate (fun () ->
                if requested <> current() then Superseded
                elif busy || (retiring && (thread |> Option.exists (fun t -> t.IsAlive))) then Busy
                else
                    busy <- true
                    let mutable expired = false
                    let mutable result = None
                    let valid () = lock gate (fun () -> acceptResult expired requested (current()) && clock.ElapsedMilliseconds < 150L)
                    pending <- Some(fun () ->
                        let outcome = try if valid() then activate valid else Fallback with _ -> Failed
                        let retire = outcome = DetachFailed
                        lock gate (fun () ->
                            if acceptResult expired requested (current()) then result <- Some (if retire then Failed else outcome)
                            retiring <- retire
                            busy <- false
                            System.Threading.Monitor.PulseAll(gate))
                        not retire)
                    try
                        if thread.IsNone || retiring then
                            retiring <- false
                            startThread()
                        wake.Set() |> ignore
                        while result.IsNone && busy && clock.ElapsedMilliseconds < 150L do
                            let remaining = int (150L - clock.ElapsedMilliseconds)
                            if remaining > 0 then System.Threading.Monitor.Wait(gate, remaining) |> ignore
                        let outcome = completedResult requested (current()) clock.ElapsedMilliseconds result
                        expired <- true
                        outcome
                    with _ ->
                        expired <- true
                        pending <- None
                        busy <- false
                        Failed)

#if DEBUG
    let attachName = function
        | Ok -> "ok" | Timeout -> "timeout" | Busy -> "busy" | Fallback -> "fallback" | Failed | DetachFailed -> "failed" | Superseded -> "superseded"

    // The trace supplies its gate, so publication and observation share one lock.
    type AttachStatus(gate: obj) =
        let mutable result: AttachResult option = None
        member _.Publish(value) = lock gate (fun () -> result <- Some value)
        member _.Snapshot() = lock gate (fun () -> result)
    let statusName = function None -> "pending" | Some value -> attachName value

    type Result = { firstTryMs: int64; retried: bool; third: bool; totalMs: int64 }
    let empty = { firstTryMs = -1L; retried = false; third = false; totalMs = -1L }
    let observe elapsed target third result =
        { result with
            firstTryMs = if target && not result.retried && result.firstTryMs < 0L then elapsed else result.firstTryMs
            totalMs = if target && result.totalMs < 0L then elapsed else result.totalMs
            third = result.third || third }
    let format methodNumber result =
        sprintf "method=%s firstTryMs=%d retried=%d third=%d totalMs=%d"
            (methodNumber |> Option.map string |> Option.defaultValue "-")
            result.firstTryMs (if result.retried then 1 else 0) (if result.third then 1 else 0) result.totalMs
#endif

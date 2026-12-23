namespace Bemo

open System

// A start-time identity prevents a recycled process ID from being terminated.
module RestartRequest =
    let parse (args: string[]) =
        let request =
            match args with
            | [| command; pid; started |] -> Some(command, pid, started, "")
            | [| command; pid; started; marker |] ->
                // An explicitly empty marker is invalid, not an ordinary launch.
                Some(command, pid, started, if marker = "" then "0" else marker)
            | _ -> None
        match request with
        | Some(command, pid, started, marker)
            when command = "--watchdog-restart" || command = "--shutdown-restart" ->
            match Int32.TryParse(pid), Int64.TryParse(started) with
            | (true, p), (true, s) when p > 0 && s > 0L -> Some(p, s, marker)
            | _ -> None
        | _ -> None

    let arguments command (pid: int) (started: int64) (marker: string) =
        let parent = sprintf "%s %d %d" command pid started
        if String.IsNullOrEmpty(marker) then parent else
        // Emit a single numeric argument, preserving invalid markers as fail-closed.
        let ticks = match Int64.TryParse(marker) with true, value -> value | _ -> 0L
        sprintf "%s %d" parent ticks

    // A missing marker is an ordinary launch. Invalid/future markers fail closed.
    let canRestartAfterCrash (previous: string) (nowTicks: int64) =
        if String.IsNullOrEmpty(previous) then true else
        match Int64.TryParse(previous) with
        | true, ticks when ticks > 0L && ticks <= nowTicks ->
            nowTicks - ticks > TimeSpan.FromSeconds(60.0).Ticks
        | _ -> false

    let matches expected actual = expected = actual

    // Only confirmed foreign hangs defer the original one-timeout restart.
    // A failed probe must not disable recovery from an in-process deadlock.
    let restartDecision probeKnown foreignHung (deferredElapsedMs: int64) =
        if probeKnown && foreignHung then
            if deferredElapsedMs >= 120000L then "restart-after-wait"
            else "wait-desktop-hung"
        else "restart-local"

    // Dispatch itself can block in the invoker. The caller owns only the deadline.
    let waitForSave timeoutMs (dispatch: (unit -> unit) -> unit) =
        let completion = System.Threading.Tasks.TaskCompletionSource<bool>()
        let worker = System.Threading.Thread(System.Threading.ThreadStart(fun () ->
            try dispatch (fun () -> completion.TrySetResult(true) |> ignore)
            with _ -> completion.TrySetResult(false) |> ignore))
        worker.IsBackground <- true
        worker.Start()
        completion.Task.Wait(timeoutMs: int) && completion.Task.Result

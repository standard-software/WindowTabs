namespace Bemo

open System

module SwitchInput =
    let isInputMessage message =
        (message >= 0x0200 && message <= 0x020E) ||
        (message >= 0x0100 && message <= 0x0109) ||
        message = 0x8351 // WheelSwitchTargets.message (compiled later).

    // Compare modulo 2^32, including the signed TickCount boundary and full wrap.
    // Ordering is meaningful only within half of the 32-bit clock's period.
    let atOrBefore (cutoff: int) (messageTime: int) =
        let difference = (int64 messageTime - int64 cutoff) &&& 0xFFFFFFFFL
        difference = 0L || difference >= 0x80000000L

    let activeCutoff elapsedMs cutoff =
        if elapsedMs < 2147483648.0 then cutoff else None

    let shouldDiscard switching cutoff messageTime =
        switching || (cutoff |> Option.exists (fun value -> atOrBefore value messageTime))

// A settings window (including its owned editors), a message, or an update
// check owns one session. New top-level operations never dismiss its owner.
type DialogGate() =
    let sync = obj()
    let mutable occupied = false
    let mutable switching = 0
    let available = Event<unit>()

    member this.IsBusy = lock sync (fun () -> occupied || switching > 0)
    member this.IsSwitching = lock sync (fun () -> switching > 0)
    member this.BeginSwitch() =
        lock sync (fun () -> switching <- switching + 1)
        let mutable released = false
        { new IDisposable with
            member _.Dispose() =
                let notify = lock sync (fun () ->
                    if released then false
                    else
                        released <- true
                        switching <- switching - 1
                        not occupied && switching = 0)
                if notify then available.Trigger() }
    member this.Available = available.Publish

    member this.TryAcquire() =
        lock sync (fun () ->
            if occupied || switching > 0 then None
            else
                occupied <- true
                let mutable released = false
                Some { new IDisposable with
                    member this.Dispose() =
                        let notify =
                            lock sync (fun () ->
                                if released then false
                                else
                                    released <- true
                                    occupied <- false
                                    switching = 0)
                        if notify then available.Trigger() })

module DialogState =
    let private gate = DialogGate()
    let private cutoffLock = obj()
    let mutable private inputCutoff: (int * int64) option = None
    // Called after the main input drain and before the switch session is released.
    let recordSwitchInputCutoff tick =
        lock cutoffLock (fun () -> inputCutoff <- Some(tick, Diagnostics.Stopwatch.GetTimestamp()))

    let shouldDiscardSwitchInput messageTime =
        // Read the gate first. A completed release has already published its cutoff.
        let switching = gate.IsSwitching
        let cutoff = lock cutoffLock (fun () ->
            inputCutoff |> Option.bind (fun (tick, recorded) ->
                let ageMs = float (Diagnostics.Stopwatch.GetTimestamp() - recorded) * 1000.0 / float Diagnostics.Stopwatch.Frequency
                // Do not mistake fresh input for old input after half a clock cycle.
                SwitchInput.activeCutoff ageMs (Some tick)))
        SwitchInput.shouldDiscard switching cutoff messageTime
    let isBusy() = gate.IsBusy
    let isSwitching() = gate.IsSwitching
    let beginSwitch() = gate.BeginSwitch()
    let tryAcquire() = gate.TryAcquire()
    let available = gate.Available

    let canOpenSettings disabled = not disabled && not (isBusy())

    let canUseTrayCommand tag disabled =
        match tag with
        | "Settings" -> canOpenSettings disabled
        | _ -> not (isBusy())

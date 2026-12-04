namespace Bemo

module WheelSwitchTab =
    let modifierMask ctrl shift alt =
        (if ctrl then 1 else 0) ||| (if shift then 2 else 0) ||| (if alt then 4 else 0)

    let matches enabled required pressed = enabled && required = pressed

    // Positive wheel delta goes backwards. Retain sub-notch input, including reversals.
    let accumulate remainder delta =
        let total = remainder + delta
        -(total / 120), total % 120

    let targetIndex count index steps =
        if count <= 1 || index < 0 || index >= count || steps = 0 then None
        else Some (((index + steps % count) % count + count) % count)

// Only strip handles with the feature enabled are registered. The existing
// background mouse hook reads this snapshot; it never calls the group thread.
module WheelSwitchTargets =
    open System
    open System.Collections.Concurrent

    [<Literal>]
    let message = 0x8351
    let private targets = ConcurrentDictionary<IntPtr, int>()
    let changed = Event<unit>()
    let any() = not targets.IsEmpty
    let handles() = targets.Keys |> Seq.toArray
    let tryMask hwnd =
        match targets.TryGetValue hwnd with
        | true, mask -> Some mask
        | _ -> None
    let remove hwnd =
        let removed, _ = targets.TryRemove hwnd
        if removed then changed.Trigger()
    let set hwnd enabled mask =
        if enabled then
            let previous = tryMask hwnd
            targets.[hwnd] <- mask
            if previous <> Some mask then changed.Trigger()
        else remove hwnd

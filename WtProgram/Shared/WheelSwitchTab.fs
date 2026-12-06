namespace Bemo

module WheelSwitchTab =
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
    let private targets = ConcurrentDictionary<IntPtr, unit>()
    let changed = Event<unit>()
    let any() = not targets.IsEmpty
    let handles() = targets.Keys |> Seq.toArray
    let contains hwnd = targets.ContainsKey hwnd
    let remove hwnd =
        let removed, _ = targets.TryRemove hwnd
        if removed then changed.Trigger()
    let set hwnd enabled =
        if enabled then
            if targets.TryAdd(hwnd, ()) then changed.Trigger()
        else remove hwnd

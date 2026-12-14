namespace Bemo

module JoinSelfMove =
    type Bounds = { x: int; y: int; width: int; height: int }
    type State =
        { started: int64; lastAttempt: int64; retries: int; gaveUp: bool
          target: Bounds; group: Bounds * int; arranged: int }
    type Action = Release | Accept | BlockPosition | Reapply of int | GiveUp

    let start now target group arranged =
        { started = now; lastAttempt = now; retries = 0; gaveUp = false
          target = target; group = group; arranged = arranged }

    // Native placement can round a few pixels. Size constraints are not movement.
    let samePosition (a: Bounds) (b: Bounds) =
        abs (int64 a.x - int64 b.x) <= 3L && abs (int64 a.y - int64 b.y) <= 3L

    // Only normal-state position changes are protected. A show-state transition
    // (including restore) or an observed snap transition does not depend on keys.
    let observe now moving normal showCmd arranged pending targetOnScreen actual state =
        let snapChanged = state.arranged >= 0 && arranged >= 0 && state.arranged <> arranged
        let state = if arranged >= 0 then { state with arranged = arranged } else state
        if not targetOnScreen || moving || not normal || showCmd <> snd state.group || snapChanged then state, Release
        elif pending then state, BlockPosition
        elif state.gaveUp then state, BlockPosition
        elif samePosition actual state.target then
            state, (if now - state.started >= 1000L then Release else Accept)
        elif state.retries = 0 && now - state.started >= 1000L then state, Release
        elif now - state.lastAttempt < 100L then state, BlockPosition
        elif state.retries < 2 then
            let next = { state with lastAttempt = now; retries = state.retries + 1 }
            next, Reapply next.retries
        else { state with gaveUp = true }, GiveUp

    // Only the untrusted position is excluded. Resize and show-state handling continue.
    let baseBounds blockPosition (approved: Bounds) (observed: Bounds) =
        if blockPosition then { observed with x = approved.x; y = approved.y }
        else observed

    // A new group placement always wins, even after give-up. Repeated notifications
    // for the same rejected target must not restart native placement attempts.
    let follow target group state =
        let apply = state.retries = 0 || group <> state.group
        (if apply then { state with target = target; group = group } else state), apply

    // Margin discovery is a WindowTabs placement, not spontaneous movement.
    let marginTarget target state = { state with target = target }

    // Record the result of our own native write without treating it as a snap.
    let placed arranged state =
        if arranged >= 0 then { state with arranged = arranged } else state

    // A rejected duplicate must not cancel the approved position-then-size move.
    // Ineligible placement paths still perform their original cleanup.
    let keepPending canPlace allowed pending = canPlace && not allowed && pending

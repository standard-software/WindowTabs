namespace Bemo

module ToastLogic =
    type Phase = Waiting | Showing | Dismissed | Completed | Failed
    type Signal = Start | Delay of float | Close | Finish of bool
    type Effect = None | ShowProgress | ReplaceResult of bool | ShowResult of bool
    let transition phase signal =
        match phase, signal with
        | Waiting, Start -> Showing, ShowProgress
        | Waiting, Delay ms when ms >= 500.0 -> Showing, ShowProgress
        | Showing, Close -> Dismissed, None
        | (Waiting | Showing | Dismissed), Finish success ->
            (if success then Completed else Failed),
            (if phase = Showing then ReplaceResult success else ShowResult success)
        | _ -> phase, None

    // Round upward and recheck on wake: a timer can run before the threshold.
    let progressDelay elapsed = max 1 (int (ceil (max 0.0 (500.0 - elapsed))))

    let durationMilliseconds value =
        match value with
        | Some seconds when seconds > 0u && seconds <= uint32 (System.Int32.MaxValue / 1000) -> int seconds * 1000
        | _ -> 5000

    // Heights are newest first; the newest toast always occupies the bottom.
    let stackPositions bottom margin gap heights =
        heights |> List.mapFold (fun y height -> let top = y - height in top, top - gap) (bottom - margin) |> fst

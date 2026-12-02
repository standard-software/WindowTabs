namespace Bemo

module ThemeSelection =
    // randomValue is a uniform sample in [0, 1), supplied by the caller.
    let pick (candidates: int list) current (randomValue: float) =
        let choices =
            if candidates.Length > 1 then candidates |> List.filter ((<>) current)
            else candidates
        match choices with
        | [] -> None
        | _ -> Some choices.[int (randomValue * float choices.Length) |> max 0 |> min (choices.Length - 1)]

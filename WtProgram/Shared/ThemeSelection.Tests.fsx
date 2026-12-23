#load "ThemeSelection.fs"
open Bemo

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

check "Empty" None (ThemeSelection.pick [] -1 0.0)
check "Single current" (Some 1) (ThemeSelection.pick [1] 1 0.9)
check "Single other" (Some 1) (ThemeSelection.pick [1] -1 0.0)
for current in [1; 2] do
    for sample in [0.0; 0.5; 0.999999] do
        check "Two candidates exclude current" (Some (3 - current)) (ThemeSelection.pick [1; 2] current sample)
for current in [1; 2; 3] do
    let expected = [1; 2; 3] |> List.filter ((<>) current)
    check "First remaining" (Some expected.[0]) (ThemeSelection.pick [1; 2; 3] current 0.0)
    check "Last remaining" (Some expected.[1]) (ThemeSelection.pick [1; 2; 3] current 0.999999)
for sample, expected in [0.0, 1; 0.5, 2; 0.999999, 3] do
    check "Current outside candidates" (Some expected) (ThemeSelection.pick [1; 2; 3] -1 sample)
printfn "ThemeSelection tests passed."

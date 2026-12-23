#load "RestartRequest.fs"
open Bemo
let mutable checks = 0
let check name expected actual =
    checks <- checks + 1
    if expected <> actual then failwith name
check "ordinary start" None (RestartRequest.parse [||])
check "ordinary arguments" None (RestartRequest.parse [|"x"|])
check "missing identity" None (RestartRequest.parse [|"--watchdog-restart"; "1"|])
check "invalid pid" None (RestartRequest.parse [|"--watchdog-restart"; "x"; "1"|])
check "invalid identity" None (RestartRequest.parse [|"--watchdog-restart"; "1"; "x"|])
check "negative pid" None (RestartRequest.parse [|"--watchdog-restart"; "-1"; "1"|])
check "zero identity" None (RestartRequest.parse [|"--watchdog-restart"; "1"; "0"|])
check "valid hand-over" (Some(1, 2L, "")) (RestartRequest.parse [|"--watchdog-restart"; "1"; "2"|])
check "same process" true (RestartRequest.matches 2L 2L)
check "reused pid" false (RestartRequest.matches 2L 3L)
let now = System.TimeSpan.FromSeconds(120.0).Ticks
let old = string (now - System.TimeSpan.FromSeconds(61.0).Ticks)
let recent = string (now - System.TimeSpan.FromSeconds(60.0).Ticks)
check "no marker" true (RestartRequest.canRestartAfterCrash "" now)
check "older than cooldown" true (RestartRequest.canRestartAfterCrash old now)
check "cooldown boundary" false (RestartRequest.canRestartAfterCrash recent now)
check "just restarted" false (RestartRequest.canRestartAfterCrash (string now) now)
check "future marker" false (RestartRequest.canRestartAfterCrash (string (now + 1L)) now)
for marker in ["0"; "-1"; "invalid"; "9223372036854775808"] do
    check "invalid marker fails closed" false (RestartRequest.canRestartAfterCrash marker now)
for command in ["--watchdog-restart"; "--shutdown-restart"] do
    let roundtrip marker =
        RestartRequest.arguments command 1 2L marker
        |> fun args -> RestartRequest.parse (args.Split(' '))
    check "unmarked restart" (Some(1, 2L, "")) (roundtrip "")
    for marker in [old; recent; string now; "0"; "-1"] do
        check "marked restart" (Some(1, 2L, marker)) (roundtrip marker)
    check "invalid marker remains closed" (Some(1, 2L, "0")) (roundtrip "invalid extra")
    check "empty explicit marker" (Some(1, 2L, "0"))
        (RestartRequest.parse [|command; "1"; "2"; ""|])
    check "extra arguments rejected" None
        (RestartRequest.parse [|command; "1"; "2"; recent; "extra"|])
    check "marked invalid identity rejected" None
        (RestartRequest.parse [|command; "1"; "x"; recent|])
check "unknown command rejected" None (RestartRequest.parse [|"--other"; "1"; "2"; recent|])
let inherited =
    RestartRequest.arguments "--watchdog-restart" 1 2L recent
    |> fun args -> RestartRequest.parse (args.Split(' '))
    |> Option.get
    |> fun (_, _, marker) -> RestartRequest.arguments "--shutdown-restart" 3 4L marker
    |> fun args -> RestartRequest.parse (args.Split(' '))
check "ordinary restart inherits cooldown" (Some(3, 4L, recent)) inherited
printfn "%d checks, 0 failures" checks

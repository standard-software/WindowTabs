// TestRuntime: Framework
#r "../../Aga.Controls.dll"
#r "FSharp.PowerPack.dll"
#r "../../Newtonsoft.Json.dll"
#r "Win32.dll"
// Load policy code only; never start the application or create native windows.
#r "WindowTabs.exe"
open Bemo
open Bemo.JoinSelfMove
open System.Collections.Generic

let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let rect x y w h : Bounds = { x=x; y=y; width=w; height=h }
let original = rect 80 120 640 480
let destination = rect 1800 200 960 720
let initial = start 0L original (original,1) 0
let rejected = rect 400 300 640 480
let first, _ = observe 200L false true 1 0 false true rejected initial
let second, _ = observe 400L false true 1 0 false true rejected first
let abandoned, _ = observe 600L false true 1 0 false true rejected second

// Run the production DPI scheduler together with join state and a live ticket.
// Repeated follower requests occur between the position and size writes.
for seed in [initial; first; abandoned] do
    for dpiChanges in [false; true] do
        let mutable state, approved = follow destination (destination,1) seed
        equal "new group placement approved" true approved
        let mutable ticket = Some 1L
        let mutable now = 0L
        let mutable dpi = 96u
        let mutable actual = original
        let mutable positionWrites = 0
        let mutable sizeWrites = 0
        let mutable completed = 0
        let queue = Queue<int * (unit -> unit)>()
        let valid() = ticket = Some 1L
        BackgroundPlacementPolicy.move (fun () -> dpi) 144u (fun () -> now)
            (fun delay callback -> queue.Enqueue(delay,callback)) valid
            (fun () ->
                positionWrites <- positionWrites + 1
                actual <- { actual with x=destination.x; y=destination.y })
            (fun () -> sizeWrites <- sizeWrites + 1; actual <- destination)
            (fun () -> completed <- completed + 1; if valid() then ticket <- None)
        equal "position sent first" 1 positionWrites
        equal "size waits for DPI" 0 sizeWrites
        let duplicate() =
            let observed, action = observe (700L+now) false true 1 0 ticket.IsSome true actual state
            state <- observed
            equal "follower sees pending background move" BlockPosition action
            equal "pending duplicate cannot consume retry budget" seed.retries state.retries
            // Combine source rejection with the production follower decision.
            let blocked = action <> Accept && action <> Release
            let next, mayFollow = follow destination (destination,1) state
            let allowed = not blocked && mayFollow
            if not blocked then state <- next
            let keep = keepPending true allowed ticket.IsSome
            if not keep then ticket <- None
            equal "duplicate preserves approved ticket" (Some 1L) ticket
            equal "second pass stays suppressed while async work continues" true keep
        duplicate()
        if dpiChanges then dpi <- 144u
        while queue.Count > 0 do
            duplicate()
            let delay, callback = queue.Dequeue()
            now <- now + int64 delay
            callback()
        equal "final size correction survives duplicates" 1 sizeWrites
        equal "whole approved rectangle applied" destination actual
        equal "completion runs once" 1 completed
        equal "ticket cleaned only after completion" None ticket
        equal "no extra position correction" 1 positionWrites

// Superseding work and ineligible paths retain their original cancellation.
for canPlace, allowed in [true,true; false,false] do
    let mutable ticket = Some 1L
    let mutable writes = 0
    let queue = Queue<unit -> unit>()
    BackgroundPlacementPolicy.move (fun () -> 96u) 144u (fun () -> 250L)
        (fun _ callback -> queue.Enqueue(callback)) (fun () -> ticket = Some 1L)
        ignore (fun () -> writes <- writes + 1) ignore
    if not (keepPending canPlace allowed ticket.IsSome) then ticket <- None
    while queue.Count > 0 do (queue.Dequeue())()
    equal "ineligible or superseded ticket is cancelled" None ticket
    equal "cancelled timer cannot write stale bounds" 0 writes
printfn "JoinSelfMove.Async: %d checks passed" checks

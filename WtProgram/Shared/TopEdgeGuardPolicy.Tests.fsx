#load "SnapGeometry.fs"
#load "WindowFrameMargin.fs"
#load "TopEdgeGuardPolicy.fs"
#load "TabBehaviorPolicy.fs"

open Bemo
open TopEdgeGuardPolicy

let mutable checks = 0
let mutable failures = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then
        failures <- failures + 1
        printfn "FAIL %s: expected %A, actual %A" name expected actual

for inside in [false; true] do
    for locked in [false; true] do
        for hasBounds in [false; true] do
            for moving in [false; true] do
                let enabled = wanted locked hasBounds moving inside false true
                equal "lock/bounds/move gating" (locked && hasBounds && not moving) enabled
                equal "same availability in both directions" enabled (canPlace enabled true false false inside true)
                equal "invalid owner" false (canPlace enabled false false false inside true)
                equal "minimized" false (canPlace enabled true true false inside true)
                equal "maximized" false (canPlace enabled true false true inside true)
equal "inside requires a live strip" false (canPlace true true false false true false)
equal "upward keeps legacy availability" true (canPlace true true false false false false)
equal "forced down" true (TabBehaviorPolicy.showInside "down" false)
equal "automatic down" true (TabBehaviorPolicy.showInside "auto" true)
equal "ordinary border and caption button exclusion"
    { x = 125; y = 200; width = 675; height = 8 }
    (rectangle 100 200 700 0 8 25)
equal "negative monitor coordinates and DPI-scaled corner gap"
    { x = -1882; y = -500; width = 962; height = 12 }
    (rectangle -1920 -500 1000 0 12 38)
equal "margin starts at group top, includes frame and border"
    { x = 125; y = 188; width = 775; height = 20 }
    (rectangle 100 188 800 12 8 25)
equal "legacy narrow-window minimum width"
    { x = 125; y = 200; width = 1; height = 8 }
    (rectangle 100 200 20 0 8 25)

// Upward compatibility and downward fullscreen/visibility exceptions.
for inside in [false; true] do
    equal "fullscreen availability" (not inside) (wanted true true false inside true true)
    equal "hidden strip availability" (not inside) (wanted true true false inside false false)
let strip = 123n
let up = { tabsInside = false; keepOnTop = false; marginTop = 0
           bandIsTopMost = false; strip = strip; stripIsTopMost = false; immediatelyBehind = false }
let down = { up with tabsInside = true }
equal "ordinary up" Keep (stacking up)
equal "UWP up" Topmost (stacking { up with keepOnTop = true })
equal "margin does not promote the guard" Keep (stacking { up with marginTop = 12 })
equal "leave topmost up" LeaveTopmost (stacking { up with bandIsTopMost = true })
equal "topmost strip irrelevant up" Keep (stacking { up with stripIsTopMost = true })
equal "ordinary down" (Behind strip) (stacking down)
equal "margin down does not promote strip" (Behind strip) (stacking { down with marginTop = 12 })
equal "demoted strip repairs band" (Behind strip) (stacking { down with bandIsTopMost = true })
equal "UWP down" (Behind strip) (stacking { down with keepOnTop = true; stripIsTopMost = true })
equal "UWP strip not promoted yet" (Behind strip) (stacking { down with keepOnTop = true })
equal "non-UWP topmost strip does not promote band" Hide (stacking { down with stripIsTopMost = true })
equal "non-UWP drops old topmost band" Hide (stacking { down with stripIsTopMost = true; bandIsTopMost = true })
equal "already adjacent" Keep (stacking { down with immediatelyBehind = true })
equal "already adjacent UWP" Keep (stacking { down with immediatelyBehind = true; keepOnTop = true; stripIsTopMost = true; bandIsTopMost = true })
equal "adjacency alone is insufficient" (Behind strip) (stacking { down with immediatelyBehind = true; bandIsTopMost = true })
equal "stable update does not place" false (needsPlacement true true true Keep)
equal "geometry change still places" true (needsPlacement true false true Keep)
equal "owner change still places" true (needsPlacement true true false Keep)
equal "hidden band must show" true (needsPlacement false true true Keep)
equal "broken ordering repaired" true (needsPlacement true true true (Behind strip))

equal "up ignores native strip changes" (false, false) (stripChange false false true false false)
equal "disposed guard cannot revive" (false, false) (stripChange true true false true false)
equal "stable strip no repair" (false, false) (stripChange true false true true true)
equal "displaced strip hides before repair" (true, true) (stripChange true false true true false)
equal "hidden strip hides band" (true, false) (stripChange true false true false true)
equal "restored strip schedules hidden band" (false, true) (stripChange true false false true false)
equal "initial strip display schedules guard" (false, true) (stripChange true false false true true)
equal "both hidden stay hidden" (false, false) (stripChange true false false false false)

// All upward cases retain the old truth table.
for keep in [false; true] do
    for margin in [0; 12] do
        for topmost in [false; true] do
            equal "upward truth table"
                (if keep then Topmost elif topmost then LeaveTopmost else Keep)
                (stacking { up with keepOnTop = keep; marginTop = margin; bandIsTopMost = topmost })
let stable = { ownerReady = true; stripReady = true; stripAboveOwner = true
               adjacent = true; sameLayer = true; bandAboveOwner = true
               bandVisible = true; sameRectangle = true; sameOwner = true; stripTopmost = false }
equal "stable observation" Unchanged (decide false stable)
equal "owner above pair must hide" Hidden (decide false { stable with stripAboveOwner = false; bandAboveOwner = false })
equal "owner between strip and band must insert" Inserted (decide false { stable with bandAboveOwner = false })
equal "actual hidden band must show" Moved (decide false { stable with bandVisible = false })
equal "actual moved band must restore" Moved (decide false { stable with sameRectangle = false })
equal "invalid owner" Hidden (decide false { stable with ownerReady = false })
equal "hidden native strip" Hidden (decide false { stable with stripReady = false })
equal "non UWP topmost hides even when adjacent" Hidden (decide false { stable with stripTopmost = true })
equal "UWP topmost allowed" Unchanged (decide true { stable with stripTopmost = true })
equal "lock off cannot queue" (false, false) (stripChange false false false true false)
// Exhaustive observations: accepting Unchanged requires every safety fact.
for bits in 0 .. 1023 do
    let flag n = bits &&& (1 <<< n) <> 0
    let o = { ownerReady = flag 0; stripReady = flag 1; stripAboveOwner = flag 2
              adjacent = flag 3; sameLayer = flag 4; bandAboveOwner = flag 5
              bandVisible = flag 6; sameRectangle = flag 7; sameOwner = flag 8; stripTopmost = flag 9 }
    equal "unchanged only with complete evidence"
        (bits = 511) (decide false o = Unchanged)
let queue = UpdateQueue()
let callbacks = ResizeArray<unit -> unit>()
let mutable runs = 0
let rec update() =
    runs <- runs + 1
    if runs = 1 then
        queue.Request(callbacks.Add, update)
        queue.Request(callbacks.Add, update)
queue.Request(callbacks.Add, update)
queue.Request(callbacks.Add, update)
equal "coalesce requests" 1 callbacks.Count
callbacks.[0]()
equal "reentry coalesces one follow-up" 2 callbacks.Count
equal "one callback" 1 runs
callbacks.[1]()
equal "follow-up runs after callback" 2 runs
queue.Request(callbacks.Add, update)
equal "later event may queue" 3 callbacks.Count
queue.Dispose()
callbacks.[2]()
queue.Request(callbacks.Add, update)
equal "disposed queued callback is inert" 2 runs
equal "disposed request is inert" 3 callbacks.Count
let throwing = UpdateQueue()
try throwing.Request((fun f -> f()), (fun () -> failwith "test")) with _ -> ()
throwing.Request((fun f -> f()), (fun () -> runs <- runs + 1))
equal "exception releases pending" 3 runs

for inside, locked, bounds, moving, fullscreen in
    [false, true, true, false, false; true, false, true, false, false
     true, true, false, false, false; true, true, true, true, false
     true, true, true, false, true] do
    let eligible = followsStrip inside locked bounds moving fullscreen
    equal "excluded notification eligibility" false eligible
    let forbidden () = failwith "Excluded notification performed work"
    equal "excluded notification reads nothing" false
        (stripNotification eligible false true forbidden forbidden forbidden)
    dispatchStripMessage 0x0047 eligible forbidden forbidden
equal "disposed notification reads nothing" false
    (stripNotification true true true (fun () -> failwith "visible") (fun () -> failwith "observe") ignore)
equal "hidden band skips order observation" true
    (stripNotification true false false (fun () -> true) (fun () -> failwith "observe") ignore)
equal "hidden strip skips order observation" false
    (stripNotification true false true (fun () -> false) (fun () -> failwith "observe") ignore)
equal "owner reason" (Some OwnerUnavailable) (hiddenReason false { stable with ownerReady = false })
equal "strip reason" (Some StripUnavailable) (hiddenReason false { stable with stripReady = false })
equal "unproven order reason" (Some OwnerOrderUnproven) (hiddenReason false { stable with stripAboveOwner = false })
equal "switch reason" (Some StripRaisedForSwitch) (hiddenReason false { stable with stripTopmost = true })
let trace = ChangeTrace<int>()
let mutable formats = 0
let build () = formats <- formats + 1; "hidden"
for i in 1 .. 100 do trace.Write(1, build, ignore)
equal "unchanged hidden state formatted once" 1 formats
trace.Write(2, build, ignore)
equal "changed hidden reason formatted" 2 formats

let own h o t : OwnedWindow = { hwnd = h; owner = o; topmost = t }
let ownerWindow = own 1n 0n false
let stripWindow = own 2n 1n false
let guardWindow = own 3n 1n false
let frameWindow = own 4n 1n false
let frame2 = own 5n 1n false
let outsider = own 6n 0n false
let ordered = [outsider; stripWindow; guardWindow; frameWindow; frame2; ownerWindow]
equal "all frames below strip" Ordered (marginOrder true 3n 2n 1n ordered)
equal "raised frame selects frontmost" (Before 5n)
    (marginOrder true 3n 2n 1n [outsider; frame2; stripWindow; frameWindow; guardWindow; ownerWindow])
equal "no frames preserves owner ordering" Ordered
    (marginOrder true 3n 2n 1n [stripWindow; guardWindow; ownerWindow])
equal "incomplete snapshot fails closed" Unproven (marginOrder false 3n 2n 1n ordered)
equal "missing owner fails closed" Unproven (marginOrder true 3n 2n 1n [stripWindow; frameWindow])
equal "missing strip fails closed" Unproven (marginOrder true 3n 2n 1n [frameWindow; ownerWindow])
equal "different strip owner fails closed" Unproven
    (marginOrder true 3n 2n 1n [{stripWindow with owner = 9n}; frameWindow; ownerWindow])
equal "topmost sibling cannot be covered normally" Unproven
    (marginOrder true 3n 2n 1n [{frameWindow with topmost = true}; stripWindow; ownerWindow])
equal "topmost strip must be demoted" (Before 4n)
    (marginOrder true 3n 2n 1n [{stripWindow with topmost = true}; frameWindow; ownerWindow])
for inside in [false; true] do
    for margin in [-1; 0; 11] do
        equal "margin scope" (inside && margin > 0) (useMarginOrder inside margin)
    for uwp in [false; true] do
        for margin in [false; true] do
            for locked in [false; true] do
                equal (sprintf "temporary promotion inside=%b uwp=%b margin=%b locked=%b" inside uwp margin locked)
                    (inside && not uwp && not (margin && locked))
                    (temporaryStripTopmost inside uwp margin locked)

let throwingTrace = ChangeTrace<int>()
let mutable afterFailure = false
throwingTrace.Write(1, (fun () -> failwith "symbolic-failure"), ignore)
throwingTrace.Write(2, (fun () -> "value-1"), (fun _ -> failwith "symbolic-failure"))
throwingTrace.Write(3, (fun () -> "value-2"), (fun _ -> afterFailure <- true))
equal "trace exceptions leave caller usable" true afterFailure

// Symbolic geometry: frame coverage takes priority outside the body.
let inputBand = { x=0; y=0; width=100; height=10 }
let inputBody = { x=0; y=4; width=100; height=50 }
let crossingStrip = { x=20; y=2; width=60; height=20 }
equal "region-1" [] (inputExclusions false inputBody inputBand [crossingStrip])
equal "region-2" [] (inputExclusions true inputBody inputBand [{x=20;y=0;width=60;height=4}])
equal "region-3" [{x=20;y=6;width=60;height=4}]
    (inputExclusions true inputBody inputBand [{x=20;y=6;width=60;height=20}])
equal "region-4" [{x=20;y=4;width=60;height=6}]
    (inputExclusions true inputBody inputBand [crossingStrip])
equal "region-5" [] (inputExclusions false inputBand inputBand [inputBand])
equal "region-6" [{x=0;y=4;width=100;height=6}]
    (inputExclusions true inputBody inputBand [inputBand; inputBand])
equal "region-7" [{x=20;y=4;width=60;height=6}]
    (inputExclusions true {inputBody with x= -100;y= -96} {inputBand with x= -100;y= -100}
        [{crossingStrip with x= -80;y= -98}])
equal "region-8" [{x=5;y=4;width=90;height=6}]
    (inputExclusions true {inputBody with x=5;width=90} inputBand [inputBand])
equal "region-9" [] (inputExclusions true inputBody inputBand [{x=0;y=10;width=100;height=20}])
// Every excluded pixel must be inside all three rectangles.
for top in [-4; 0; 4; 8; 12] do
    let tab = {x=10;y=top;width=80;height=5}
    let holes = inputExclusions true inputBody inputBand [tab]
    for x in 0 .. 99 do
        for y in 0 .. 9 do
            let contains r = x >= r.x && x < r.x+r.width && y >= r.y && y < r.y+r.height
            equal "region-10" (contains inputBody && contains tab) (holes |> List.exists contains)

let retry1, state1 = repairAttempt 1 None
let retry2, state2 = repairAttempt 1 state1
let retry3, state3 = repairAttempt 1 state2
equal "retry-1" true retry1
equal "retry-2" true retry2
equal "retry-3" false retry3
equal "retry-4" true (fst (repairAttempt 2 state3))
equal "retry-5" true (fst (repairAttempt 1 None))
let mutable exhausted = state3
for _ in 1 .. 20 do
    let requested, next = repairAttempt 1 exhausted
    equal "retry-6" false requested
    exhausted <- next

printfn "%d checks, %d failures" checks failures
if failures <> 0 then exit 1

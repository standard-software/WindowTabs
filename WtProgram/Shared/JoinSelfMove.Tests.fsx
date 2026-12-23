#load "JoinSelfMove.fs"
open Bemo.JoinSelfMove

let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let bounds x y w h : Bounds = { x=x; y=y; width=w; height=h }
let target = bounds 80 120 640 480
let normal = target, 1
let initial = start 0L target normal 0
let displaced = bounds 400 300 640 480
// Existing scenarios use a target on a connected monitor.
let observe now moving normal showCmd arranged pending actual state =
    Bemo.JoinSelfMove.observe now moving normal showCmd arranged pending true actual state
let observeNormal now moving actual state = observe now moving true 1 state.arranged false actual state
let action now user actual state = observeNormal now user actual state |> snd
let first, firstAction = observeNormal 200L false displaced initial
let second, secondAction = observeNormal 400L false displaced first
let abandoned, lastAction = observeNormal 600L false displaced second

equal "first position correction" (Reapply 1) firstAction
equal "second position correction" (Reapply 2) secondAction
equal "give up after two corrections" GiveUp lastAction
equal "duplicate event does not retry" BlockPosition (action 220L false displaced first)
equal "initial placement settling" BlockPosition (action 50L false displaced initial)

for actual in [target; bounds 80 120 900 700; bounds 80 120 637 476; bounds 80 120 641 481] do
    let next, result = observeNormal 200L false actual initial
    equal "size-only changes and clamps are accepted" Accept result
    equal "size constraints consume no retries" 0 next.retries
    equal "size constraints do not give up" false next.gaveUp
    equal "accepted resize remains the group base" actual (baseBounds false target actual)
for dx, dy in [3,0; -3,0; 0,3; 0,-3; 3,-3] do
    equal "position tolerance" Accept (action 200L false (bounds (80+dx) (120+dy) 900 700) initial)
for dx, dy in [4,0; -4,0; 0,4; 0,-4] do
    equal "outside position tolerance" (Reapply 1) (action 200L false (bounds (80+dx) (120+dy) 640 480) initial)
equal "large coordinates do not overflow" false
    (samePosition (bounds System.Int32.MinValue 0 1 1) (bounds System.Int32.MaxValue 0 1 1))

for time in [700L; 1200L; 9000L; 60000L] do
    let next, result = observeNormal time false displaced abandoned
    equal "give up never retries or adopts position" BlockPosition result
    equal "retry budget stays exhausted" 2 next.retries
    equal "give up preserves resize at approved position" (bounds 80 120 900 700)
        (baseBounds true target (bounds 400 300 900 700))
for state in [initial; first; second; abandoned] do
    equal "operation on this window authorizes its position" Release (action 250L true displaced state)
    let changed = bounds 1000 200 800 600
    for group in [changed,1; target,3; changed,3] do
        let followed, apply = follow (fst group) group state
        equal "move or maximize from another member always follows" true apply
        equal "destination follows approved group geometry" (fst group) followed.target
        equal "following does not reset retry budget" state.retries followed.retries
        equal "following does not authorize a rejected source" state.gaveUp followed.gaveUp
        let restored, applyRestore = follow target normal followed
        equal "restore follows too" true applyRestore
        equal "restored target" target restored.target

let movedGroup = bounds 1000 200 800 600
let moved, applyMove = follow movedGroup (movedGroup,1) abandoned
equal "give up follows group movement" true applyMove
let _, repeat = follow movedGroup (movedGroup,1) moved
equal "unchanged group cannot restart give-up corrections" false repeat
equal "later spontaneous move still cannot become base" BlockPosition (action 60000L false displaced moved)
equal "later base uses new group position" (bounds 1000 200 900 700)
    (baseBounds true movedGroup (bounds 400 300 900 700))
equal "on-target give-up retains only source exclusion" BlockPosition (action 60000L false movedGroup moved)

let marginBounds = bounds 88 128 624 464
for state in [initial; first; abandoned] do
    let changed = marginTarget marginBounds state
    equal "margin correction updates the expected position" marginBounds changed.target
    equal "margin correction does not reset the retry budget" state.retries changed.retries
    equal "margin correction does not authorize rejected source" state.gaveUp changed.gaveUp
    if not state.gaveUp then
        equal "margin placement is not spontaneous movement" Accept (action 500L false marginBounds changed)

equal "ordinary late application movement remains unchanged" Release (action 1000L false displaced initial)
equal "successful correction expires" Release (action 1200L false target second)
equal "detected rejection survives deadline" (Reapply 2) (action 1200L false displaced first)
equal "late third rejection gives up" GiveUp (action 1200L false displaced second)
equal "just before deadline is still protected" (Reapply 1) (action 999L false displaced initial)
// Wiring regressions cannot be exercised through native WindowGroup instances
// without creating windows. Check the production event and placement boundaries.
let source = System.IO.File.ReadAllText(System.IO.Path.Combine(__SOURCE_DIRECTORY__, "..", "WindowGroup.fs"))
let section (first: string) (last: string) =
    let start = source.IndexOf(first, System.StringComparison.Ordinal)
    let finish = source.IndexOf(last, start + first.Length, System.StringComparison.Ordinal)
    if start < 0 || finish < 0 then failwith "Missing production boundary"
    source.Substring(start, finish - start)
let location = section "//this is here to detect transitions between maximized" "| WinEvent.EVENT_SYSTEM_FOREGROUND ->"
equal "location events are not swallowed by join state" false (location.Contains("if this.holdJoinPlacement"))
for continuation in ["this.enforceCaptionDragFallback"; "isMaximizedExport.update()";
                     "isFullscreenExport.update()"; "updateTabVisibility()"; "this.queueChildPlacement()"] do
    equal "normal location processing remains connected" true (location.Contains(continuation))
let margin = section "member private this.refreshWindowMargin(hwnd)" "member this.refreshWindowMargins()"
equal "join state cannot discard margin replacement" false (margin.Contains("joinPlacements.ContainsKey"))
equal "margin target recorded before replacement" true
    (margin.IndexOf("this.recordJoinTarget(hwnd, wanted)") < margin.IndexOf("followerPlacements.Synchronous"))
let snapRecord = section "member this.recordInternalSnapGeometry" "member private this.refreshInternalSnapGeometry"
equal "snap bookkeeping cannot remove source protection" false (snapRecord.Contains("joinPlacements"))
equal "operations never clear other members' source protection" false (source.Contains("joinPlacements.Clear()"))
let follower = section "member private this.adjustWindowPlacementCore" "member this.setTabName"
equal "follower uses group-placement policy" true (follower.Contains("this.allowJoinFollower"))
equal "follower cannot be stopped by source-observation policy" false (follower.Contains("this.observeJoinPosition"))
let observation = section "member private this.observeJoinPosition" "member private this.joinBaseBounds"
equal "self correction preserves native size" true (observation.Contains("window.setPositionOnly"))
equal "self correction cannot restore the saved size" false (observation.Contains("applyWindowBoundsWithDpiHandling"))
// Drive source observation and base generation, not only follower approval.
let blocked = function Accept | Release -> false | _ -> true
let maximized = bounds 0 0 1600 900
let minimized = bounds -10000 -10000 100 30
let restored = bounds 160 180 800 600
for state in [initial; first; abandoned] do
    for actual, normalState, showCmd in [maximized,false,3; minimized,false,2] do
        for pending in [false; true] do
            let next, result = observe 800L false normalState showCmd 0 pending actual state
            equal "show-state transition releases even after give-up and pending writes" Release result
            equal "maximize/minimize source base is unchanged" actual (baseBounds (blocked result) target actual)
            equal "show-state transition consumes no correction" state.retries next.retries
    // Restore may be observed before the intermediate native state was sampled.
    for previous in [maximized,3; minimized,2] do
        let awaitingRestore = { state with group = previous }
        let _, result = observe 900L false true 1 0 false restored awaitingRestore
        equal "restore is not a plain position change" Release result
        equal "restored base keeps restored position" restored (baseBounds (blocked result) (fst previous) restored)
    for previous, current in [0,1; 1,0] do
        let beforeSnap = { state with arranged = previous }
        let _, result = observe 800L false true 1 current false displaced beforeSnap
        equal "snap or unsnap after key release is accepted" Release result
        equal "snap source base is adopted" displaced (baseBounds (blocked result) target displaced)
    let internalWrite = placed 1 state
    let next, result = observe 800L false true 1 1 true target internalWrite
    equal "internal placement is not a user snap" BlockPosition result
    equal "pending placement consumes no correction" state.retries next.retries

// There is deliberately no key/button argument: clicking or holding Win without
// a move loop or snap transition cannot authorize the rejected source.
for _ in 1 .. 5 do
    let _, result = observe 9000L false true 1 0 false displaced abandoned
    equal "ordinary click observations retain rejection" BlockPosition result
    equal "ordinary click cannot drag the group later" target (baseBounds (blocked result) target displaced)
let unknown = { abandoned with arranged = -1 }
let known, result = observe 9000L false true 1 0 false displaced unknown
equal "unknown snap state is not a transition" BlockPosition result
equal "first known snap state becomes baseline" 0 known.arranged
let _, snapped = observe 9100L false true 1 1 false displaced known
equal "subsequent snap transition is recognized" Release snapped
let _, failedRead = observe 9100L false true 1 -1 false displaced abandoned
equal "failed snap-state read does not release" BlockPosition failedRead

for inputProbe in ["IsKeyPressed"; "GetAsyncKeyState"; "foreground.hwnd"] do
    equal "click/key sampling cannot authorize movement" false (observation.Contains(inputProbe))
equal "snap state is read at source observation" true (observation.Contains("WindowArrangedState(hwnd)"))
let decision = follower.IndexOf("this.allowJoinFollower")
let guard = follower.IndexOf("if not keepPending then")
for cleanup in ["pendingBackgroundMoves.Remove(hwnd)"; "sharedPlacementWrites.Remove(hwnd)"; "snapRoomPendingWrites.Remove(hwnd)"] do
    let index = follower.IndexOf(cleanup)
    equal "pending is observed before guarded cleanup" true (decision < guard && guard < index)
equal "preserved async work suppresses second pass" true (follower.Contains("let mutable queuedAsync = keepPending"))
for canPlace in [false; true] do
    for allowed in [false; true] do
        for pending in [false; true] do
            equal "only rejected eligible pending work is preserved" (canPlace && not allowed && pending)
                (keepPending canPlace allowed pending)
for state in [initial; first; abandoned] do
    for pending in [false; true] do
        let next, result = Bemo.JoinSelfMove.observe 300L false true 1 0 pending false displaced state
        equal "disconnected target releases before retry or pending checks" Release result
        equal "disconnected target consumes no retry" state.retries next.retries
        equal "remaining monitor supplies the base" displaced (baseBounds (blocked result) target displaced)
equal "runtime checks protected target against connected screens" true
    (observation.Contains("this.os.isOnScreen(Rect(Pt(state.target.x, state.target.y)"))
let save = section "member private this.saveTopWindowPlacement()" "member private this.waitForDpiChange"
equal "maximized native frame is never translated" true
    (save.Contains("maximizedFrameBounds <- if window.isMaximized then Some liveBounds else None"))
printfn "JoinSelfMove: %d checks passed" checks

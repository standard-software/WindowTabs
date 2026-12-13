#r "../../Newtonsoft.Json.dll"
#load "TabOrder.fs"
#load "SavedTabState.fs"
#load "SnapGeometry.fs"
#load "TabBehaviorPolicy.fs"
#load "TabEdges.fs"
open Bemo.TabEdges
let mutable checks = 0
let equal label expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" label expected actual
let all = allowedOf priority |> Option.get
let home = 0, 0, 1000, 800
// Keep full-distance DPI cases clear of the unchanged small-window limit.
let largeHome = 0, 0, 2000, 1600
// Synthetic full-width strips, with their inner boundary at the body border.
let bands = [Edge.Top,(0,-24,1000,24),1.0; Edge.Left,(-24,0,24,800),1.0;
             Edge.Right,(1000,0,24,800),1.0; Edge.Bottom,(0,800,1000,24),1.0]
let bandHit allowed point current = groupWindowBandEdgeAt allowed home point current bands
for allowed in everyAllowed do
    equal "center detaches for every setting" None (bandHit allowed (500,400) (Some Edge.Top))
    for edge,point in [Edge.Top,(500,10); Edge.Left,(10,400); Edge.Right,(990,400); Edge.Bottom,(500,790)] do
        equal "only nearby enabled bands attach" (if isAllowed allowed edge then Some edge else None)
            (bandHit allowed point (Some edge))
for scale in [1.0;1.5;2.0;3.0] do
    let gap = int (128.0 * scale)
    for edge in priority do
        // Translate and rotate an inside strip; test its actual inner boundary.
        let rect,near,far =
            match edge with
            | Edge.Top -> (0,0,2000,24), (1000,23+gap), (1000,24+gap)
            | Edge.Left -> (0,0,24,1600), (23+gap,800), (24+gap,800)
            | Edge.Right -> (1976,0,24,1600), (1976-gap,800), (1975-gap,800)
            | Edge.Bottom -> (0,1576,2000,24), (1000,1576-gap), (1000,1575-gap)
        let hit pt current = groupWindowBandEdgeAt all largeHome pt current [(edge,rect,scale)]
        equal "legacy margin inclusive inner pixel" (Some edge) (hit near (Some edge))
        equal "past legacy margin detaches" None (hit far (Some edge))
        equal "floating margin does not attach" None (hit near None)
        let x,y,w,h = rect
        let inside = x+w/2,y+h/2
        equal "return inside band attaches" (Some edge) (hit inside None)
        let mutable current = Some edge
        for point in [near;far;near;far;near] do
            current <- hit point current
        equal "boundary oscillation stays detached" None current
        current <- hit inside current
        equal "entering band restores attachment" (Some edge) current
        equal "restored attachment holds margin" (Some edge) (hit near current)
        // Pointer DPI changes cannot alter a band's detach distance.
        for pointerScale in [1.0;2.0;3.0] do
            equal "band DPI controls retention" (Some edge)
                (groupWindowBandEdgeAt all largeHome near (Some edge) [(edge,rect,scale)])
            equal "band DPI controls separation" None
                (groupWindowBandEdgeAt all largeHome far (Some edge) [(edge,rect,scale)])
equal "overlapping bands choose nearest" (Some Edge.Left) (bandHit all (1,10) (Some Edge.Top))
equal "ineligible current cannot retain center" None (bandHit all (500,400) (Some Edge.Top))
equal "missing or covered bands cannot attach" None (groupWindowBandEdgeAt all home (500,10) None [])
// Empty homes reuse the exact saved bands, including outside strips and DPI.
for edge,(x,y,w,h),scale in bands do
    let inside = x+w/2,y+h/2
    equal "saved outside band admits return" (Some edge) (bandHit all inside None)
    equal "empty home return routes to source" (EnterOwn edge)
        (ownWindowDragRoute None false (bandHit all inside None))
for allowed in everyAllowed do
    equal "single-edge guard covers every allowed set"
        (List.length (edgesOf allowed) = 1) (isSingleEdge allowed)
for edge in priority do
    let allowed = allowedOf [edge;edge] |> Option.get
    equal "duplicate setting still means one edge" true (isSingleEdge allowed)
    equal "enabled strip remains allowed" true (isAllowed allowed edge)
    equal "occupied strip needs no empty receiver" [] (receiverEdges allowed [edge])
    equal "direct foreign strip remains routable" (EnterForeign 2)
        (ownWindowPointerRoute (Some 1) false (Some 2) (fun () -> None))
for horizontal in [true;false] do
    let rect = if horizontal then 0,0,100,20 else 0,0,20,100
    let near = if horizontal then 50,-19 else -19,50
    let far = if horizontal then 50,-21 else -21,50
    equal "strip tolerance" true (ownWindowStripContains false horizontal 20 rect near)
    equal "strip outside tolerance" false (ownWindowStripContains false horizontal 20 rect far)
    equal "receiver exact bounds" false (ownWindowStripContains true horizontal 20 rect near)
// A stationary anchor survives a transferred window moving above it.
let above = function 4 -> 3 | 3 -> 2 | 2 -> 1 | _ -> 0
equal "background below home" true (ownWindowHomeUncovered above 2 0 4)
equal "cover above home" false (ownWindowHomeUncovered above 2 0 1)
equal "missing hit" false (ownWindowHomeUncovered above 2 0 0)
let mutable walks = 0
equal "corrupt native chain bounded" false
    (ownWindowHomeUncovered (fun h -> walks <- walks+1; h) 2 0 3)
equal "cycle terminates" 1 walks
equal "many hidden siblings" true (ownWindowHomeUncovered (fun h -> h-1) 1 0 2000)

// Executable lifecycle model, using production geometry, routing, block and
// drop rules. Native message delivery and the decorator are not instantiated.
let contiguous pivot selected (tabs: Placed<int> list) =
    let index = tabs |> List.findIndex (fun t -> t.id=pivot)
    let origin = tabs.[index]
    let joins t = List.contains t.id selected && t.edge=origin.edge && t.align=origin.align && t.pinned=origin.pinned
    let mutable first, last = index, index
    while first > 0 && joins tabs.[first-1] do first <- first-1
    while last+1 < tabs.Length && joins tabs.[last+1] do last <- last+1
    tabs |> List.skip first |> List.take (last-first+1) |> List.map (fun t -> t.id)

type DragModel(initial: Placed<int> list, selected: int list, pivot: int) =
    let original = normalize initial
    let originalBlock = contiguous pivot selected original
    let transfer t = List.contains t.id selected
    let mutable source = original
    let mutable foreign = [placed 99 Edge.Bottom AlignEnd false]
    let mutable floating : Placed<int> list = []
    let mutable block = originalBlock
    let mutable current = Some("G", (original |> List.find (fun t -> t.id=pivot)).edge)
    let mutable preview = 0
    let mutable ended = false
    let mutable detaches = 0
    let mutable parks = 0
    let leave() =
        if current.IsSome then parks <- parks + 1
        match current with
        | Some("G", _) ->
            floating <- source |> List.filter transfer
            source <- source |> List.filter (transfer >> not)
            detaches <- detaches+1
        | Some _ ->
            floating <- foreign |> List.filter transfer
            foreign <- foreign |> List.filter (transfer >> not)
        | None -> ()
        current <- None
    let arrive edge =
        source <- source @ floating
        floating <- []
        // Restore extra selections, then rebuild the block from present tabs.
        source <- source |> List.map (fun t ->
            if List.contains t.id originalBlock then t
            else original |> List.tryFind (fun o -> o.id=t.id) |> Option.defaultValue t)
        source <- source |> List.sortBy (fun t -> original |> List.findIndex (fun o -> o.id=t.id)) |> normalize
        block <- ownWindowBlock originalBlock (fun id -> source |> List.exists (fun t -> t.id=id))
        source <- source |> List.map (fun t -> if List.contains t.id block then {t with edge=edge} else t) |> normalize
    member _.Move(destination, at) =
        if not ended then
            let own = current |> Option.exists (fun (g,_) -> g="G")
            match ownWindowDragRoute current own (destination |> Option.map (fun e -> "G",e)) with
            | MoveOwn _ -> ()
            | EnterOwn (_,edge) ->
                if not own then leave()
                arrive edge
                current <- Some("G",edge)
            | LeaveOwn -> leave()
            | ContinueDrag -> ()
            | EnterForeign _ -> failwith "Use the foreign input"
            preview <- at
    member this.Pointer(pt) =
        let edge = current |> Option.bind (fun (g,e) -> if g="G" then Some e else None)
        let target = bandHit all pt edge
        let x,y = pt
        let along = match target with Some e when not (runsHorizontally e) -> y | _ -> x
        this.Move(target,along)
    member _.ForeignAt(edge) =
        let destination = "H",edge
        let sameGroup (g,_) (h,_) = g=h
        if exitBeforeStripChange sameGroup current destination then leave()
        foreign <- foreign @ floating
        floating <- []
        foreign <- foreign |> List.map (fun t -> if transfer t then {t with edge=edge} else t)
        current <- Some destination
    member this.Foreign() = this.ForeignAt(Edge.Top)
    member this.Release(pt) =
        this.Pointer(pt) // Missing final mouse-move is deliberately modeled.
        match current with
        | Some("G",edge) ->
            let lengths = {stripLength=1000.;tabOverlap=0.;pinnedLength=80.;unpinnedLength=100.}
            source <- dropOnStripAt lengths edge block pivot preview source
        | _ -> ()
        ended <- true
    member _.Cancel() =
        if not ended then
            leave()
            source <- source @ floating
            source <- original |> List.choose (fun before ->
                source |> List.tryFind (fun present -> present.id=before.id)
                |> Option.map (fun present -> {present with edge=before.edge; align=before.align; pinned=before.pinned}))
            floating <- []
            block <- []
            current <- None
            ended <- true
    member _.Source = source
    member _.ForeignTabs = foreign
    member _.Floating = floating
    member _.Block = block
    member _.Parks = parks
    member _.Detaches = detaches
    member _.Current = current

// A lone tab parks once and stays parked while the pointer crosses the
// detach boundary repeatedly; only entering its saved band restores it.
let single = DragModel([placed 1 Edge.Top AlignStart false],[1],1)
single.Pointer(500,127)
equal "single tab retained within margin" 1 single.Source.Length
single.Pointer(500,128)
equal "single tab departure empties source" [] single.Source
for y in [127;128;127;129;100;127] do
    single.Pointer(500,y)
    equal "single tab does not flicker at boundary" [] single.Source
    equal "single tab parks only once" 1 single.Parks
single.Pointer(500,-1)
equal "single tab restores inside saved band" 1 single.Source.Length
single.Pointer(500,127)
equal "single tab retains restored attachment" 1 single.Source.Length

// Foreign destinations use the same production geometry and strip visibility
// decision. The source's current edge is not a current edge of the destination.
for edge in priority do
    for bandScale in [1.0;1.5;2.0;3.0] do
        let gap = int (128.0*bandScale)
        let rect,inside,near,far =
            match edge with
            | Edge.Top -> (0,0,2000,24),(1000,12),(1000,23+gap),(1000,24+gap)
            | Edge.Left -> (0,0,24,1600),(12,800),(23+gap,800),(24+gap,800)
            | Edge.Right -> (1976,0,24,1600),(1988,800),(1976-gap,800),(1975-gap,800)
            | Edge.Bottom -> (0,1576,2000,24),(1000,1588),(1000,1576-gap),(1000,1575-gap)
        for pointerScale in [1.0;2.0] do
            let hit allowed visible current point =
                groupWindowBandEdgeAt allowed largeHome point current [(edge,rect,bandScale)]
                |> Option.filter (fun _ -> visible)
            equal "foreign center never attaches" None (hit all true None (1000,800))
            equal "foreign margin cannot initiate attachment" None (hit all true None near)
            equal "foreign band initiates attachment" (Some edge) (hit all true None inside)
            equal "foreign pointer routes entry" (EnterForeign edge)
                (ownWindowPointerRoute None false (hit all true None inside) (fun () -> None))
            let mutable current = hit all true None inside
            current <- hit all true current near
            equal "foreign band DPI retains attachment" (Some edge) current
            current <- hit all true current far
            equal "foreign band DPI detaches" None current
            for point in [near;far;near;(1000,800);near] do
                current <- hit all true current point
                equal "foreign boundary oscillation stays floating" None current
            current <- hit all true current inside
            equal "foreign reentry attaches again" (Some edge) current
            equal "foreign central move detaches again" None (hit all true current (1000,800))
            let disabled = allowedOf (priority |> List.filter ((<>) edge)) |> Option.get
            equal "foreign disabled band rejects" None (hit disabled true None inside)
            equal "foreign covered band rejects" None (hit all false None inside)
            equal "foreign covered band cannot retain" None (hit all false (Some edge) near)
            // Controller's ContinueDrag falls through to stripKeeps, then exits
            // and floats. A central drop therefore has no destination group.
            equal "foreign center has no destination" ContinueDrag
                (ownWindowPointerRoute (Some edge) false (hit all true (Some edge) (1000,800)) (fun () -> None))
            equal "foreign central exit is not held by strip margin" false
                (dragStripKeeps false false false false true false false)

// Full-size thresholds include exactly 96 pixels for entry and 128 for hold.
for scale in [1.0;1.2;1.5;2.0] do
    let strip = Edge.Top,(0,0,2000,24),scale
    let hit y current = groupWindowBandEdgeAt all largeHome (1000,y) current [strip]
    let px value = int (System.Math.Round(value*scale, System.MidpointRounding.AwayFromZero))
    let entry,leave = px 96.0,px 128.0
    equal "entry includes 96 logical pixels" (Some Edge.Top) (hit (23+entry) None)
    equal "entry excludes next pixel" None (hit (24+entry) None)
    equal "hold includes 128 logical pixels" (Some Edge.Top) (hit (23+leave) (Some Edge.Top))
    equal "hold excludes next pixel" None (hit (24+leave) (Some Edge.Top))
for w,h in [60,60;120,90;90,240;240,90;24,24;1,1] do
    let body = 0,0,w,h
    let core = (min w h+2)/3
    let strips = [Edge.Top,(0,0,w,8),1.0;Edge.Left,(0,0,8,h),2.0;
                  Edge.Right,(w-8,0,8,h),1.5;Edge.Bottom,(0,h-8,w,8),3.0]
    for allowed in everyAllowed do
        for x in (w-core)/2 .. (w-core)/2+core-1 do
            for y in (h-core)/2 .. (h-core)/2+core-1 do
                for current in [None;Some Edge.Top;Some Edge.Bottom] do
                    equal "small body retains central third" None
                        (groupWindowBandEdgeAt allowed body (x,y) current strips)
    for edge,rect,scale in strips do
        let attach,detach = groupBandDistances body edge rect scale
        equal "small thresholds retain proportional hysteresis" (int (float detach*0.75)) attach
        if detach > 0 then equal "small thresholds remain distinct" true (attach < detach)
// At 100% DPI, square bodies first shrink below 384 pixels with outside
// bands, or below 456 pixels when the band extends 24 pixels into the body.
for side,depth,expected in [384,0,(96,128);383,0,(95,127);456,24,(96,128);455,24,(95,127)] do
    let rect = 0,depth-24,side,24
    equal "small-window shrink onset" expected (groupBandDistances (0,0,side,side) Edge.Top rect 1.0)

// Disabled sides have no veto over a nearby enabled band.
let leftOnly = allowedOf [Edge.Left] |> Option.get
equal "disabled top does not block enabled left" (Some Edge.Left)
    (groupWindowBandEdgeAt leftOnly home (10,10) None bands)

// Hover geometry never replaces the drag-start snapshot. The same decision
// serves single tabs, every member of a selection and maximized sources.
for maximized,minimized in [false,false;true,false;false,true] do
    let source = { size=(1200,900); restoreSize=(800,600); scale=1.5;
                   maximized=maximized; minimized=minimized }
    for targetScale in [1.0;1.5;2.0] do
        let normal = if maximized || minimized then (800,600) else (1200,900)
        let px n = int (System.Math.Round(float n * targetScale/1.5, System.MidpointRounding.AwayFromZero))
        let expected = px (fst normal), px (snd normal)
        for visited in [[(400,300)];[(400,300);(1600,1000);(400,300)]] do
            for receiver in visited do
                equal "linked drop retains receiver size" receiver (dragDropSize source targetScale (Some receiver))
                equal "floating drop ignores every hover size" expected (dragDropSize source targetScale None)
        equal "source snapshot remains immutable" (1200,900) source.size
let selectedGeometry = [for n in [1;2;3] -> {size=(600*n,400*n); restoreSize=(300*n,200*n); scale=2.0; maximized=false; minimized=false}]
equal "selection snapshots retain each normal size" [(300,200);(600,400);(900,600)]
    (selectedGeometry |> List.map (fun source -> dragDropSize source 1.0 None))

// The cursor and provisional center can straddle either side of a DPI seam.
let geometry = { size=(300,200); restoreSize=(300,200); scale=1.0; maximized=false; minimized=false }
for cursorScale,targetScale,origin,area in
    [1.0,2.0,(900,100),(1000,0,1600,1200)
     2.0,1.0,(650,100),(0,0,1000,1200)] do
    let mutable queries = 0
    let choose center =
        queries <- queries+1
        equal "selection uses provisional center" (fst origin + int (300.0*cursorScale)/2, snd origin + int (200.0*cursorScale)/2) center
        equal "center selects correct side of seam" (targetScale = 2.0) (fst center >= 1000)
        targetScale,area
    let x,y,w,h = dragDropPlacement geometry cursorScale (fun _ -> origin) choose
    equal "monitor selected once" 1 queries
    equal "final size uses destination DPI" (int (300.0*targetScale),int (200.0*targetScale)) (w,h)
    let ax,ay,aw,ah = area
    equal "final bounds fit selected monitor" true (x>=ax && y>=ay && x+w<=ax+aw && y+h<=ay+ah)
for scale in [1.0;1.5;2.0] do
    for origin in [(900,100);(-100,1100);(100,100)] do
        let w,h = dragDropSize geometry scale None
        let x,y = origin
        let expected = max 0 (min x (1000-w)),max 0 (min y (1200-h)),w,h
        equal "same DPI matches previous clamp exactly" expected
            (dragDropPlacement geometry scale (fun _ -> origin) (fun _ -> scale,(0,0,1000,1200)))
let destinationPlacement = dragDropPlacement geometry 1.0 (fun scale -> 900, int (20.0*scale)) (fun _ -> 2.0,(1000,0,1600,1200))
equal "position recomputed at destination DPI" (1000,40,600,400) destinationPlacement

// Default top-only sessions use the same band routing without inventing a
// foreign transfer block; native activation remains in the existing branch.
let topHit point current = groupWindowBandEdgeAt topOnly home point current bands
let mutable topCurrent = Some Edge.Top
for point,expected in [(500,10),Some Edge.Top;(500,400),None;(500,120),None;(500,20),Some Edge.Top] do
    topCurrent <- topHit point topCurrent
    equal "top-only detach and return thresholds" expected topCurrent
equal "top-only outside leaves source" LeaveOwn
    (ownWindowDragRoute (Some Edge.Top) true (topHit (1100,400) (Some Edge.Top)))
equal "top-only foreign arrival still wins" (EnterForeign 2)
    (ownWindowPointerRoute (Some 1) true (Some 2) (fun () -> None))
equal "top-only contiguous selection restored" [1;2]
    (ownWindowBlock [1;2] (fun h -> List.contains h [1;2;3]))
equal "top-only cancellation restores order" [1;2;3]
    (ownWindowRestoreOrder [1;2;3] (fun _ -> true) [3;1;2])

let scenarios =
    [ [placed 1 Edge.Top AlignStart false], [1], 1
      [placed 1 Edge.Top AlignStart false;placed 2 Edge.Top AlignStart false], [1;2], 2
      [placed 1 Edge.Top AlignStart true;placed 2 Edge.Top AlignStart true;placed 3 Edge.Top AlignStart false;placed 4 Edge.Top AlignEnd false], [1;2;4], 2
      [placed 1 Edge.Top AlignStart false;placed 2 Edge.Top AlignStart false;placed 3 Edge.Top AlignStart false;placed 4 Edge.Right AlignEnd true], [1;2;4], 1
      [placed 1 Edge.Top AlignStart false;placed 2 Edge.Top AlignStart false;placed 3 Edge.Top AlignStart false], [1;3], 1 ]
let destinations = [Edge.Top,(800,10); Edge.Left,(10,650); Edge.Right,(990,650); Edge.Bottom,(800,790)]
for initial,selected,pivot in scenarios do
    let expectedBlock = contiguous pivot selected (normalize initial)
    for edge,point in destinations do
        for viaForeign in [false;true] do
            let model = DragModel(initial,selected,pivot)
            model.Pointer(10,120)
            equal "band stays attached" 0 model.Detaches
            equal "band block" expectedBlock model.Block
            model.Pointer(500,400)
            equal "center floats selected set" (Set.ofList selected) (model.Floating |> List.map (fun t -> t.id) |> Set.ofList)
            equal "center detaches once" 1 model.Detaches
            equal "source contains only remaining tabs" (initial.Length-selected.Length) model.Source.Length
            equal "center parks the carried windows" 1 model.Parks
            equal "center keeps original block" expectedBlock model.Block
            model.Pointer(1100,400)
            equal "outside detaches once" 1 model.Detaches
            equal "outside floats selected set" (Set.ofList selected) (model.Floating |> List.map (fun t -> t.id) |> Set.ofList)
            if viaForeign then
                model.Foreign()
                let before = model.Parks
                model.ForeignAt(Edge.Left)
                equal "H direct edge move retains membership" (Set.ofList (99::selected)) (model.ForeignTabs |> List.map (fun t -> t.id) |> Set.ofList)
                equal "H direct edge move never detaches" before model.Parks
            model.Move(Some edge,200)
            equal "return restores source membership" (Set.ofList (initial |> List.map (fun t -> t.id))) (model.Source |> List.map (fun t -> t.id) |> Set.ofList)
            equal "return block, without another edge change" expectedBlock model.Block
            equal "foreign pre-existing tabs preserved" [99] (model.ForeignTabs |> List.map (fun t -> t.id))
            model.Release(point)
            let moved = model.Source |> List.filter (fun t -> List.contains t.id expectedBlock)
            equal "release edge" true (moved |> List.forall (fun t -> t.edge=edge))
            equal "release block order" expectedBlock (moved |> List.map (fun t -> t.id))
            equal "block stays adjacent" true
                (let indices = model.Source |> List.indexed |> List.choose (fun (i,t) -> if List.contains t.id expectedBlock then Some i else None)
                 List.last indices - List.head indices + 1 = expectedBlock.Length)
            for before in initial |> List.filter (fun t -> not (List.contains t.id expectedBlock)) do
                equal "extra selections resume original state" before (model.Source |> List.find (fun t -> t.id=before.id))
        for phase in ["band";"center";"outside";"foreign";"return"] do
            for reason in ["Esc";"capture loss"] do
                let model = DragModel(initial,selected,pivot)
                model.Move(Some edge,650)
                if phase<>"band" then model.Pointer(500,400)
                if phase="outside" then model.Pointer(1100,400)
                if phase="foreign" || phase="return" then model.Foreign()
                if phase="return" then model.Move(Some edge,700)
                model.Cancel()
                equal (reason+" exact state/order") (normalize initial) model.Source
                equal (reason+" foreign cleanup") [99] (model.ForeignTabs |> List.map (fun t -> t.id))
                equal (reason+" no parked remainder") [] model.Floating
                model.Cancel()
                equal "cancel idempotent" (normalize initial) model.Source
    let finalOnly = DragModel(initial,selected,pivot)
    finalOnly.Release(10,650)
    equal "release uses final edge without move" true
        (finalOnly.Source |> List.filter (fun t -> List.contains t.id expectedBlock) |> List.forall (fun t -> t.edge=Edge.Left))
// Same-edge release positions must change order/alignment, not just edge.
let ordered = [1;2;3] |> List.map (fun id -> placed id Edge.Top AlignStart false)
let early = DragModel(ordered,[1;2],1)
early.Release(10,10)
equal "early release order" [1;2;3] (early.Source |> List.map (fun t -> t.id))
let late = DragModel(ordered,[1;2],1)
late.Release(900,10)
equal "late release order" [3;1;2] (late.Source |> List.map (fun t -> t.id))
equal "late release alignment" true (late.Source |> List.filter (fun t -> t.id<>3) |> List.forall (fun t -> t.align=AlignEnd))
// Detect the predecessor's before-arrival bug rather than testing strings.
equal "before-arrival reconstruction loses block" [] (ownWindowBlock [1;2] (fun _ -> false))
equal "after-arrival reconstruction retains block" [1;2] (ownWindowBlock [1;2] (fun id -> List.contains id [1;2;4]))
// Source begin is synchronous. Foreign queued begin must keep an incoming block.
equal "queued incoming begin preserves block" false (clearBlockOnBegin all true)
equal "top-only queued begin unchanged" true (clearBlockOnBegin topOnly true)
// Stale replacement scheduling: H returns before G calls back into H.
let queue = System.Collections.Generic.Queue<unit -> unit>()
let mutable callerBlocked = true
let mutable exitRan, resumed = false, false
queue.Enqueue(fun () ->
    equal "caller released before foreign exit" false callerBlocked
    exitRan <- true
    queue.Enqueue(fun () -> resumed <- true))
callerBlocked <- false
while queue.Count>0 do queue.Dequeue()()
equal "stale exits before resuming" (true,true) (exitRan,resumed)
// The production priority decision receives simultaneous native-hit facts.
for current in [None; Some ("G",Edge.Top); Some ("H",Edge.Top)] do
    let own = current |> Option.exists (fun (g,_) -> g="G")
    let mutable homeQueried = false
    let decision = ownWindowPointerRoute current own (Some ("J",Edge.Left)) (fun () -> homeQueried <- true; Some ("G",Edge.Left))
    equal "foreign strip wins over empty home below anchor" (EnterForeign ("J",Edge.Left)) decision
    equal "foreign hit avoids home walk" false homeQueried

let released = DragModel(ordered,[1;2],1)
released.Release(500,400)
equal "release in center stays floating" [1;2] (released.Floating |> List.map (fun t -> t.id))
equal "release in center parks" 1 released.Parks
let returned = DragModel(ordered,[1;2],1)
returned.Pointer(1100,400)
returned.Pointer(500,400)
equal "return directly to center stays floating" [1;2] (returned.Floating |> List.map (fun t -> t.id))
returned.Pointer(500,-1)
equal "return to band restores membership" [] returned.Floating
equal "center return restores block" [1;2] returned.Block
// Production hover clock: stationary ticks, slop, target changes, cancellation.
let mutable hover = None
let step now target point =
    let next, fire = dragHoverStep now 4 target point hover
    hover <- next
    fire
equal "hover starts without activation" false (step 0L (Some "G-body") (10,10))
equal "passing target never raises" false (step 250L (Some "H-strip") (10,10))
equal "hover delay not elapsed" false (step 549L (Some "H-strip") (10,10))
equal "stationary tick raises once" true (step 550L (Some "H-strip") (10,10))
equal "continued hover does not raise repeatedly" false (step 900L (Some "H-strip") (11,11))
equal "movement resets dwell" false (step 950L (Some "H-strip") (20,20))
equal "new dwell waits" false (step 1249L (Some "H-strip") (20,20))
equal "new dwell fires" true (step 1250L (Some "H-strip") (20,20))
equal "leaving cancels candidate" false (step 1300L None (20,20))
equal "cancellation cleared" None hover
for reason in ["Esc"; "capture loss"; "release"] do
    hover <- None
    step 0L (Some "H-strip") (20,20) |> ignore
    let mutable epoch = 1
    let mutable ended = false
    let mutable front = "title-1"
    let oldEpoch = epoch
    let apply() = if not ended && epoch=oldEpoch then front <- "title-2"
    equal "scheduled hover ready" true (step 300L (Some "H-strip") (20,20))
    ended <- true
    epoch <- epoch+1
    apply()
    equal (reason+" rejects queued raise") "title-1" front
// A visit remembers the old front across H's edges, restores on departure,
// and keeps the previewed front only on an accepted drop.
for commit in [false;true] do
    let mutable front, saved = "title-1", Some "title-1"
    let mutable state = None
    let tick now =
        let next, fire = dragHoverStep now 4 (Some "H-strip") (0,0) state
        state <- next
        if fire then front <- "title-2"
    tick 0L
    tick 299L
    equal "preview not raised early" "title-1" front
    tick 300L
    equal "pivot preview raised" "title-2" front
    equal "H top to left does not exit" false (exitBeforeStripChange (fun (g,_) (h,_) -> g=h) (Some("H",Edge.Top)) ("H",Edge.Left))
    if not commit then front <- saved.Value
    saved <- None
    equal "visit front restoration" (if commit then "title-2" else "title-1") front
    equal "visit snapshot disposed" None saved
equal "restore extra preserves unrelated reorder" [3;4;2;1] (ownWindowRestoreOrder [1;2;3;4] ((=)4) [3;2;4;1])
equal "full cancel restores original order" [1;2;3;4] (ownWindowRestoreOrder [1;2;3;4] (fun _ -> true) [4;3;2;1])
equal "restore ignores closed tabs" [1;3;4] (ownWindowRestoreOrder [1;2;3;4] (fun _ -> true) [4;3;1])
// Destination lifecycle with native Z order represented by a list, front first.
// Unlike the earlier model, snapshots start empty and are taken on entry.
for owner in ["G"; "H"] do
    for selected in [[2]; [2;3;5]] do
        for hoverFirst in [false;true] do
            for outcome in ["drop"; "Esc"; "capture loss"; "leave"] do
                let mutable z = [1;2;3;5]
                let mutable saved = None
                let mutable explicitSelection = Set.empty
                let mutable captured = true
                let mutable previewRaised = false
                let mutable committed = false
                let events = ResizeArray<string>()
                let raise id = z <- id :: (z |> List.filter ((<>) id))
                let enter() = saved <- dragRememberFront saved (List.tryHead z)
                enter()
                equal "G and H save before arrival" (Some 1) saved
                // Body hover has put the destination ABOVE the arriving pivot.
                raise 1
                if hoverFirst then
                    raise 2
                    previewRaised <- true
                enter() // Direct H top -> left must preserve the first snapshot.
                equal "same-group edge movement keeps first front" (Some 1) saved
                let pending = System.Collections.Generic.Queue<unit -> unit>()
                if outcome = "drop" then
                    captured <- false
                    events.Add "release"
                    pending.Enqueue(fun () -> committed <- true; events.Add "drop")
                    pending.Enqueue(fun () ->
                        completeDragDrop
                            (fun pivot ->
                                equal "activation after capture release" false captured
                                equal "activation after placement commit" true committed
                                events.Add "activate"
                                raise pivot
                                explicitSelection <- explicitSelection.Remove pivot)
                            (fun tab ->
                                events.Add "select"
                                if tab <> List.head z then explicitSelection <- explicitSelection.Add tab)
                            2 selected)
                elif outcome <> "leave" then
                    if previewRaised || owner="G" then saved |> Option.iter raise
                    saved <- None
                    captured <- false
                while pending.Count>0 do pending.Dequeue()()
                equal "final front after drop, leave or rollback"
                    (if outcome="drop" || (outcome="leave" && hoverFirst) then 2 else 1) (List.head z)
                if outcome="drop" then
                    equal "implicit front plus explicit selection" (Set.ofList selected) (explicitSelection.Add(List.head z))
                    equal "release/commit/activation order" ["release";"drop";"activate"] (events |> Seq.take 3 |> Seq.toList)
                else equal "cancel never activates" [] (List.ofSeq events)
// Queued hover validity includes movement before its next timer tick, even
// when the current pointer still hits the same large body window.
let valid ended epoch capture button escape point sameHit =
    dragHoverRequestValid ended epoch 7L capture button escape 4 (10,10) point sameHit
for ended,epoch,capture,button,escape,point,sameHit,expected in
    [false,7L,true,true,false,(10,10),true,true
     true,7L,true,true,false,(10,10),true,false
     false,8L,true,true,false,(10,10),true,false
     false,7L,false,true,false,(10,10),true,false
     false,7L,true,false,false,(10,10),true,false
     false,7L,true,true,true,(10,10),true,false
     false,7L,true,true,false,(15,10),true,false
     false,7L,true,true,false,(10,10),false,false] do
    equal "queued hover rejects changed native conditions" expected (valid ended epoch capture button escape point sameHit)
let before,_ = dragHoverStep 0L 4 (Some 1) (10,10) None
let fired,_ = dragHoverStep 300L 4 (Some 1) (10,10) before
let moved,_ = dragHoverStep 301L 4 (Some 1) (20,10) fired
equal "moving invalidates fired epoch before next dwell" true (moved <> fired)
for inStrip,inMargin,foreign,below,own,desktop,outside,expected in
    [true,true,false,true,false,false,false,true
     true,true,false,false,true,false,false,false
     false,true,false,false,false,false,true,true
     false,true,true,false,false,false,true,false
     false,true,false,false,false,false,false,false
     false,true,false,false,true,false,false,true
     false,true,false,false,false,true,false,true
     false,false,false,false,false,true,true,false] do
    equal "strip visibility and taskbar tolerance" expected (dragStripKeeps inStrip inMargin foreign below own desktop outside)
// A replacement stays behind the departing window, below pre-existing cover.
let zBefore = [9;2;8;1]
let replacement = zBefore |> List.filter ((<>) 1) |> List.collect (fun h -> if h=2 then [h;1] else [h])
equal "source replacement preserves external cover" [9;2;1;8] replacement
printfn "OwnWindowDrag: %d checks passed" checks

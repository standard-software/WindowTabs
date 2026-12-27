#r "../../Newtonsoft.Json.dll"
#load "TabOrder.fs"
#load "SavedTabState.fs"
#load "SnapGeometry.fs"
#load "TabBehaviorPolicy.fs"
#load "TabEdges.fs"
#load "AppPath.fs"
#load "StoreAppPolicy.fs"
#load "RestorePosition.fs"
#load "SavedSession.fs"
open System
open Newtonsoft.Json.Linq
open Bemo
open Bemo.TabEdges
let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let empty = Set.empty<Edge>
for edge in priority do
    let centered = setCentered empty edge true
    equal "state enabled" true (isCentered centered edge)
    equal "empty edge retains state" centered (setCentered centered edge true)
    equal "explicit exit" empty (setCentered centered edge false)
    equal "individual forbidden" false (canAlignTabs centered [edge])
    equal "mixed selection forbidden" false (canAlignTabs centered priority)
    for other in priority |> List.filter ((<>) edge) do
        equal "other edge unchanged" false (isCentered centered other)
        equal "other selection allowed" true (canAlignTabs centered [other])
    let tabs = [placed 1 edge AlignStart true; placed 2 edge AlignStart false; placed 3 edge AlignEnd true; placed 4 edge AlignEnd false]
    let ordered = normalizeWithCentered centered tabs
    equal "stable pin partition" [1;3;2;4] (ordered |> List.map (fun t -> t.id))
    equal "hidden alignment retained" [AlignStart;AlignEnd;AlignStart;AlignEnd] (ordered |> List.map (fun t -> t.align))
    equal "idempotent normalization" ordered (normalizeWithCentered centered ordered)
    equal "legacy order" (normalize tabs) (normalizeWithCentered empty tabs)
    let zones = ordered |> List.map (fun t -> t.id, zoneWithCentered centered edge t.align t.pinned) |> Map.ofList
    let added = TabOrder.addTab 5 (rank edge * 4 + 1) None (fun id -> zones.[id]) [1;3;2;4]
    equal "arrival at unpinned end" [1;3;2;4;5] added
    let moved = moveIntoStripWithCentered centered edge [4] 0 None ordered
    equal "smart pin enters leading partition" true (moved |> List.find (fun p -> p.id = 4) |> fun p -> p.pinned)
    equal "drop keeps compatibility alignment" AlignEnd (moved |> List.find (fun p -> p.id = 4) |> fun p -> p.align)
    equal "drop order" [4;1;3;2] (moved |> List.map (fun p -> p.id))
    for mode in ["nochange";"change";"always"] do
        for direction in ["left";"right";"top";"bottom";"topleft";"bottomright"] do
            let aligns = priority |> List.map (fun e -> e, AlignStart)
            let expected = snapRealignMode mode direction aligns
            equal "centered snap follows the same axis" expected (snapRealignWithCentered centered mode direction aligns)
// All snap policies and axes, including visually uniform centered mixed tabs.
for edge in priority do
 for mode in ["nochange"; "change"; "always"] do
  for centeredState, mixed in [false,false; false,true; true,false; true,true] do
   for direction in ["left";"right";"top";"bottom";"topleft";"topright";"bottomleft";"bottomright";"center";"maximize";"unknown"] do
    for prefix in ["";"snap"] do
     let centered = if centeredState then Set.ofList priority else Set.empty
     let tabs = [edge, AlignStart; edge, (if mixed then AlignEnd else AlignStart)]
     let desired =
        if runsHorizontally edge then
            match direction with
            | "left" | "topleft" | "bottomleft" -> Some AlignStart
            | "right" | "topright" | "bottomright" -> Some AlignEnd
            | _ -> None
        else
            match direction with
            | "top" | "topleft" | "topright" -> Some AlignStart
            | "bottom" | "bottomleft" | "bottomright" -> Some AlignEnd
            | _ -> None
     let expected =
        if mode = "nochange" || (mode = "change" && mixed && not centeredState) then []
        else desired |> Option.map (fun align -> edge, align) |> Option.toList
     let changed = snapRealignWithCentered centered mode (prefix + direction) tabs
     equal "snap policy and axis matrix" expected changed
     let remaining = centeredAfterSnap centered changed
     equal "only affected centered edge exits" (if expected.IsEmpty then centered else Set.remove edge centered) remaining
     equal "unsnap does not restore center" remaining (centeredAfterSnap remaining (snapRealignWithCentered remaining mode "center" tabs))
     let saved = JObject()
     SavedTabState.writeCenteredTabEdges (centeredNames remaining) saved
     equal "post-snap center persists" remaining (saved |> SavedTabState.groupCenteredTabEdges |> centeredFromNames)
for count in [1;3;20] do
 for available in [20.0;199.0;800.0] do
  for pinLength in [30.0;61.5] do
   for overlap in [-8.0;0.0;18.0] do
    let lengths = {stripLength=available; tabOverlap=overlap; pinnedLength=pinLength; unpinnedLength=100.5}
    let strip = [for id in 1..count -> {tab=id; tabAlign=(if id%2=0 then AlignEnd else AlignStart); tabPinned=(id=1)}]
    let starts = tabStartsWithCentered true lengths strip
    let occupied = pinLength + float(count-1)*(100.5-overlap)
    let origin = centeredOrigin available occupied
    equal "nonnegative origin" (int origin) (snd starts.Head)
    for id, at in starts do
        let offset = if id=1 then 0.0 else pinLength-overlap + float(id-2)*(100.5-overlap)
        equal "single rounded coordinate" (int(origin+offset)) at
    equal "legacy geometry" (tabStartsAt lengths strip) (tabStartsWithCentered false lengths strip)
    for at in [-100;0;100;900] do
        let index, align = dropPositionWithCentered true lengths strip [] 1 at
        equal "drop cannot switch sides" AlignStart align
        equal "drop bounded" true (index>=0 && index<count)
for names in [[];["Top"];["Left";"Bottom"];["Top";"Left";"Right";"Bottom"]] do
    let group = JObject()
    SavedTabState.writeCenteredTabEdges names group
    equal "codec round trip" names (SavedTabState.groupCenteredTabEdges (JObject.Parse(group.ToString())))
    equal "default omitted" (not names.IsEmpty) (group.Property("centeredTabEdges") <> null)
    equal "state names round trip" names (centeredFromNames names |> centeredNames)
    let tab = SavedTabState.ofJson (JObject.Parse("{\"hwnd\":1}")) |> Option.get
    let g : SavedSession.GroupToSave =
        {stripOrder=[IntPtr 1];mirrorOrder=[];seeds=[];tabBarVisibility=None; toolbarPosition = None;centeredTabEdges=names;tabPosition=None;snapMargin=None;lockPosition=None;desktop=None}
    let saved = SavedSession.write (fun _ -> Some tab) [g]
    let read = SavedSession.read (JArray.Parse(saved.ToString()))
    equal "session read" names read.Head.centeredTabEdges
    let planned = SavedSession.plan (DateTime(2026,1,1)) 30.0 8.0 read []
    equal "delayed restore plan" names planned.Head.centeredTabEdges
for raw in ["{}";"[]";"{\"centeredTabEdges\":true}";"{\"centeredTabEdges\":[null,3,{},\"other\"]}"] do
    equal "old or malformed input" [] (SavedTabState.groupCenteredTabEdges (JToken.Parse raw))
equal "duplicates and unknown edges" ["Top";"Left"] (SavedTabState.groupCenteredTabEdges (JToken.Parse "{\"centeredTabEdges\":[\"Left\",\"Top\",\"Left\",\"other\"]}"))
printfn "%d checks passed" checks

let otherEdgeTabs = [placed 1 Edge.Top AlignEnd true; placed 2 Edge.Top AlignStart true; placed 3 Edge.Left AlignStart false; placed 4 Edge.Left AlignEnd false]
let movedOther = moveIntoStripWithCentered (Set.singleton Edge.Top) Edge.Left [4] 0 (Some AlignStart) otherEdgeTabs
equal "drop on other edge keeps centered order" [1;2] (movedOther |> List.filter(fun p -> p.edge=Edge.Top) |> List.map(fun p -> p.id))
printfn "%d total checks passed" checks

let orderedIds = [IntPtr 1;IntPtr 3;IntPtr 2;IntPtr 4]
let stateOf h =
    let n = int h
    Some {SavedTabState.ofHwnd h with isPinned=(n=1 || n=3);align=Some(if n<=2 then SavedTabState.AlignLeft else SavedTabState.AlignRight)}
let saveGroup : SavedSession.GroupToSave =
    {stripOrder=orderedIds;mirrorOrder=[];seeds=[];tabBarVisibility=None; toolbarPosition = None;centeredTabEdges=["Top";"Left"];tabPosition=None;snapMargin=None;lockPosition=None;desktop=None}
let roundTrip = SavedSession.write stateOf [saveGroup] |> fun json -> SavedSession.read (JArray.Parse(json.ToString()))
equal "mixed compatibility alignments keep saved central order" orderedIds (roundTrip.Head.windows |> List.map(fun t -> t.hwnd))
let seed : SavedSession.PendingTab = {tab=stateOf(IntPtr 1) |> Option.get;rank=0;isRestoreSeed=true}
let waiting = {saveGroup with stripOrder=[];seeds=[seed]}
let waitingRead = SavedSession.write (fun _ -> None) [waiting] |> SavedSession.read
equal "seed-only group keeps empty centered edges" ["Top";"Left"] waitingRead.Head.centeredTabEdges
printfn "%d total checks passed" checks

// Centering and toolbar overrides remain independent during seed-only saves.
for position in None :: (SavedTabState.toolButtonPositions |> List.map Some) do
    let group = { waiting with toolbarPosition=position; tabBarVisibility=Some false }
    let restored = SavedSession.write (fun _ -> None) [group] |> SavedSession.read
    equal "waiting centered group toolbar round trip" position restored.Head.toolbarPosition
    equal "toolbar preserves centered edges" group.centeredTabEdges restored.Head.centeredTabEdges
    equal "toolbar preserves hidden tab bar" (Some false) restored.Head.tabBarVisibility
printfn "%d total checks passed" checks

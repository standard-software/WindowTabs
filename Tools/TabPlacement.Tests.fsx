// TestRuntime: Framework
// Pure settings decisions only; no application entry point or desktop access.
#r "Newtonsoft.Json.dll"
#r "FSharp.PowerPack.dll"
#r "WindowTabs.exe"
open Newtonsoft.Json.Linq
open Bemo
open Bemo.TabEdges
open Bemo.TabEdgeSettings
let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
let legacy root edge =
    if edge = Edge.Top then TabBehaviorPolicy.loadTabPosition (root |> fun (r:JObject) -> Option.ofObj r.["TabPositionByDefault"] |> Option.map string)
    else alignName (edgeLayout root edge).defaultAlign
for edge in priority do
    let empty = JObject()
    let fallback = if edge = Edge.Top then "End" else "Start"
    equal "missing placement" fallback (placementOf empty edge)
    equal "missing center" Set.empty (initialCenteredEdges empty)
    for value in ["Start"; "End"; "TopLeft"; "TopRight"] do
        let root = JObject()
        if edge = Edge.Top then root.["TabPositionByDefault"] <- JValue(if value = "Start" then "TopLeft" elif value = "End" then "TopRight" else value)
        else writeString root edge "tabAlignment" value
        let expected = if value = "Start" || value = "TopLeft" then "Start" else "End"
        equal "legacy alignment" expected (placementOf root edge)
    for index, mode in List.indexed placementChoices do
        equal "combo order" mode ["Start"; "Center"; "End"].[index]
        for previous in ["Start"; "End"] do
            let root = withPlacement empty edge previous
            let before = root.ToString()
            let result = withPlacement root edge mode
            equal "pure update" before (root.ToString())
            equal "placement roundtrip" mode (placementOf (JObject.Parse(result.ToString())) edge)
            equal "saved placement" mode (string result.[edgeKey edge].["tabPlacement"])
            equal "new group center" (if mode = "Center" then Set.singleton edge else Set.empty) (initialCenteredEdges result)
            equal "retained tab alignment" (if mode = "Center" then legacy root edge elif mode = "End" then "TopRight" else "TopLeft") (legacy result edge)
            let reset = withPlacement result edge previous
            equal "unselected center" Set.empty (initialCenteredEdges reset)
    for token in [JValue("unknown") :> JToken; JValue(3) :> JToken; JValue(null: obj) :> JToken] do
        let root = JObject()
        writeString root edge "tabPlacement" "Center"
        root.[edgeKey edge].["tabPlacement"] <- token
        equal "unreadable placement" fallback (placementOf root edge)
    for mode in placementChoices do
        let root = withPlacement empty edge mode
        let align = if legacy root edge = "TopRight" then AlignEnd else AlignStart
        let result = copyOppositeValues root edge {noValues with align=Some align}
        let destination = match edge with Edge.Top -> Edge.Bottom | Edge.Bottom -> Edge.Top | Edge.Left -> Edge.Right | Edge.Right -> Edge.Left
        equal "copy placement" mode (placementOf result destination)
        equal "copy retained alignment" (legacy root edge) (legacy result destination)
let allCentered = priority |> List.fold (fun root edge -> withPlacement root edge "Center") (JObject())
equal "four centered defaults" (Set.ofList priority) (initialCenteredEdges allCentered)
// Every placement transition updates only its edge, including remembered overrides.
for edge in priority do
    for previous in placementChoices do
        let before = withPlacement (JObject()) edge previous
        for next in placementChoices do
            let after = withPlacement before edge next
            let changes = placementChanges before after
            equal "effective transition" (if previous = next then [] else [(edge, next)]) changes
            for mask in 0..15 do
                let remembered = priority |> List.indexed |> List.choose (fun (i, e) -> if mask &&& (1 <<< i) <> 0 then Some e else None) |> Set.ofList
                let expected = if previous = next then remembered else setCentered remembered edge (next = "Center")
                equal "live and remembered edges" expected (applyPlacementChanges changes remembered)
                equal "saved names" expected (remembered |> centeredNames |> centeredFromNames |> applyPlacementChanges changes)
                equal "repeat is idempotent" expected (expected |> applyPlacementChanges changes)
            let unrelated = after.DeepClone() :?> JObject
            writeInt unrelated edge "tabHeight" 31
            equal "unrelated edit" [] (placementChanges after unrelated)
            equal "same selection" [] (placementChanges after (withPlacement after edge next))
        for destinationValue in placementChoices do
            let destination = match edge with Edge.Top -> Edge.Bottom | Edge.Bottom -> Edge.Top | Edge.Left -> Edge.Right | Edge.Right -> Edge.Left
            let root = withPlacement before destination destinationValue
            let copied = copyOppositeValues root edge {noValues with align=Some(if legacy root edge = "TopRight" then AlignEnd else AlignStart)}
            equal "opposite change only" (if previous = destinationValue then [] else [(destination, previous)]) (placementChanges root copied)
let allChanges = placementChanges (JObject()) allCentered
equal "all edges change" (priority |> List.map (fun edge -> edge, "Center")) allChanges
equal "all remembered edges" (Set.ofList priority) (applyPlacementChanges allChanges Set.empty)
equal "no edit preserves menu override" Set.empty (applyPlacementChanges (placementChanges allCentered allCentered) Set.empty)
for edge in priority do
    for enabled in [false; true] do
        let root = JObject.Parse("""{"SavedTabGroupsForRestart":[{"centeredTabEdges":["Top","Left"],"marker":1},{"marker":2},null]}""")
        let before = root.ToString()
        let result = withSavedPlacementChanges [(edge, if enabled then "Center" else "Start")] root
        equal "saved edit is pure" before (root.ToString())
        for index in [0; 1] do
            let original = root.["SavedTabGroupsForRestart"].[index]
            let updated = result.["SavedTabGroupsForRestart"].[index]
            let expected = original |> SavedTabState.groupCenteredTabEdges |> centeredFromNames |> fun edges -> setCentered edges edge enabled
            equal "saved snapshot update" expected (updated |> SavedTabState.groupCenteredTabEdges |> centeredFromNames)
            equal "other saved fields" (string original.["marker"]) (string updated.["marker"])
        equal "no transition leaves snapshot intact" before ((withSavedPlacementChanges [] root).ToString())
equal "missing saved snapshot" "{}" ((withSavedPlacementChanges [(Edge.Top, "Center")] (JObject())).ToString())
// Mixed explicit alignments and pins: every tab of the edited edge is replaced.
for changedEdge in priority do
    for previous in placementChoices do
        let root = withPlacement (JObject()) changedEdge previous
        for next in placementChoices do
            let changes = placementChanges root (withPlacement root changedEdge next)
            let tabs =
                [for edge in priority do
                    for pinned in [false; true] do
                        for alignment in [None; Some SavedTabState.AlignLeft; Some SavedTabState.AlignRight] do
                            yield {SavedTabState.ofHwnd System.IntPtr.Zero with
                                    edge=savedOfEdge edge; isPinned=pinned; align=alignment}]
            let updated = tabs |> List.map (applySavedTabPlacement changes)
            List.zip tabs updated |> List.iter (fun (before, after) ->
                let expected =
                    if previous = next || next = "Center" || edgeOfSaved before.edge <> changedEdge then before.align
                    else Some(if next = "Start" then SavedTabState.AlignLeft else SavedTabState.AlignRight)
                equal "all tabs including explicit overrides" expected after.align
                equal "pin and other tab fields preserved" before {after with align=before.align})
            for position in [None; Some "TopLeft"; Some "TopRight"] do
                let expected =
                    if previous = next || next = "Center" || changedEdge <> Edge.Top then position
                    else Some(if next = "Start" then "TopLeft" else "TopRight")
                equal "remembered group default" expected (applySavedGroupPosition changes position)
            let snapshot = JObject.Parse("""{"SavedTabGroupsForRestart":[{"windows":[{"tabEdge":"Left","tabAlignment":"TopRight","isPinned":true},{"tabAlignment":"TopLeft"},{"tabEdge":"Bottom"},{"tabEdge":"Right","tabAlignment":"TopLeft"}],"marker":1},[{"tabEdge":"Left","tabAlignment":"TopRight"},{"tabAlignment":"TopRight"}]]}""")
            let beforeJson = snapshot.ToString()
            let result = withSavedPlacementChanges changes snapshot
            equal "alignment snapshot edit is pure" beforeJson (snapshot.ToString())
            for index in [0;1] do
                let before = snapshot.["SavedTabGroupsForRestart"].[index]
                let after = result.["SavedTabGroupsForRestart"].[index]
                let windows (token:JToken) = if token.Type = JTokenType.Array then token :?> JArray else token.["windows"] :?> JArray
                Seq.zip (windows before) (windows after) |> Seq.iter (fun (a,b) ->
                    let edge = a.["tabEdge"] |> Option.ofObj |> Option.map string |> Option.bind SavedTabState.parseEdge |> Option.defaultValue SavedTabState.EdgeTop |> edgeOfSaved
                    let expected =
                        if previous = next || next = "Center" || edge <> changedEdge then string a.["tabAlignment"]
                        else if next = "Start" then "TopLeft" else "TopRight"
                    equal "object and legacy array saved alignment" expected (string b.["tabAlignment"])
                    equal "saved pin preserved" (string a.["isPinned"]) (string b.["isPinned"]))
printfn "TabPlacement: %d checks passed" checks

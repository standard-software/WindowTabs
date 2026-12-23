// Pure settings tests; no application, desktop or user settings are accessed.
#r "System.Drawing"
#r "../../Newtonsoft.Json.dll"
#load "SavedTabState.fs"
#load "TabBehaviorPolicy.fs"
#load "TabOrder.fs"
#load "SnapGeometry.fs"
#load "TabEdges.fs"
#load "TabShape.fs"
#load "TabEdgeSettings.fs"
open Newtonsoft.Json.Linq
open Bemo
open Bemo.TabEdges
open Bemo.TabEdgeSettings
let mutable checks = 0
let check name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
for mask in 1 .. 15 do
    let edges = priority |> List.indexed |> List.choose (fun (i, edge) -> if mask &&& (1 <<< i) <> 0 then Some edge else None)
    let allowed = allowedOf (let root = JObject() in writeListed root edges; root)
    for position in toolButtonPositions do
        let expectedEnabled = position = "none" || position = "first" || (edges |> List.exists (fun edge -> edgeName edge = position))
        let expected = if expectedEnabled then position else "first"
        check "availability" expectedEnabled (toolButtonPositionEnabled allowed position)
        check "fallback" expected (normalizeToolButtonPosition allowed position)
        check "idempotent" expected (normalizeToolButtonPosition allowed expected)
        let root = JObject()
        writeListed root edges
        root.["ToolButtonsPosition"] <- JValue(position.ToLowerInvariant())
        check "saved value read" expected (toolButtons root).position
        migrateToolButtons root
        check "migration effective value" expected (toolButtons root).position
        if not expectedEnabled then check "migration repairs stored edge" "first" (string root.["ToolButtonsPosition"])
        let migrated = root.ToString()
        migrateToolButtons root
        check "migration idempotent" migrated (root.ToString())
        writeToolButtons root { toolButtons root with position = position }
        check "save validates edge" expected (string root.["ToolButtonsPosition"])
        let overridePosition = inheritToolButtonOverride (Some position) |> Option.map (normalizeToolButtonPosition allowed)
        check "group override" (Some expected) overridePosition
        check "no override remains inherited" None (inheritToolButtonOverride None |> Option.map (normalizeToolButtonPosition allowed))
    for position in ["none"; "NONE"; "None"; "first"; "FIRST"; "First"; "invalid-1"; ""] do
        let root = JObject()
        root.["ToolButtonsPosition"] <- JValue(position)
        let before = (toolButtons root).position
        writeListed root edges
        check "edge edit preserves non-directional stored value" position (string root.["ToolButtonsPosition"])
        check "edge edit preserves non-directional effective value" before (toolButtons root).position
        let expectedEnabled = position <> "invalid-1" && position <> ""
        check "non-directional availability ignores case" expectedEnabled (toolButtonPositionEnabled allowed position)
    for edge in priority do
        for position in [edgeName edge; (edgeName edge).ToLowerInvariant(); (edgeName edge).ToUpperInvariant()] do
            let root = JObject()
            root.["ToolButtonsPosition"] <- JValue(position)
            writeListed root edges
            let expected = if List.contains edge edges then position else "first"
            check "edge edit repairs only disabled directions" expected (string root.["ToolButtonsPosition"])
    for index in 0 .. toolButtonPositions.Length - 1 do
        for direction in [-1; 1] do
            let candidates = if direction < 0 then [index-1 .. -1 .. 0] else [index+1 .. toolButtonPositions.Length-1]
            let expected = candidates |> List.tryFind (fun i -> toolButtonPositionEnabled allowed toolButtonPositions.[i]) |> Option.defaultValue index
            check "keyboard skips disabled choices" expected (nextToolButtonPositionIndex allowed index direction)
    for edge in edges do
        if edges.Length > 1 then
            let root = JObject()
            writeListed root edges
            writeToolButtons root { toolButtons root with position = edgeName edge }
            let remaining = edges |> List.filter ((<>) edge)
            writeListed root remaining
            check "disable resets global" "first" (string root.["ToolButtonsPosition"])
            writeListed root edges
            check "reenable does not restore old direction" "first" (toolButtons root).position
            let nextAllowed = allowedOf (let r = JObject() in writeListed r remaining; r)
            let oldSettings = toolButtons (let r = JObject() in writeListed r edges; writeToolButtons r { toolButtons r with position = edgeName edge }; r)
            let repairedGlobal = normalizeToolButtonPosition nextAllowed oldSettings.position
            let repairedOverride = Some(normalizeToolButtonPosition nextAllowed (edgeName edge))
            check "disabled group override stays first after settings refresh" (Some "first")
                (toolButtonOverrideAfterChange repairedGlobal (toolButtons root).position repairedOverride)
check "global position edit still clears override" None (toolButtonOverrideAfterChange "none" "Top" (Some "Left"))
check "unrelated edit keeps override" (Some "Left") (toolButtonOverrideAfterChange "none" "none" (Some "Left"))
printfn "PASS: %d toolbar edge checks" checks

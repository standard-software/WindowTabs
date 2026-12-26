namespace Bemo

open System
open Newtonsoft.Json.Linq

// The settings of the four edges as the settings file holds them, read
// without starting WindowTabs: TabEdgeSettings.Tests.fsx loads this file.
// The settings dialog (Appearance tab, EdgeSettingsPanel) writes them:
//
//   "TabEdges": ["Top", "Left"]
//       the edges tabs may use. Absent, empty or unreadable: the top edge
//       alone, which is the default and today's behaviour.
//   "TabEdgeLeft": { "tabHeight": 26, "tabMaxWidth": 200,
//                    "tabPinnedTabWidth": 40, "tabPinnedTabWidthIcon": true,
//                    "tabOverlap": 20, "tabShape": "Rounded vertical line",
//                    "tabAlignment": "TopLeft", "tabDirection": "outside",
//                    "tabText": "horizontal",
//                    "tabOutsideDistanceStart": 10, "tabOutsideDistanceEnd": 10,
//                    "tabInsideDistanceStart": 150, "tabInsideDistanceEnd": 150 }
//       one edge's own values, every one of them optional. The distances
//       are the panel's [top][bottom] on a left or right edge (8).
//
// The top edge keeps today's keys (TabAppearance, TabPositionByDefault,
// TabVerticalDirection), and the dialog goes on writing its values there,
// so that an older build reading the file finds the top edge as it left it:
// moving today's settings to the top edge (9) is reading them where they
// are. TabAppearance holds tabIndentNormal / tabIndentFlipped on the left,
// and tabIndentNormalRight / tabIndentFlippedRight on the right. An absent
// right key falls back to the corresponding left value when read.
module TabEdgeSettings =
    open TabEdges

    /// Raised on the dialog's thread after it has written any value kept
    /// here. The groups read the values again (TabStripDecorator); the top
    /// edge's appearance, alignment and direction go on arriving through
    /// today's notifications of those settings.
    let changed = Event<JObject>()

    [<Literal>]
    let allowedKey = "TabEdges"

    /// The edges this build draws a strip for: all four. An edge the file
    /// lists that a build does not draw is passed over, so that no tab is
    /// ever put where it cannot be seen, and a tab saved on such an edge
    /// comes back on the first allowed one (1-5).
    let drawnEdges = [ Edge.Top; Edge.Left; Edge.Right; Edge.Bottom ]

    /// "Top", "Left", "Right", "Bottom": the names a saved tab's edge is
    /// written with.
    let edgeName (edge: Edge) = SavedTabState.formatEdge (savedOfEdge edge)

    /// Read like a saved tab's edge, without regard to case.
    let parseEdgeName (s: string) = SavedTabState.parseEdge s |> Option.map edgeOfSaved

    /// The key of one edge's own values: "TabEdgeLeft" and so on.
    let edgeKey (edge: Edge) = "TabEdge" + edgeName edge

    [<Literal>]
    let addTabButtonKey = "addTabButton"

    [<Literal>]
    let closeAllButtonStartKey = "closeAllButtonStart"

    [<Literal>]
    let closeAllButtonEndKey = "closeAllButtonEnd"

    // Keys are read without regard to case, as the saved tabs' keys are.
    let private propertyOf (o: JObject) (key: string) =
        o.Properties()
        |> Seq.tryFind (fun p -> String.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun p -> p.Value)

    let private stringIn (o: JObject) (key: string) =
        match propertyOf o key with
        | Some(:? JValue as v) when v.Type = JTokenType.String -> Some(string v.Value)
        | _ -> None

    let private intIn (o: JObject) (key: string) =
        match propertyOf o key with
        | Some(:? JValue as v) when v.Type = JTokenType.Integer ->
            (try Some(Convert.ToInt32(v.Value)) with _ -> None)
        | _ -> None

    let private boolIn (o: JObject) (key: string) =
        match propertyOf o key with
        | Some(:? JValue as v) when v.Type = JTokenType.Boolean -> Some(unbox<bool> v.Value)
        | _ -> None

    let private namesIn (root: JObject) =
        match propertyOf root allowedKey with
        | Some(:? JArray as a) ->
            a
            |> Seq.choose (fun v ->
                match v with
                | :? JValue as j when j.Type = JTokenType.String -> parseEdgeName (string j.Value)
                | _ -> None)
            |> List.ofSeq
        | _ -> []

    /// The edges checked under "Tab position" as the file lists them, in
    /// priority order - the ones this build does not draw yet included, for
    /// the dialog shows what was checked. Nothing listed is the top edge.
    let listedOf (root: JObject) : Edge list =
        namesIn root |> TabEdges.allowedOf |> Option.map edgesOf |> Option.defaultValue [ Edge.Top ]

    /// The allowed edges. A name that is not an edge, a value that is not a
    /// string and an edge this build does not draw are passed over; nothing
    /// left, no key, or a key that is not a list, is the top edge alone.
    let allowedOf (root: JObject) : Allowed =
        namesIn root
        |> List.filter (fun e -> List.contains e drawnEdges)
        |> TabEdges.allowedOf
        |> Option.defaultValue topOnly

    /// One edge's values as the file has them; None where it has none (or
    /// one that cannot be read), and the edge's default is used.
    type EdgeValues = {
        hideMode: string option
        hideDelay: int option
        tabHeight: int option
        tabMaxWidth: int option
        tabPinnedTabWidth: int option
        tabPinnedTabWidthIcon: bool option
        tabOverlap: int option
        tabShape: string option
        align: Align option
        direction: Direction option
        text: SideText option
        textBottomInside: bool option
        outsideStart: int option
        outsideEnd: int option
        insideStart: int option
        insideEnd: int option
        addTabButton: bool option
        closeAllButtonStart: bool option
        closeAllButtonEnd: bool option
    }

    let noValues = {
        hideMode = None
        hideDelay = None
        tabHeight = None
        tabMaxWidth = None
        tabPinnedTabWidth = None
        tabPinnedTabWidthIcon = None
        tabOverlap = None
        tabShape = None
        align = None
        direction = None
        text = None
        textBottomInside = None
        outsideStart = None
        outsideEnd = None
        insideStart = None
        insideEnd = None
        addTabButton = None
        closeAllButtonStart = None
        closeAllButtonEnd = None
    }

    // "TopLeft" / "TopRight" as a saved tab writes them - the start and the
    // end of the strip, so top and bottom on a left strip - and the plain
    // words as well.
    let private parseAlign (s: string) =
        match s.ToLowerInvariant() with
        | "topleft" | "left" | "top" | "start" -> Some(AlignStart)
        | "topright" | "right" | "bottom" | "end" -> Some(AlignEnd)
        | _ -> None

    let private parseDirection (s: string) =
        match s.ToLowerInvariant() with
        | "outside" -> Some(Direction.Outside)
        | "inside" -> Some(Direction.AlwaysInside)
        | _ -> None

    let private parseText (s: string) =
        match s.ToLowerInvariant() with
        | "horizontal" -> Some(SideText.Horizontal)
        | "vertical" -> Some(SideText.Vertical)
        | _ -> None

    /// The values under "TabEdge<name>". Sizes must be above zero and the
    /// overlap not below it; anything else is as if it were not there.
    let valuesOf (root: JObject) (edge: Edge) : EdgeValues =
        match propertyOf root (edgeKey edge) with
        | Some(:? JObject as o) ->
            let positive key = intIn o key |> Option.filter (fun n -> n > 0)
            let distance key = intIn o key |> Option.filter (fun n -> n >= 0)
            { hideMode = stringIn o "hideTabsWhenDownByDefault"
              hideDelay = distance "hideTabsDelayMilliseconds"
              tabHeight = positive "tabHeight"
              tabMaxWidth = positive "tabMaxWidth"
              tabPinnedTabWidth = positive "tabPinnedTabWidth"
              tabPinnedTabWidthIcon = boolIn o "tabPinnedTabWidthIcon"
              tabOverlap = intIn o "tabOverlap" |> Option.filter (fun n -> n >= 0)
              tabShape = stringIn o "tabShape"
              textBottomInside = boolIn o "tabTextBottomInside"
              align = stringIn o "tabAlignment" |> Option.bind parseAlign
              direction = stringIn o "tabDirection" |> Option.bind parseDirection
              text = stringIn o "tabText" |> Option.bind parseText
              outsideStart = distance "tabOutsideDistanceStart"
              outsideEnd = distance "tabOutsideDistanceEnd"
              insideStart = distance "tabInsideDistanceStart"
              insideEnd = distance "tabInsideDistanceEnd"
              addTabButton = boolIn o addTabButtonKey
              closeAllButtonStart = boolIn o closeAllButtonStartKey
              closeAllButtonEnd = boolIn o closeAllButtonEndKey }
        | _ -> noValues

    /// Whether an edge's strip shows the add-tab button (AddTabButton). Kept
    /// under "TabEdge<name>" for every edge, the top one included - the key
    /// is new, so there is no older place to keep reading it from. Where the
    /// file has no value every edge shows the button.
    let addTabButton (root: JObject) (edge: Edge) =
        defaultArg (valuesOf root edge).addTabButton true

    /// One toolbar preference; legacy per-edge values are deliberately ignored.
    let showTitleBar (root: JObject) =
        match propertyOf root "TitleBar" with
        | Some(:? JObject as o) -> defaultArg (boolIn o "show") true
        | _ -> true

    /// Keep the drag preference independent of tab-bar visibility.
    let titleBarDragSnap (root: JObject) =
        match propertyOf root "TitleBar" with
        | Some(:? JObject as o) -> defaultArg (boolIn o "dragSnap") true
        | _ -> true

    [<Literal>]
    let closeAllModeKey = "CloseAllTabsButtonMode"

    [<Literal>]
    let snapButtonMoveCursorKey = "SnapButtonMoveCursor"

    // Read on each snap; legacy fade and unknown values select image.
    let snapAnimationChoices = ["image"; "window"; "none"]
    let normalizeSnapAnimation value =
        if List.contains value snapAnimationChoices then value else "image"
    let snapAnimation (root: JObject) =
        stringIn root "SnapAnimation" |> Option.defaultValue "image" |> normalizeSnapAnimation

    /// Missing or invalid values preserve the original cursor-follow behavior.
    let snapButtonMoveCursor (root: JObject) =
        defaultArg (boolIn root snapButtonMoveCursorKey) true

    type CloseAllMode = Confirm | Immediate

    let closeAllModeChoices = [ "confirm", Confirm; "immediate", Immediate ]

    /// Keep the confirmation preference even while the button is hidden.
    /// Missing or invalid values require confirmation.
    let closeAllConfirmation (root: JObject) =
        stringIn root closeAllModeKey
        |> Option.bind (fun name ->
            closeAllModeChoices |> List.tryFind (fun (n, _) -> String.Equals(n, name, StringComparison.OrdinalIgnoreCase)))
        |> Option.map snd
        |> Option.defaultValue Confirm

    type CloseAllEdge = { atStart: bool; atEnd: bool }

    /// Each end is independent; legacy global positions are never read.
    let closeAllSettings (root: JObject) : Map<Edge, CloseAllEdge> =
        priority |> List.map (fun edge ->
            let values = valuesOf root edge
            edge, { atStart = defaultArg values.closeAllButtonStart false
                    atEnd = defaultArg values.closeAllButtonEnd (edge = Edge.Top) }) |> Map.ofList

    let closeAllPositions (root: JObject) =
        closeAllSettings root |> Map.toList |> List.collect (fun (edge, setting) ->
            [ if setting.atStart then yield edge, true
              if setting.atEnd then yield edge, false ]) |> Set.ofList

    type ToolButtons = {
        position: string
        groupMenu: bool
        settingsButton: bool
        snapLeftButton: bool
        snapRightButton: bool
        snapUpButton: bool
        snapDownButton: bool
        snapTopLeftButton: bool
        snapTopRightButton: bool
        snapBottomLeftButton: bool
        snapBottomRightButton: bool
        snapMaximizeButton: bool
        snapPanelButton: bool
        closeAll: bool
        hideGroupItems: bool
    }

    let toolButtonPositions = SavedTabState.toolButtonPositions
    /// Non-directional choices remain available regardless of the enabled edges.
    let toolButtonPositionEnabled allowed position =
        match parseEdgeName position with
        | Some edge -> TabEdges.isAllowed allowed edge
        | None -> String.Equals(position, "none", StringComparison.OrdinalIgnoreCase) ||
                  String.Equals(position, "first", StringComparison.OrdinalIgnoreCase)

    let normalizeToolButtonPosition allowed position =
        if toolButtonPositionEnabled allowed position then position else "first"

    /// Move through enabled choices without wrapping at the ends of the list.
    let nextToolButtonPositionIndex allowed current direction =
        let step = if direction < 0 then -1 else 1
        let rec find index =
            if index < 0 || index >= toolButtonPositions.Length then current
            elif toolButtonPositionEnabled allowed toolButtonPositions.[index] then index
            else find (index + step)
        find (current + step)

    /// Keep the final checked choice selected; support any number of choices.
    let toolButtonChecksEnabled visible checks =
        let checkedCount = checks |> List.filter id |> List.length
        checks |> List.map (fun isChecked -> visible && not (isChecked && checkedCount = 1))

    /// Repair empty content on read without changing position or writing settings.
    let restoreDefaultToolButton settings =
        if settings.groupMenu || settings.settingsButton || settings.snapLeftButton || settings.snapRightButton || settings.snapUpButton || settings.snapDownButton || settings.snapTopLeftButton || settings.snapTopRightButton || settings.snapBottomLeftButton || settings.snapBottomRightButton || settings.snapMaximizeButton || settings.snapPanelButton || settings.closeAll then settings else { settings with closeAll = true }
    let inheritToolButtonOverride position =
        position |> Option.filter (fun value -> List.contains value toolButtonPositions)
    let snapCursorEnabled settings =
        settings.position <> "none" && (settings.snapLeftButton || settings.snapRightButton || settings.snapUpButton || settings.snapDownButton || settings.snapTopLeftButton || settings.snapTopRightButton || settings.snapBottomLeftButton || settings.snapBottomRightButton || settings.snapMaximizeButton)

    let menuEnabled settings = settings.position <> "none" && settings.groupMenu
    let closeEnabled settings = settings.position <> "none" && settings.closeAll

    [<Literal>]
    let toolButtonItemsKey = "ToolButtonItems"

    /// Missing items use their defaults; the old group menu and close choices are inherited.
    let toolButtons (root: JObject) =
        let allowed = allowedOf root
        let legacyClose = closeAllPositions root |> Set.exists (fun (edge, _) -> TabEdges.isAllowed allowed edge)
        let position =
            match stringIn root "ToolButtonsPosition" with
            | Some value -> toolButtonPositions |> List.tryFind (fun p -> String.Equals(p, value, StringComparison.OrdinalIgnoreCase)) |> Option.defaultValue "none"
            | None -> if legacyClose then "first" else "none"
        let items =
            match propertyOf root toolButtonItemsKey with
            | Some(:? JObject as value) -> value
            | _ -> JObject()
        let item key fallback = defaultArg (boolIn items key) fallback
        let inherited key fallback =
            if propertyOf root toolButtonItemsKey |> Option.isNone then
                defaultArg (boolIn root key) fallback
            else fallback
        let closeDefault = inherited "ToolButtonsCloseAll" legacyClose
        let menu = item "GroupMenu" (inherited "ToolButtonsGroupMenu" false)
        { position = normalizeToolButtonPosition allowed position; groupMenu = menu
          settingsButton = item "Settings" true
          snapLeftButton = item "SnapLeft" true
          snapRightButton = item "SnapRight" true
          snapUpButton = item "SnapUp" false
          snapDownButton = item "SnapDown" false
          snapTopLeftButton = item "SnapTopLeft" false
          snapTopRightButton = item "SnapTopRight" false
          snapBottomLeftButton = item "SnapBottomLeft" false
          snapBottomRightButton = item "SnapBottomRight" false
          snapMaximizeButton = item "SnapMaximize" false
          snapPanelButton = item "SnapPanel" true
          closeAll = item "CloseAll" closeDefault
          hideGroupItems = position <> "none" && menu && defaultArg (boolIn root "HideGroupItemsInTabMenu") true }
        |> restoreDefaultToolButton

    /// A group override is kept until the global position changes.
    let toolButtonOverrideAfterChange previousPosition nextPosition overridePosition =
        if previousPosition <> nextPosition then None else overridePosition

    /// Only changing global visibility clears a group visibility override.
    let titleBarOverrideAfterChange previous next overrideValue =
        if previous <> next then None else overrideValue

    let effectiveToolButtons settings overridePosition =
        { settings with position = defaultArg overridePosition settings.position }

    /// Only "first" follows occupied bands; explicit positions also use empty edges.
    let toolButtonEdge settings occupied =
        if settings.position = "first" then priority |> List.tryFind (fun edge -> Set.contains edge occupied)
        else parseEdgeName settings.position

    /// Presentation and snap margins include the selected, allowed tool edge.
    /// Occupancy itself remains unchanged for ordering, selection and receivers.
    let edgeShown allowed settings occupied edge =
        isAllowed allowed edge &&
        (Set.contains edge occupied || toolButtonEdge settings occupied = Some edge)

    let shownEdges allowed settings occupied =
        priority |> List.filter (edgeShown allowed settings occupied)

    /// Exports can notify without a value change; top-only placement already has listeners.
    let shownEdgesNeedPlacement allowed previous current =
        not (isTopOnly allowed) && previous <> current

    /// Keep the legacy top-only snap path unless an explicit side needs room.
    let useTopOnlySnap allowed settings occupied ofGroup freshGroup =
        let legacy =
            if freshGroup then firstAllowed allowed = Edge.Top
            else TabEdges.useTopOnlySnap allowed occupied ofGroup
        let explicitEdge = toolButtonEdge settings Set.empty |> Option.filter (isAllowed allowed)
        legacy && (explicitEdge.IsNone || explicitEdge = Some Edge.Top)

    /// Only a disabled-to-enabled transition resets the dependent preference.
    let transitionToolButtons previous requested =
        { requested with hideGroupItems = menuEnabled requested && (if menuEnabled previous then requested.hideGroupItems else true) },
        (not (closeEnabled previous) && closeEnabled requested)

    let normalizeHideMode mode =
        match mode with
        | "never" | "down" | "doubleclick" -> mode
        | _ -> "doubleclick"

    /// Missing edge values follow the current top values without being saved.
    /// Mode and delay inherit independently; an explicit value always wins.
    let hideSettings (root: JObject) edge =
        let topMode =
            normalizeHideMode (defaultArg (stringIn root "HideTabsWhenDownByDefault")
                (if defaultArg (boolIn root "HideTabsWhenDownByDefault") false then "down" else "never"))
        let topDelay = defaultArg (intIn root "HideTabsDelayMilliseconds") 3000
        if edge = Edge.Top then topMode, topDelay
        else
            let values = valuesOf root edge
            normalizeHideMode (defaultArg values.hideMode topMode), defaultArg values.hideDelay topDelay

    /// Only enabled edges in delayed mode need a recent-z-order timer.
    /// The top-only path already owns its legacy timer.
    let recentHideEdges allowed (settings: Map<Edge, string * int>) =
        if TabEdges.isTopOnly allowed then []
        else TabEdges.edgesOf allowed |> List.filter (fun edge -> fst settings.[edge] = "down")

    /// An edge's layout: what the file sets, over what the edge starts from
    /// (newEdgeLayout for an edge other than the top). The text belongs to
    /// the left and right edges only.
    let layoutOf (values: EdgeValues) (start: EdgeLayout) =
        { start with
            defaultAlign = defaultArg values.align start.defaultAlign
            direction = defaultArg values.direction start.direction
            outsideDistance =
                (defaultArg values.outsideStart (fst start.outsideDistance),
                 defaultArg values.outsideEnd (snd start.outsideDistance))
            insideDistance =
                (defaultArg values.insideStart (fst start.insideDistance),
                 defaultArg values.insideEnd (snd start.insideDistance))
            text = start.text |> Option.map (fun t -> defaultArg values.text t) }

    /// The layout of an edge other than the top, from the file.
    let edgeLayout (root: JObject) (edge: Edge) = layoutOf (valuesOf root edge) (newEdgeLayout edge)

    // ---------------------------------------------------------- shapes --

    /// The shapes of a left or right strip written across (8): the ones
    /// whose sides stand across the strip - the three lines, turned, and
    /// the four boxes.
    let horizontalShapes =
        [ TabShape.rounded; TabShape.strong; TabShape.angular
          TabShape.rectangle; TabShape.roundedRectangle; TabShape.strongRoundedRectangle; TabShape.angularRectangle ]

    /// The shapes an edge's panel offers for its text: every shape, but the
    /// seven above for a left or right strip written across.
    let shapesFor (text: SideText option) =
        match text with
        | Some(SideText.Horizontal) -> horizontalShapes
        | _ -> TabShape.all

    /// What a shape becomes when the text no longer offers it (8): the
    /// rounded line written across, the S-curve written upwards.
    let fallbackShape (text: SideText option) =
        match text with
        | Some(SideText.Horizontal) -> TabShape.rounded
        | _ -> TabShape.scurve

    /// A shape the text offers: the shape itself, or the text's fallback.
    let shapeFor (text: SideText option) (shape: string) =
        let s = TabShape.normalize shape
        if List.contains s (shapesFor text) then s else fallbackShape text

    /// An edge's shape: the file's, if its text offers it; otherwise a left
    /// or right edge written across starts as the rounded line (8) and the
    /// rest as the program's default.
    let edgeShape (edge: Edge) (values: EdgeValues) (programDefault: string) =
        let text = (layoutOf values (newEdgeLayout edge)).text
        match values.tabShape, text with
        | Some(shape), _ -> shapeFor text shape
        | None, Some(SideText.Horizontal) -> TabShape.rounded
        | None, _ -> shapeFor text programDefault

    /// The values with the shape an edge is drawn with filled in.
    let withShape (edge: Edge) (programDefault: string) (values: EdgeValues) =
        { values with tabShape = Some(edgeShape edge values programDefault) }

    // --------------------------------------------------------- writing --

    // A key is written where the file already has it, whatever its case, so
    // that a value edited by hand is replaced rather than doubled.
    let private put (o: JObject) (key: string) (value: JToken) =
        match o.Properties() |> Seq.tryFind (fun p -> String.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)) with
        | Some(p) -> p.Value <- value
        | None -> o.Add(key, value)

    let private removeOldToolButtonItems (root: JObject) =
        let keys = [ "ToolButtonsGroupMenu"; "ToolButtonsSettings"; "ToolButtonsSnapLeft"; "ToolButtonsSnapRight"; "ToolButtonsSnapPanel"; "ToolButtonsCloseAll" ]
        root.Properties()
        |> Seq.filter (fun p -> keys |> List.exists (fun key -> String.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)))
        |> Seq.toList
        |> List.iter (fun p -> p.Remove())

    let private writeToolButtonItems (root: JObject) settings =
        let items = JObject()
        put items "GroupMenu" (JValue(settings.groupMenu))
        put items "Settings" (JValue(settings.settingsButton))
        put items "SnapLeft" (JValue(settings.snapLeftButton))
        put items "SnapRight" (JValue(settings.snapRightButton))
        put items "SnapUp" (JValue(settings.snapUpButton))
        put items "SnapDown" (JValue(settings.snapDownButton))
        put items "SnapTopLeft" (JValue(settings.snapTopLeftButton))
        put items "SnapTopRight" (JValue(settings.snapTopRightButton))
        put items "SnapBottomLeft" (JValue(settings.snapBottomLeftButton))
        put items "SnapBottomRight" (JValue(settings.snapBottomRightButton))
        put items "SnapMaximize" (JValue(settings.snapMaximizeButton))
        put items "SnapPanel" (JValue(settings.snapPanelButton))
        put items "CloseAll" (JValue(settings.closeAll))
        put root toolButtonItemsKey items
        removeOldToolButtonItems root

    let writeToolButtons (root: JObject) settings =
        put root "ToolButtonsPosition" (JValue(normalizeToolButtonPosition (allowedOf root) settings.position))
        writeToolButtonItems root settings
        put root "HideGroupItemsInTabMenu" (JValue(settings.hideGroupItems))

    let writeTitleBar (root: JObject) enabled =
        let section =
            match propertyOf root "TitleBar" with
            | Some(:? JObject as o) -> o
            | _ -> let o = JObject() in put root "TitleBar" o; o
        put section "show" (JValue(enabled: bool))

    let writeTitleBarDragSnap (root: JObject) enabled =
        let section =
            match propertyOf root "TitleBar" with
            | Some(:? JObject as o) -> o
            | _ -> let o = JObject() in put root "TitleBar" o; o
        put section "dragSnap" (JValue(enabled: bool))

    /// Materialize migration in memory; preserve unrelated stored preferences.
    let migrateToolButtons (root: JObject) =
        let settings = toolButtons root
        if propertyOf root "ToolButtonsPosition" |> Option.isNone ||
           (stringIn root "ToolButtonsPosition" |> Option.bind parseEdgeName
            |> Option.exists (fun edge -> not (TabEdges.isAllowed (allowedOf root) edge))) then
            put root "ToolButtonsPosition" (JValue(settings.position))
        if propertyOf root toolButtonItemsKey |> Option.isNone then
            writeToolButtonItems root settings
        removeOldToolButtonItems root

    /// Check the edges (the dialog keeps at least one checked).
    let writeListed (root: JObject) (edges: Edge list) =
        let names = priority |> List.filter (fun e -> List.contains e edges) |> List.map edgeName
        put root allowedKey (JArray(names |> List.map (fun n -> JValue(n) :> obj) |> Array.ofList))
        match stringIn root "ToolButtonsPosition" |> Option.bind parseEdgeName with
        | Some edge when not (TabEdges.isAllowed (allowedOf root) edge) ->
            put root "ToolButtonsPosition" (JValue("first"))
        | _ -> ()

    let writeSnapAnimation (root: JObject) value =
        put root "SnapAnimation" (JValue(normalizeSnapAnimation value))

    let writeSnapButtonMoveCursor (root: JObject) enabled =
        put root snapButtonMoveCursorKey (JValue(enabled: bool))

    let writeCloseAllMode (root: JObject) mode =
        let name = closeAllModeChoices |> List.find (fun (_, m) -> m = mode) |> fst
        put root closeAllModeKey (JValue(name))

    let private edgeObject (root: JObject) (edge: Edge) =
        match propertyOf root (edgeKey edge) with
        | Some(:? JObject as o) -> o
        | _ ->
            let o = JObject()
            put root (edgeKey edge) o
            o

    let writeInt (root: JObject) (edge: Edge) (key: string) (value: int) =
        put (edgeObject root edge) key (JValue(int64 value))

    let writeBool (root: JObject) (edge: Edge) (key: string) (value: bool) =
        put (edgeObject root edge) key (JValue(value))

    let writeString (root: JObject) (edge: Edge) (key: string) (value: string) =
        put (edgeObject root edge) key (JValue(value))

    /// Group placement is separate from the per-tab alignment retained for uncentering.
    let placementChoices = [ "Start"; "Center"; "End" ]

    let placementOf (root: JObject) edge =
        let stored =
            match propertyOf root (edgeKey edge) with
            | Some(:? JObject as o) -> stringIn o "tabPlacement"
            | _ -> None
        match stored with
        | Some "Center" -> "Center"
        | _ ->
            let align =
                if edge = Edge.Top then
                    if TabBehaviorPolicy.loadTabPosition (stringIn root "TabPositionByDefault") = "TopLeft" then AlignStart else AlignEnd
                else (edgeLayout root edge).defaultAlign
            if align = AlignStart then "Start" else "End"

    /// Published only by an explicit settings edit, never by loading saved state.
    let placementChanged = Event<(Edge * string) list>()

    /// Compare effective choices so unrelated edits preserve group overrides.
    let placementChanges before after =
        priority |> List.choose (fun edge ->
            let placement = placementOf after edge
            if placementOf before edge = placement then None
            else Some(edge, placement))

    /// Apply the same edge edits to live groups and remembered group state.
    let applyPlacementChanges changes centered =
        changes |> List.fold (fun edges (edge, placement) -> setCentered edges edge (placement = "Center")) centered

    /// Center preserves explicit per-tab alignment; only Start/End replace it.
    let placementAlignment changes edge =
        changes |> List.tryPick (fun (changedEdge, placement) ->
            if changedEdge <> edge then None
            else match placement with
                 | "Start" -> Some SavedTabState.AlignLeft
                 | "End" -> Some SavedTabState.AlignRight
                 | _ -> None)

    let applySavedTabPlacement changes (tab: SavedTabState.SavedTab) =
        match placementAlignment changes (edgeOfSaved tab.edge) with
        | Some align -> { tab with align = Some align }
        | None -> tab

    let applySavedGroupPosition changes position =
        match placementAlignment changes Edge.Top with
        | Some align -> Some(SavedTabState.formatAlign align)
        | None -> position

    /// Also update snapshots not loaded yet, such as startup while disabled.
    let withSavedPlacementChanges changes (root: JObject) =
        let result = root.DeepClone() :?> JObject
        if not (List.isEmpty changes) then
            match propertyOf result "SavedTabGroupsForRestart" with
            | Some(:? JArray as groups) ->
                for token in groups do
                    match token with
                    | :? JObject as group ->
                        let centered =
                            SavedTabState.groupCenteredTabEdges group
                            |> centeredFromNames |> applyPlacementChanges changes |> centeredNames
                        SavedTabState.writeCenteredTabEdges centered group
                        placementAlignment changes Edge.Top |> Option.iter (fun align ->
                            put group "tabPosition" (JValue(SavedTabState.formatAlign align)))
                    | _ -> ()
                    let windows =
                        match token with
                        | :? JArray as tabs -> Some tabs
                        | :? JObject as group ->
                            match propertyOf group "windows" with
                            | Some(:? JArray as tabs) -> Some tabs
                            | _ -> None
                        | _ -> None
                    windows |> Option.iter (fun tabs ->
                        for tab in tabs do
                            match tab with
                            | :? JObject as saved ->
                                let edge = stringIn saved SavedTabState.edgeKey |> Option.bind SavedTabState.parseEdge |> Option.defaultValue SavedTabState.EdgeTop
                                placementAlignment changes (edgeOfSaved edge) |> Option.iter (fun align ->
                                    put saved "tabAlignment" (JValue(SavedTabState.formatAlign align)))
                            | _ -> ())
            | _ -> ()
        result

    /// Changed defaults also clear the corresponding choices of groups not loaded
    /// yet, such as startup while disabled. Saved workspaces keep theirs.
    let withSavedGroupDefaults (before: JObject) (root: JObject) =
        let clearTabBar = titleBarOverrideAfterChange (showTitleBar before) (showTitleBar root) (Some true) |> Option.isNone
        // As in live groups, losing the edge to "first" is not a new choice.
        let previousPosition = normalizeToolButtonPosition (allowedOf root) (toolButtons before).position
        let clearToolbar = toolButtonOverrideAfterChange previousPosition (toolButtons root).position (Some "first") |> Option.isNone
        if not clearTabBar && not clearToolbar then root
        else
            let result = root.DeepClone() :?> JObject
            match propertyOf result "SavedTabGroupsForRestart" with
            | Some(:? JArray as groups) ->
                for token in groups do
                    match token with
                    | :? JObject as group ->
                        if clearTabBar then SavedTabState.writeTabBarVisibility None group
                        if clearToolbar then SavedTabState.writeToolbarPosition None group
                    | _ -> ()
            | _ -> ()
            result

    /// Defaults seed only new groups; saved or transferred group state replaces them.
    let initialCenteredEdges root =
        priority |> List.filter (fun edge -> placementOf root edge = "Center") |> Set.ofList

    /// Return a new settings tree, retaining the previous alignment when centering.
    let withPlacement (root: JObject) edge placement =
        let result = root.DeepClone() :?> JObject
        let mode = if List.contains placement placementChoices then placement else "Start"
        writeString result edge "tabPlacement" mode
        if mode <> "Center" then
            let align = if mode = "End" then "TopRight" else "TopLeft"
            if edge = Edge.Top then put result "TabPositionByDefault" (JValue(align))
            else writeString result edge "tabAlignment" align
        result

    /// The names the values are written with - read back by valuesOf.
    let alignName (align: Align) = match align with AlignStart -> "TopLeft" | AlignEnd -> "TopRight"
    let directionName (direction: Direction) =
        match direction with
        | Direction.Outside -> "outside"
        | Direction.AlwaysInside -> "inside"
    let textName (text: SideText) =
        match text with
        | SideText.Horizontal -> "horizontal"
        | SideText.Vertical -> "vertical"

    /// Return a copy with the requested appearance applied to the opposite edge.
    /// Side edges also copy text orientation so the shape stays valid.
    let copyOppositeValues (root: JObject) (sourceEdge: Edge) (source: EdgeValues) =
        let result = root.DeepClone() :?> JObject
        let destination =
            match sourceEdge with
            | Edge.Top -> Some Edge.Bottom
            | Edge.Left -> Some Edge.Right
            | Edge.Right -> Some Edge.Left
            | Edge.Bottom -> None
        destination |> Option.iter (fun edge ->
            for key, value in
                [ "hideTabsDelayMilliseconds", source.hideDelay
                  "tabHeight", source.tabHeight; "tabMaxWidth", source.tabMaxWidth
                  "tabPinnedTabWidth", source.tabPinnedTabWidth; "tabOverlap", source.tabOverlap
                  "tabOutsideDistanceStart", source.outsideStart; "tabOutsideDistanceEnd", source.outsideEnd
                  "tabInsideDistanceStart", source.insideStart; "tabInsideDistanceEnd", source.insideEnd ] do
                value |> Option.iter (writeInt result edge key)
            source.hideMode |> Option.iter (writeString result edge "hideTabsWhenDownByDefault")
            source.tabPinnedTabWidthIcon |> Option.iter (writeBool result edge "tabPinnedTabWidthIcon")
            if sourceEdge = Edge.Left || sourceEdge = Edge.Right then
                source.textBottomInside |> Option.iter (writeBool result edge "tabTextBottomInside")
                source.text |> Option.iter (fun text -> writeString result edge "tabText" (textName text))
            source.tabShape |> Option.iter (writeString result edge "tabShape")
            source.addTabButton |> Option.iter (writeBool result edge addTabButtonKey)
            source.align |> Option.iter (fun align -> writeString result edge "tabAlignment" (alignName align))
            source.direction |> Option.iter (fun direction -> writeString result edge "tabDirection" (directionName direction)))
        if sourceEdge = Edge.Bottom then
            source.hideMode |> Option.iter (fun v -> put result "HideTabsWhenDownByDefault" (JValue(v)))
            source.hideDelay |> Option.iter (fun v -> put result "HideTabsDelayMilliseconds" (JValue(v)))
            let appearance =
                match propertyOf result "TabAppearance" with
                | Some(:? JObject as existing) -> existing
                | _ ->
                    let created = JObject()
                    put result "TabAppearance" created
                    created
            for key, value in
                [ "tabHeight", source.tabHeight; "tabMaxWidth", source.tabMaxWidth
                  "tabPinnedTabWidth", source.tabPinnedTabWidth; "tabOverlap", source.tabOverlap
                  "tabIndentNormal", source.outsideStart; "tabIndentNormalRight", source.outsideEnd
                  "tabIndentFlipped", source.insideStart; "tabIndentFlippedRight", source.insideEnd ] do
                value |> Option.iter (fun n -> put appearance key (JValue(int64 n)))
            source.tabPinnedTabWidthIcon |> Option.iter (fun b -> put appearance "tabPinnedTabWidthIcon" (JValue(b)))
            source.tabShape |> Option.iter (fun s -> put appearance "tabShape" (JValue(s)))
            source.addTabButton |> Option.iter (writeBool result Edge.Top addTabButtonKey)
            source.align |> Option.iter (fun a -> put result "TabPositionByDefault" (JValue(alignName a)))
            source.direction |> Option.iter (fun d ->
                let mode = if d = Direction.AlwaysInside then TabBehaviorPolicy.verticalAlwaysDown else TabBehaviorPolicy.verticalAuto
                put result "TabVerticalDirection" (JValue(mode)))
        let destination =
            match sourceEdge with
            | Edge.Top -> Edge.Bottom | Edge.Bottom -> Edge.Top
            | Edge.Left -> Edge.Right | Edge.Right -> Edge.Left
        let placement =
            if placementOf root sourceEdge = "Center" then "Center"
            else
                source.align
                |> Option.map (fun align -> if align = AlignEnd then "End" else "Start")
                |> Option.defaultValue (placementOf root sourceEdge)
        withPlacement result destination placement

    /// A distance rounded to device pixels at the drawing scale.
    let scaledDistance (scale: float) (distance: int) = int (System.Math.Round(float distance * scale))

    /// An edge's distances at `scale`: (outside, inside), each (start, end)
    /// - [left][right] on the bottom edge, [top][bottom] on a left or right
    /// one (8, 10: each edge's values go through the DPI scale).
    let scaledDistances (scale: float) (layout: EdgeLayout) =
        let both (a, b) = scaledDistance scale a, scaledDistance scale b
        both layout.outsideDistance, both layout.insideDistance

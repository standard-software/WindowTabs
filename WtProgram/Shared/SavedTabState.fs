namespace Bemo

open System
open Newtonsoft.Json.Linq

// String values match other multi-choice settings. The old boolean remains
// readable by older releases; false always wins over a stale companion value.
module SnapTabMarginMode =
    let none = "none"
    let windowTabs = "windowtabs"
    let all = "all"
    let choices = [windowTabs,"SnapDetectionWindowTabs"; all,"SnapDetectionAll"]
    let normalize mode = if mode = all then all elif mode = windowTabs then windowTabs else none
    let enabled mode = normalize mode <> none
    let externalEnabled mode = normalize mode = all
    let ofLegacy enabled = if enabled then windowTabs else none
    // Detection is independent of margins; absent keys preserve released modes.
    let detection legacyMode stored =
        match stored with
        | Some value when value = all -> all
        | Some value when value = windowTabs -> windowTabs
        | _ -> if externalEnabled legacyMode then all else windowTabs
    let marginForDetection on detectionMode =
        if not on then none elif detectionMode = all then all else windowTabs
    // Keep an active mode separate from the effective legacy-compatible value.
    let preferred mode stored =
        if enabled mode then normalize mode
        elif stored = all then all
        else windowTabs
    let withEnabled on mode stored =
        if on then preferred mode stored else none
    let load legacy stored =
        match legacy with
        | Some false -> Some none
        | Some true -> Some (if stored = Some all then all else windowTabs)
        | None -> stored |> Option.filter (fun value -> [none; windowTabs; all] |> List.contains value)
    let readJson legacyKey modeKey (token: JToken) =
        let value key =
            match token with
            | :? JObject as obj ->
                obj.Properties() |> Seq.tryFind (fun p -> String.Equals(p.Name,key,StringComparison.OrdinalIgnoreCase))
                |> Option.map (fun p -> p.Value)
            | _ -> None
        let legacy = value legacyKey |> Option.bind (fun v -> if v.Type = JTokenType.Boolean then Some(unbox<bool>((v :?> JValue).Value)) else None)
        let stored = value modeKey |> Option.bind (fun v -> if v.Type = JTokenType.String then Some(unbox<string>((v :?> JValue).Value)) else None)
        load legacy stored
    let writeJson (legacyKey: string) (modeKey: string) mode (obj: JObject) =
        obj.[legacyKey] <- JValue(enabled mode)
        obj.[modeKey] <- JValue(normalize mode)

// One saved tab as it is written to settings.json and read back, and nothing
// else.
//
// It exists because the same handful of fields used to be written by two
// separate pieces of code and read by three more: a live window was written
// from the global per-window maps, a window that had not started yet was
// written from its closed-tab entry, and the restore parsed the result in one
// place for the group members, another for the reservation pass and a third
// for the identity count. Six copies of "the key is called tabAlignment and
// it holds TopLeft or TopRight" is five chances for the reader and the writer
// to disagree, and a disagreement there is silent: a value that is written
// under a name nobody reads simply vanishes at the next restart.
//
// Putting the record and its two conversions here also makes the round trip
// something that can be RUN without starting WindowTabs - the only dependency
// is Newtonsoft, so SavedTabState.Tests.fsx next to this file loads this very
// file, writes the JSON, parses the text back and compares. See requirement 2
// of the second generation brief.
module SavedTabState =

    // Which edge of the strip a tab is drawn against. TabAlign itself lives in
    // TabStripTypes, which drags in System.Drawing; repeating the two cases
    // here is what keeps this file loadable by a bare script. Program.fs
    // converts between the two in one place.
    type SavedAlign =
        | AlignLeft
        | AlignRight

    // Which edge of the window a tab is drawn on (TabEdges.Edge, repeated here
    // for the same reason as SavedAlign; TabEdges converts between the two).
    // A file written before tabs could leave the top edge holds no edge at
    // all, and every tab in it is a top tab.
    type SavedEdge =
        | EdgeTop
        | EdgeLeft
        | EdgeRight
        | EdgeBottom

    // Colours travel as their RRGGBBAA text. The conversion to and from
    // System.Drawing.Color is Program.fs's business; what matters here is that
    // the two ends agree on the byte order, so both halves live together.
    module Rgba =
        let format (r: byte, g: byte, b: byte, a: byte) =
            sprintf "%02X%02X%02X%02X" (int r) (int g) (int b) (int a)

        let parse (s: string) =
            if String.IsNullOrEmpty(s) then None
            else
                let s = if s.StartsWith("#") then s.Substring(1) else s
                if s.Length <> 8 then None
                else
                    try
                        let byteAt i = Convert.ToInt32(s.Substring(i, 2), 16) |> byte
                        Some(byteAt 0, byteAt 2, byteAt 4, byteAt 6)
                    with _ -> None

    type SavedTab = {
        // The handle the window had when it was saved. Valid only inside one
        // Windows session; after a restart it is nothing but a unique token
        // that names this entry in the group's order.
        hwnd: IntPtr
        exePath: string option
        windowTitle: string option
        // x, y, width, height as it stood when saved.
        rect: (int * int * int * int) option
        renamedTabName: string option
        isPinned: bool
        fillColor: string option
        underlineColor: string option
        borderColor: string option
        align: SavedAlign option
        // The edge, and with it what `align` means: on a left or right edge
        // AlignLeft is the top end of the strip and AlignRight the bottom end.
        edge: SavedEdge
        // Set only on an entry that was written back while still waiting for
        // its window; a window that was running at save time has none and
        // starts its wait when it is next read.
        seedSince: DateTime option
        // The user closed this tab, as against the window simply not having
        // started yet. Only an exact title match may claim one of these.
        closedByUser: bool
        // The window was shown on all virtual desktops when it was saved, and
        // so was in the group of every desktop it had been seen on: the one
        // kind of entry that may stand in more than one group.
        onAllDesktops: bool
    }

    let ofHwnd (hwnd: IntPtr) = {
        hwnd = hwnd
        exePath = None
        windowTitle = None
        rect = None
        renamedTabName = None
        isPinned = false
        fillColor = None
        underlineColor = None
        borderColor = None
        align = None
        edge = EdgeTop
        seedSince = None
        closedByUser = false
        onAllDesktops = false
    }

    let formatAlign = function AlignLeft -> "TopLeft" | AlignRight -> "TopRight"

    // The key, the same for the restart restore and, later, the workspaces.
    [<Literal>]
    let edgeKey = "tabEdge"

    // Written with a capital, like the "TopLeft" of tabAlignment. The top edge
    // is never written (see toJson), so "Top" is only ever read.
    let formatEdge = function
        | EdgeTop -> "Top"
        | EdgeLeft -> "Left"
        | EdgeRight -> "Right"
        | EdgeBottom -> "Bottom"

    // Read without regard to case, as the keys are. A value this version does
    // not know puts THAT tab on the top edge - the edge a tab of an unchecked
    // edge goes to first - and costs nothing else: its group and the rest of
    // the file are read as usual.
    let parseEdge (s: string) =
        match (if isNull s then "" else s).ToLowerInvariant() with
        | "top" -> Some(EdgeTop)
        | "left" -> Some(EdgeLeft)
        | "right" -> Some(EdgeRight)
        | "bottom" -> Some(EdgeBottom)
        | _ -> None

    // "Left" and "Right" are accepted as well: they are what a settings file
    // written by an older version holds.
    let parseAlign (s: string) =
        match s with
        | "TopLeft" | "Left" -> Some(AlignLeft)
        | "TopRight" | "Right" -> Some(AlignRight)
        | _ -> None

    let formatRect (x, y, w, h) = sprintf "%d,%d,%d,%d" x y w h

    let parseRect (s: string) =
        match (if isNull s then "" else s).Split(',') with
        | [| xs; ys; ws; hs |] ->
            match Int32.TryParse xs, Int32.TryParse ys, Int32.TryParse ws, Int32.TryParse hs with
            | (true, x), (true, y), (true, w), (true, h) -> Some(x, y, w, h)
            | _ -> None
        | _ -> None

    // Keys are matched without regard to case, as everywhere else the settings
    // file is read: a file written by an older version may not agree on it.
    let private valueOf (o: JObject) (key: string) =
        o.Properties()
        |> Seq.tryFind (fun p -> String.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun p -> p.Value)

    let private scalarOf (o: JObject) (key: string) =
        match valueOf o key with
        | Some(:? JValue as v) when not (isNull v.Value) -> Some(v.Value)
        | _ -> None

    let private stringOf (o: JObject) (key: string) =
        match scalarOf o key with
        | Some(:? string as s) -> Some(s)
        | _ -> None

    let private boolOf (o: JObject) (key: string) =
        match scalarOf o key with
        | Some(:? bool as b) -> Some(b)
        | _ -> None

    let private int64Of (o: JObject) (key: string) =
        match scalarOf o key with
        | Some(:? int64 as i) -> Some(i)
        | Some(:? int as i) -> Some(int64 i)
        | _ -> None

    // A field is written only when it has something to say. An absent key and
    // a key holding the default mean the same thing to the reader, and leaving
    // the defaults out keeps the file readable by hand - which is how the
    // alignment ratchet was spotted in the first place.
    let toJson (t: SavedTab) : JObject =
        let o = JObject()
        let put (key: string) (v: JValue) = o.Add(key, v)
        put "hwnd" (JValue(t.hwnd.ToInt64()))
        t.exePath |> Option.iter (fun v -> put "exePath" (JValue(v)))
        t.windowTitle |> Option.iter (fun v -> put "windowTitle" (JValue(v)))
        t.rect |> Option.iter (fun r -> put "rect" (JValue(formatRect r)))
        t.renamedTabName |> Option.iter (fun v -> put "renamedTabName" (JValue(v)))
        if t.isPinned then put "isPinned" (JValue(true))
        t.fillColor |> Option.iter (fun v -> put "tabFillColor" (JValue(v)))
        t.underlineColor |> Option.iter (fun v -> put "tabUnderlineColor" (JValue(v)))
        t.borderColor |> Option.iter (fun v -> put "tabBorderColor" (JValue(v)))
        t.align |> Option.iter (fun a -> put "tabAlignment" (JValue(formatAlign a)))
        // Only for an edge other than the top, so that a file in which every
        // tab is on the top edge is written exactly as it was before edges.
        if t.edge <> EdgeTop then put edgeKey (JValue(formatEdge t.edge))
        t.seedSince |> Option.iter (fun d -> put "seedSince" (JValue(d.ToString("o"))))
        if t.closedByUser then put "closedByUser" (JValue(true))
        if t.onAllDesktops then put "onAllDesktops" (JValue(true))
        o

    // Nothing without a handle is an entry: the handle is the name every other
    // part of the restore refers to it by (the group's saved order is a list of
    // them), so an object that has lost it cannot be placed at all.
    let ofJson (o: JObject) : SavedTab option =
        match int64Of o "hwnd" with
        | None -> None
        | Some(h) ->
            Some {
                hwnd = IntPtr(h)
                exePath = stringOf o "exePath"
                windowTitle = stringOf o "windowTitle"
                rect = stringOf o "rect" |> Option.bind parseRect
                renamedTabName = stringOf o "renamedTabName"
                isPinned = (boolOf o "isPinned" = Some(true))
                fillColor = stringOf o "tabFillColor"
                underlineColor = stringOf o "tabUnderlineColor"
                borderColor = stringOf o "tabBorderColor"
                align = stringOf o "tabAlignment" |> Option.bind parseAlign
                edge = stringOf o edgeKey |> Option.bind parseEdge |> Option.defaultValue EdgeTop
                seedSince =
                    stringOf o "seedSince"
                    |> Option.bind (fun s ->
                        match DateTime.TryParse(s, Globalization.CultureInfo.InvariantCulture,
                                                Globalization.DateTimeStyles.RoundtripKind) with
                        | true, d -> Some(d)
                        | _ -> None)
                closedByUser = (boolOf o "closedByUser" = Some(true))
                onAllDesktops = (boolOf o "onAllDesktops" = Some(true))
            }

    // ----- one saved group -----
    //
    // The group's own two settings live beside its window list, and the same
    // argument applies to them as to the fields above: the writer and the
    // reader belong together. Both file formats are read - the old one is a
    // bare array of windows with no group settings of its own, the new one an
    // object - and only the new one is ever written.

    let private windowsArrayOf (groupToken: JToken) =
        match groupToken with
        | :? JObject as g ->
            (match valueOf g "windows" with
             | Some(:? JArray as a) -> a
             | _ -> JArray())
        | :? JArray as a -> a
        | _ -> JArray()

    let groupWindows (groupToken: JToken) : SavedTab list =
        windowsArrayOf groupToken
        |> Seq.choose (fun t ->
            match t with
            | :? JObject as o -> ofJson o
            | _ -> None)
        |> List.ofSeq

    let groupCenteredTabEdges (groupToken: JToken) =
        match groupToken with
        | :? JObject as g ->
            match valueOf g "centeredTabEdges" with
            | Some (:? JArray as values) ->
                [ "Top"; "Left"; "Right"; "Bottom" ]
                |> List.filter (fun name -> values |> Seq.exists (fun v -> v.Type = JTokenType.String && string v = name))
            | _ -> []
        | _ -> []

    let writeCenteredTabEdges names (group: JObject) =
        let valid = [ "Top"; "Left"; "Right"; "Bottom" ] |> List.filter (fun n -> List.contains n names)
        group.Remove("centeredTabEdges") |> ignore
        if not valid.IsEmpty then group.Add("centeredTabEdges", JArray(valid |> List.map JValue))

    // Shared with TabEdgeSettings so persisted overrides use the same choices.
    let toolButtonPositions = [ "none"; "first"; "Top"; "Left"; "Right"; "Bottom" ]

    let groupToolbarPosition (groupToken: JToken) =
        match groupToken with
        | :? JObject as g -> stringOf g "toolButtonsPosition" |> Option.filter (fun p -> List.contains p toolButtonPositions)
        | _ -> None

    let writeToolbarPosition (value: string option) (group: JObject) =
        group.Properties() |> Seq.filter (fun p -> String.Equals(p.Name, "toolButtonsPosition", StringComparison.OrdinalIgnoreCase))
        |> Seq.toList |> List.iter (fun p -> p.Remove())
        value |> Option.filter (fun p -> List.contains p toolButtonPositions)
        |> Option.iter (fun position -> group.Add("toolButtonsPosition", JValue(position)))

    let groupTabBarVisibility (groupToken: JToken) =
        match groupToken with
        | :? JObject as g -> boolOf g "showTabBar"
        | _ -> None

    let writeTabBarVisibility (value: bool option) (group: JObject) =
        group.Remove("showTabBar") |> ignore
        value |> Option.iter (fun shown -> group.Add("showTabBar", JValue(shown)))

    let groupTabPosition (groupToken: JToken) =
        match groupToken with
        | :? JObject as g -> stringOf g "tabPosition"
        | _ -> None

    let groupSnapMargin (groupToken: JToken) =
        match groupToken with
        | :? JObject as g -> boolOf g "snapTabHeightMargin"
        | _ -> None

    let groupSnapMarginMode token =
        SnapTabMarginMode.readJson "snapTabHeightMargin" "snapTabMarginMode" token

    // Absent in a file written before the lock became per-group: the group
    // then starts from the dialog's value, as it always did.
    let groupLockPosition (groupToken: JToken) =
        match groupToken with
        | :? JObject as g -> boolOf g "lockWindowPosition"
        | _ -> None

    // The virtual desktop the group belongs to, as Explorer names it. Absent in
    // a file written before groups belonged to a desktop, and for a group that
    // had not been seen on one yet; such a group is filed under the desktop
    // its windows are found on.
    let groupDesktop (groupToken: JToken) =
        match groupToken with
        | :? JObject as g -> stringOf g "virtualDesktop"
        | _ -> None

    // The window array is passed in rather than built from a SavedTab list:
    // the save has to splice not-yet-started windows into it at the index they
    // held in the saved order, which is an operation on the array itself.
    let groupToJson (windows: JArray) (tabPosition: string option) (snapMargin: bool option)
                    (lockPosition: bool option) =
        let o = JObject()
        o.Add("windows", windows)
        tabPosition |> Option.iter (fun p -> o.Add("tabPosition", JValue(p)))
        snapMargin |> Option.iter (fun m -> o.Add("snapTabHeightMargin", JValue(m)))
        lockPosition |> Option.iter (fun m -> o.Add("lockWindowPosition", JValue(m)))
        o

    let groupToJsonWithSnapMode windows tabPosition snapMode lockPosition =
        let obj = groupToJson windows tabPosition (snapMode |> Option.map SnapTabMarginMode.enabled) lockPosition
        snapMode |> Option.iter (fun mode -> SnapTabMarginMode.writeJson "snapTabHeightMargin" "snapTabMarginMode" mode obj)
        obj

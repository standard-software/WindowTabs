// TestRuntime: Framework
#r "System.Drawing"
#r "System.Windows.Forms"
#r "Newtonsoft.Json.dll"
#r "FSharp.PowerPack.dll"
#r "Aga.Controls.dll"
#r "Win32.dll"
#r "WindowTabs.exe"
open Bemo
open Newtonsoft.Json.Linq
let check name expected actual = if expected <> actual then failwith name
let defaults = TabEdgeSettings.toolButtons (JObject())
check "settings defaults on" true defaults.settingsButton
check "left defaults on" true defaults.snapLeftButton
check "right defaults on" true defaults.snapRightButton
check "up defaults off" false defaults.snapUpButton
check "down defaults off" false defaults.snapDownButton
check "TopLeft defaults off" false defaults.snapTopLeftButton
check "TopRight defaults off" false defaults.snapTopRightButton
check "BottomLeft defaults off" false defaults.snapBottomLeftButton
check "BottomRight defaults off" false defaults.snapBottomRightButton
check "maximize defaults off" false defaults.snapMaximizeButton
check "panel defaults on for new settings" true defaults.snapPanelButton
for position in ["first";"none";"Top"] do
 let existing = JObject()
 existing.["ToolButtonsPosition"] <- JValue(position)
 existing.["ToolButtonsCloseAll"] <- JValue(true)
 let before = existing.ToString()
 let loaded = TabEdgeSettings.toolButtons existing
 check "missing panel key defaults on for existing settings" true loaded.snapPanelButton
 check "existing position is preserved" position loaded.position
 check "reading defaults does not write settings" before (existing.ToString())
 existing.["ToolButtonItems"] <- JObject.Parse("""{"SnapPanel":false}""")
 check "explicit panel opt-out is preserved" false (TabEdgeSettings.toolButtons (JObject.Parse(existing.ToString()))).snapPanelButton
for settingsButton in [false;true] do
 for left in [false;true] do
  for right in [false;true] do
   for panel in [false;true] do
    for menu in [false;true] do
     for close in [false;true] do
      let requested = { defaults with position = "first"; groupMenu = menu; closeAll = close; settingsButton = settingsButton; snapLeftButton = left; snapRightButton = right; snapPanelButton = panel }
      let root = JObject()
      TabEdgeSettings.writeToolButtons root requested
      let actual = TabEdgeSettings.toolButtons root
      check "settings round trip" settingsButton actual.settingsButton
      check "left independent round trip" left actual.snapLeftButton
      check "right independent round trip" right actual.snapRightButton
      check "panel independent round trip" panel actual.snapPanelButton
      check "only empty choices restore close" (close || not (menu || settingsButton || left || right || panel)) actual.closeAll
      check "hidden controls disabled" [false;false;false;false;false;false]
          (TabEdgeSettings.toolButtonChecksEnabled false [menu;settingsButton;left;right;panel;close])
      for edge in TabEdges.priority do
       check "each occupied edge supports new buttons" (Some edge) (TabEdgeSettings.toolButtonEdge actual (Set.singleton edge))
for left in [false;true] do
 let onlySnap = {defaults with position="first"; groupMenu=false; closeAll=false; settingsButton=false; snapLeftButton=left; snapRightButton=not left; snapPanelButton=false}
 check "single snap choice is retained" onlySnap (TabEdgeSettings.restoreDefaultToolButton onlySnap)
 check "single snap choice cannot be cleared" [true;true;not left;left;true;true]
     (TabEdgeSettings.toolButtonChecksEnabled true [false;false;left;not left;false;false])
printfn "PASS: independent tool settings defaults, persistence and four edges"

check "missing cursor setting defaults on" true (TabEdgeSettings.snapButtonMoveCursor (JObject()))
for value in [JValue("invalid") :> JToken; JValue(0) :> JToken; JObject.Parse("{\"value\":null}").["value"]] do
 let root = JObject()
 root.[TabEdgeSettings.snapButtonMoveCursorKey] <- value
 check "invalid cursor setting defaults on" true (TabEdgeSettings.snapButtonMoveCursor root)
for enabled in [false;true] do
 let root = JObject()
 TabEdgeSettings.writeToolButtons root defaults
 TabEdgeSettings.writeCloseAllMode root TabEdgeSettings.Immediate
 let before = TabEdgeSettings.toolButtons root
 TabEdgeSettings.writeSnapButtonMoveCursor root enabled
 let loaded = JObject.Parse(root.ToString())
 check "cursor setting round trip" enabled (TabEdgeSettings.snapButtonMoveCursor loaded)
 check "cursor toggle preserves tool settings" before (TabEdgeSettings.toolButtons loaded)
 check "cursor toggle preserves close behavior" TabEdgeSettings.Immediate (TabEdgeSettings.closeAllConfirmation loaded)
check "cursor key is case insensitive" false (TabEdgeSettings.snapButtonMoveCursor (JObject.Parse("{\"snapbuttonmovecursor\":false}")))
printfn "PASS: cursor preference defaults, validation and persistence"

// The checklist keeps thirteen boolean items in one object, including when hidden.
for keep in 0..12 do
 let checks = [0..12] |> List.map ((=) keep)
 check "only checked item is protected" (checks |> List.map not) (TabEdgeSettings.toolButtonChecksEnabled true checks)
 let requested = {defaults with position="none"; hideGroupItems=false; groupMenu=checks.[0]; settingsButton=checks.[1]; snapPanelButton=checks.[2]; snapLeftButton=checks.[3]; snapRightButton=checks.[4]; snapUpButton=checks.[5]; snapDownButton=checks.[6]; snapTopLeftButton=checks.[7]; snapTopRightButton=checks.[8]; snapBottomLeftButton=checks.[9]; snapBottomRightButton=checks.[10]; snapMaximizeButton=checks.[11]; closeAll=checks.[12]}
 let root = JObject()
 TabEdgeSettings.writeToolButtons root requested
 let loaded = TabEdgeSettings.toolButtons (JObject.Parse(root.ToString()))
 check "hidden checklist preserves each selected slot" requested loaded
 check "hidden checklist disables every slot" (List.replicate 13 false) (TabEdgeSettings.toolButtonChecksEnabled false checks)
printfn "PASS: thirteen checklist slots preserve the minimum-one rule and hidden-state persistence"

for shown in [false;true] do
 for left in [false;true] do
  for right in [false;true] do
   let tools = { defaults with position=(if shown then "first" else "none"); snapLeftButton=left; snapRightButton=right }
   check "cursor enablement follows visible snap buttons" (shown && (left || right)) (TabEdgeSettings.snapCursorEnabled tools)
printfn "PASS: cursor setting enablement matrix"

check "menu defaults off" false defaults.groupMenu
check "old group menu on is kept" true (TabEdgeSettings.toolButtons (JObject.Parse("""{"ToolButtonsGroupMenu":true}"""))).groupMenu
check "position keeps legacy default" "first" defaults.position
check "close keeps legacy default" true defaults.closeAll
let oldKeys = ["ToolButtonsGroupMenu"; "ToolButtonsSettings"; "ToolButtonsSnapLeft"; "ToolButtonsSnapRight"; "ToolButtonsSnapPanel"; "ToolButtonsCloseAll"]
let assertNoOldKeys (root: JObject) =
 for key in oldKeys do
  check "old keys removed regardless of case" false (root.Properties() |> Seq.exists (fun p -> System.String.Equals(p.Name,key,System.StringComparison.OrdinalIgnoreCase)))
for close in [false;true] do
 for position in ["none";"Right"] do
  let root = JObject()
  TabEdgeSettings.writeListed root TabEdges.priority
  for key in oldKeys do root.[key] <- JValue(false)
  root.["ToolButtonsCloseAll"] <- JValue(close)
  root.["ToolButtonsPosition"] <- JValue(position)
  root.["HideGroupItemsInTabMenu"] <- JValue(true)
  let loaded = TabEdgeSettings.toolButtons root
  check "old false choices become on" [true;true;true;true] [loaded.settingsButton;loaded.snapLeftButton;loaded.snapRightButton;loaded.snapPanelButton]
  check "old group menu choice survives" false loaded.groupMenu
  check "old close choice survives without repair" close loaded.closeAll
  TabEdgeSettings.migrateToolButtons root
  assertNoOldKeys root
  check "migration preserves position" position (string root.["ToolButtonsPosition"])
  check "migration preserves hidden menu preference" true (root.["HideGroupItemsInTabMenu"].Value<bool>())
  check "migration round trip" loaded (TabEdgeSettings.toolButtons (JObject.Parse(root.ToString())))
  let saved = root.ToString()
  TabEdgeSettings.migrateToolButtons root
  check "migration is idempotent" saved (root.ToString())
let root = JObject.Parse("""{"ToolButtonItems":{"GroupMenu":false,"Settings":false,"SnapLeft":false,"SnapRight":true,"SnapPanel":false,"CloseAll":false},"toolbuttonscloseall":true}""")
let selected = TabEdgeSettings.toolButtons root
TabEdgeSettings.migrateToolButtons root
check "new explicit off choices survive migration" selected (TabEdgeSettings.toolButtons root)
check "new choices take precedence" [false;false;false;true;false;false] [selected.groupMenu;selected.settingsButton;selected.snapLeftButton;selected.snapRightButton;selected.snapPanelButton;selected.closeAll]
TabEdgeSettings.writeToolButtons root selected
assertNoOldKeys root
check "new settings serialize and reload" selected (TabEdgeSettings.toolButtons (JObject.Parse(root.ToString())))
let partial = TabEdgeSettings.toolButtons (JObject.Parse("""{"toolbuttonitems":{"settings":false},"ToolButtonsCloseAll":false}"""))
check "missing items use independent defaults" [false;false;true;true;true;true] [partial.groupMenu;partial.settingsButton;partial.snapLeftButton;partial.snapRightButton;partial.snapPanelButton;partial.closeAll]
let empty = TabEdgeSettings.toolButtons (JObject.Parse("""{"ToolButtonItems":{"GroupMenu":false,"Settings":false,"SnapLeft":false,"SnapRight":false,"SnapPanel":false,"CloseAll":false}}"""))
check "all off still repairs close" true empty.closeAll
let legacyHidden = JObject.Parse("""{"TabEdgeTop":{"closeAllButtonEnd":false,"closeAllButtonStart":false}}""")
let hidden = TabEdgeSettings.toolButtons legacyHidden
check "legacy hidden position retained" "none" hidden.position
check "legacy close default retained" false hidden.closeAll
printfn "PASS: object migration, legacy close, missing items, cleanup and one-time defaults"

for shown in [false;true] do
 for up in [false;true] do
  for down in [false;true] do
   let requested = {defaults with position=(if shown then "first" else "none"); groupMenu=false; settingsButton=false; snapPanelButton=false; snapLeftButton=false; snapRightButton=false; snapUpButton=up; snapDownButton=down; closeAll=false}
   let root = JObject()
   TabEdgeSettings.writeToolButtons root requested
   let actual = TabEdgeSettings.toolButtons (JObject.Parse(root.ToString()))
   check "up persists independently" up actual.snapUpButton
   check "down persists independently" down actual.snapDownButton
   check "vertical buttons satisfy minimum one" (not (up || down)) actual.closeAll
   check "vertical cursor option enablement" (shown && (up || down)) (TabEdgeSettings.snapCursorEnabled actual)
printfn "PASS: vertical button persistence, minimum one and cursor setting"

for shown in [false;true] do
 for mask in 0..15 do
  let flags = [0..3] |> List.map (fun bit -> mask &&& (1 <<< bit) <> 0)
  let requested = {defaults with position=(if shown then "first" else "none"); groupMenu=false; settingsButton=false; snapPanelButton=false; closeAll=false; snapLeftButton=false; snapRightButton=false; snapUpButton=false; snapDownButton=false;
                                snapTopLeftButton=flags.[0]; snapTopRightButton=flags.[1]; snapBottomLeftButton=flags.[2]; snapBottomRightButton=flags.[3]}
  let root = JObject()
  TabEdgeSettings.writeToolButtons root requested
  let actual = TabEdgeSettings.toolButtons (JObject.Parse(root.ToString()))
  check "corner choices persist independently" flags [actual.snapTopLeftButton;actual.snapTopRightButton;actual.snapBottomLeftButton;actual.snapBottomRightButton]
  check "corners satisfy minimum one" (mask=0) actual.closeAll
  check "corner cursor option enablement" (shown && mask<>0) (TabEdgeSettings.snapCursorEnabled actual)
printfn "PASS: corner button persistence, defaults, minimum one and cursor setting"

for shown in [false;true] do
 for enabled in [false;true] do
  let requested = {defaults with position=(if shown then "first" else "none"); groupMenu=false; settingsButton=false; snapPanelButton=false; closeAll=false; snapLeftButton=false; snapRightButton=false; snapUpButton=false; snapDownButton=false; snapMaximizeButton=enabled}
  let root = JObject()
  TabEdgeSettings.writeToolButtons root requested
  let actual = TabEdgeSettings.toolButtons (JObject.Parse(root.ToString()))
  check "maximize visibility persists" enabled actual.snapMaximizeButton
  check "maximize satisfies minimum one" (not enabled) actual.closeAll
  check "maximize enables cursor setting when shown" (shown && enabled) (TabEdgeSettings.snapCursorEnabled actual)
printfn "PASS: maximize visibility, minimum one and cursor setting"

let onlyPanel = { defaults with position="first"; groupMenu=false; settingsButton=false; snapLeftButton=false; snapRightButton=false; snapPanelButton=true; closeAll=false }
check "panel alone is retained" onlyPanel (TabEdgeSettings.restoreDefaultToolButton onlyPanel)
check "panel does not enable step cursor movement" false (TabEdgeSettings.snapCursorEnabled onlyPanel)
check "panel key is case insensitive" false (TabEdgeSettings.toolButtons (JObject.Parse("""{"toolbuttonitems":{"snappanel":false}}"""))).snapPanelButton
printfn "PASS: panel-only selection and case-insensitive persistence"

for key in ["ToolButtonsSnapPanel"; "toolbuttonssnappanel"] do
 for enabled in [false;true] do
  let legacy = JObject()
  legacy.[key] <- JValue(enabled)
  check "unreleased panel key is ignored" true (TabEdgeSettings.toolButtons legacy).snapPanelButton
  TabEdgeSettings.migrateToolButtons legacy
  assertNoOldKeys legacy
  check "migration writes default panel item" true (legacy.["ToolButtonItems"].["SnapPanel"].Value<bool>())
  let current = JObject.Parse("""{"ToolButtonItems":{"SnapPanel":false}}""")
  current.[key] <- JValue(enabled)
  TabEdgeSettings.migrateToolButtons current
  assertNoOldKeys current
  check "migration preserves explicit panel off" false (TabEdgeSettings.toolButtons current).snapPanelButton
  current.[key] <- JValue(enabled)
  TabEdgeSettings.writeToolButtons current (TabEdgeSettings.toolButtons current)
  assertNoOldKeys current
  check "saving preserves explicit panel off" false (TabEdgeSettings.toolButtons (JObject.Parse(current.ToString()))).snapPanelButton
printfn "PASS: obsolete panel key ignored and removed on migration and save"

// Tab-bar visibility and drag snapping are independent persisted preferences.
for json in ["{}"; "{\"TitleBar\":null}"; "{\"TitleBar\":{}}"; "{\"TitleBar\":{\"show\":0,\"dragSnap\":\"false\"}}"] do
 let root = JObject.Parse(json)
 check "tab bar defaults on" true (TabEdgeSettings.showTitleBar root)
 check "tab bar drag snap defaults on" true (TabEdgeSettings.titleBarDragSnap root)
for shown in [false; true] do
 for snap in [false; true] do
  let root = JObject.Parse("""{"TitleBar":{"other":17},"unrelated":23}""")
  TabEdgeSettings.writeTitleBarDragSnap root snap
  TabEdgeSettings.writeTitleBar root shown
  let loaded = JObject.Parse(root.ToString())
  check "tab bar visibility round trip" shown (TabEdgeSettings.showTitleBar loaded)
  check "visibility preserves drag snapping" snap (TabEdgeSettings.titleBarDragSnap loaded)
  TabEdgeSettings.writeTitleBarDragSnap loaded (not snap)
  check "drag snapping preserves visibility" shown (TabEdgeSettings.showTitleBar loaded)
  check "drag snapping can change independently" (not snap) (TabEdgeSettings.titleBarDragSnap loaded)
  check "unrelated section value survives" 17 (loaded.["TitleBar"].["other"].Value<int>())
  check "unrelated root value survives" 23 (loaded.["unrelated"].Value<int>())
let mixedCase = JObject.Parse("""{"titlebar":{"SHOW":false,"DRAGSNAP":false}}""")
check "visibility key is case insensitive" false (TabEdgeSettings.showTitleBar mixedCase)
check "drag snap key is case insensitive" false (TabEdgeSettings.titleBarDragSnap mixedCase)
TabEdgeSettings.writeTitleBar mixedCase true
TabEdgeSettings.writeTitleBarDragSnap mixedCase true
check "case insensitive visibility write" true (TabEdgeSettings.showTitleBar mixedCase)
check "case insensitive drag snap write" true (TabEdgeSettings.titleBarDragSnap mixedCase)
printfn "PASS: tab-bar defaults and independent preference persistence"

// Visibility changes follow the toolbar override rule, independently of other settings.
for previous in [false; true] do
 for next in [false; true] do
  for value in [None; Some false; Some true] do
   check "visibility clears only when its own default changes"
       (if previous = next then value else None)
       (TabEdgeSettings.titleBarOverrideAfterChange previous next value)
   let root = JObject()
   TabEdgeSettings.writeTitleBar root previous
   TabEdgeSettings.writeToolButtons root { defaults with position="none" }
   TabEdgeSettings.writeTitleBarDragSnap root (not previous)
   check "unrelated settings retain group visibility" value
       (TabEdgeSettings.titleBarOverrideAfterChange previous (TabEdgeSettings.showTitleBar root) value)
printfn "PASS: group visibility override transitions and unrelated settings"

// The setting changed while disabled: groups still on disk follow it too.
let saved () =
 let root = JObject.Parse("""{"SavedTabGroupsForRestart":[{"showTabBar":false,"windows":[1]},{"windows":[]},[2],null],"Workspaces":[{"showTabBar":false}]}""")
 TabEdgeSettings.writeTitleBar root true
 root
let unchangedSaved = TabEdgeSettings.withSavedGroupDefaults (saved()) (saved())
check "unrelated edit keeps saved group visibility" true (JToken.DeepEquals(saved(), unchangedSaved))
let hiddenBar = saved()
TabEdgeSettings.writeTitleBar hiddenBar false
let clearedSaved = TabEdgeSettings.withSavedGroupDefaults (saved()) hiddenBar
check "saved group visibility cleared" true (isNull (clearedSaved.["SavedTabGroupsForRestart"].[0].["showTabBar"]))
check "saved group windows kept" 1 (clearedSaved.["SavedTabGroupsForRestart"].[0].["windows"].[0].Value<int>())
check "workspace visibility kept" false (clearedSaved.["Workspaces"].[0].["showTabBar"].Value<bool>())
check "tab bar setting kept" false (TabEdgeSettings.showTitleBar clearedSaved)
check "no saved groups" false (TabEdgeSettings.showTitleBar (TabEdgeSettings.withSavedGroupDefaults (saved()) (JObject.Parse("""{"TitleBar":{"show":false}}"""))))
printfn "PASS: saved group visibility follows a changed default"

// Defaults clear only their own override, including groups not loaded while disabled.
check "persisted toolbar choices match settings" TabEdgeSettings.toolButtonPositions SavedTabState.toolButtonPositions
for changeBar in [false; true] do
 for changeToolbar in [false; true] do
  for position in None :: (TabEdgeSettings.toolButtonPositions |> List.map Some) do
   for visibility in [None; Some false; Some true] do
    let before = JObject.Parse("""{"SavedTabGroupsForRestart":[{"windows":[1]},[],null],"workspaces":[{"groups":[{"windows":[],"lockWindowPosition":true,"snapTabMarginMode":"all"}]}]}""")
    let group = before.["SavedTabGroupsForRestart"].[0] :?> JObject
    SavedTabState.writeToolbarPosition position group
    SavedTabState.writeTabBarVisibility visibility group
    let workspace = before.["workspaces"].[0].["groups"].[0] :?> JObject
    SavedTabState.writeToolbarPosition position workspace
    SavedTabState.writeTabBarVisibility visibility workspace
    TabEdgeSettings.writeTitleBar before true
    TabEdgeSettings.writeToolButtons before { defaults with position="first" }
    let next = before.DeepClone() :?> JObject
    TabEdgeSettings.writeTitleBar next (not changeBar)
    TabEdgeSettings.writeToolButtons next { defaults with position=(if changeToolbar then "none" else "first"); settingsButton=false }
    let nextCopy = next.DeepClone()
    let result = TabEdgeSettings.withSavedGroupDefaults before next
    let restored = result.["SavedTabGroupsForRestart"].[0]
    check "saved toolbar only clears on position edit" (if changeToolbar then None else position) (SavedTabState.groupToolbarPosition restored)
    check "saved visibility only clears on visibility edit" (if changeBar then None else visibility) (SavedTabState.groupTabBarVisibility restored)
    check "workspace behavior survives default edits" true (JToken.DeepEquals(before.["workspaces"], result.["workspaces"]))
    check "default edit leaves input unchanged" true (JToken.DeepEquals(nextCopy, next))
    check "cached toolbar uses same rule" (SavedTabState.groupToolbarPosition restored)
        (TabEdgeSettings.toolButtonOverrideAfterChange "first" (if changeToolbar then "none" else "first") position)
    check "cached visibility uses same rule" (SavedTabState.groupTabBarVisibility restored)
        (TabEdgeSettings.titleBarOverrideAfterChange true (not changeBar) visibility)
printfn "PASS: independent group overrides and saved workspace preservation"

// Turning an edge off moves the default to "first"; that is not a new choice.
let leftDefault = JObject.Parse("""{"TabEdges":["Top","Left"],"ToolButtonsPosition":"Left","SavedTabGroupsForRestart":[{"toolButtonsPosition":"Top"}]}""")
check "left default is in use" "Left" (TabEdgeSettings.toolButtons leftDefault).position
let leftOff = leftDefault.DeepClone() :?> JObject
leftOff.["TabEdges"] <- JArray("Top")
let savedPosition (root: JObject) = SavedTabState.groupToolbarPosition root.["SavedTabGroupsForRestart"].[0]
check "edge turned off keeps saved toolbar" (Some "Top") (savedPosition (TabEdgeSettings.withSavedGroupDefaults leftDefault leftOff))
let leftToNone = leftOff.DeepClone() :?> JObject
leftToNone.["ToolButtonsPosition"] <- JValue("none")
check "edge turned off with a new position clears saved toolbar" None (savedPosition (TabEdgeSettings.withSavedGroupDefaults leftDefault leftToNone))
printfn "PASS: turning an edge off keeps saved toolbar choices"

// Empty explicit edges are presentation only; occupied bands still drive first and receivers.
let allEdges = TabEdges.allowedOf TabEdges.priority |> Option.get
for mask in 0..15 do
 let occupied = TabEdges.priority |> List.mapi (fun i e -> i,e) |> List.choose (fun (i,e) -> if mask &&& (1 <<< i) <> 0 then Some e else None) |> Set.ofList
 for position in TabEdgeSettings.toolButtonPositions do
  let settings = { defaults with position=position }
  let expected = if position="first" then TabEdges.priority |> List.tryFind occupied.Contains else TabEdgeSettings.parseEdgeName position
  check "explicit selection does not require tabs" expected (TabEdgeSettings.toolButtonEdge settings occupied)
  for edge in TabEdges.priority do
   check "shown edge is occupied or explicitly selected" (occupied.Contains edge || expected=Some edge)
       (TabEdgeSettings.edgeShown allEdges settings occupied edge)
   let allowed = TabEdges.allowedOf (TabEdges.priority |> List.filter ((<>) edge)) |> Option.get
   check "disallowed edge is never shown" false (TabEdgeSettings.edgeShown allowed settings occupied edge)
  check "shown edges retain priority" (TabEdges.priority |> List.filter (fun e -> occupied.Contains e || expected=Some e))
      (TabEdgeSettings.shownEdges allEdges settings occupied)
  check "receivers still use actual occupancy"
      (TabEdges.priority |> List.filter (occupied.Contains >> not))
      (TabEdges.receiverEdges allEdges (Set.toList occupied))
 for edge in TabEdges.priority do
  let settings = TabEdgeSettings.effectiveToolButtons { defaults with position="none" } (Some (TabEdgeSettings.edgeName edge))
  check "group override also shows an empty edge" true (TabEdgeSettings.edgeShown allEdges settings Set.empty edge)
printfn "PASS: empty explicit edges, allowed edges, overrides, snap edge sets and receivers"

for position in TabEdgeSettings.toolButtonPositions do
 let settings = { defaults with position=position }
 let extraSide = TabEdgeSettings.parseEdgeName position |> Option.exists ((<>) TabEdges.Edge.Top)
 for ofGroup in [false;true] do
  for fresh in [false;true] do
   check "explicit empty side bypasses top-only snap"
       ((ofGroup || fresh) && not extraSide)
       (TabEdgeSettings.useTopOnlySnap allEdges settings [TabEdges.Edge.Top] ofGroup fresh)
   check "top-only allowed edges retain legacy snap" true
       (TabEdgeSettings.useTopOnlySnap TabEdges.topOnly settings [TabEdges.Edge.Top] ofGroup fresh)
printfn "PASS: empty side snap margins and legacy top-only selection"

// Restore comparisons use the follower pipeline's common frame, not per-member HWND bounds.
let restoreBase : WindowFrameMargin.Bounds = { x=120; y=90; width=640; height=480 }
let maxBase : WindowFrameMargin.Bounds = { x=0; y=24; width=1200; height=776 }
let box (r: WindowFrameMargin.Bounds) = r.x,r.y,r.width,r.height
for amount in [0,0,0,0; 5,8,8,8; -10,-12,-12,-14] do
 let native = WindowFrameMargin.inset amount maxBase
 let common = WindowFrameMargin.outset amount native
 let saved = TitleBarPolicy.rememberSnap None (box restoreBase) 1 (box maxBase)
 check "different member margins share maximize geometry" true (TitleBarPolicy.sameSnapBox (box maxBase) (box common))
 let target = WindowFrameMargin.inset amount restoreBase
 check "restore round trip uses current member margin" restoreBase (WindowFrameMargin.outset amount target)
 check "member switch preserves restore decision" (TitleBarPolicy.Restore saved.Value)
     (TitleBarPolicy.doubleClickAction false true (box common) saved)
printfn "PASS: maximize restore across different member margins"

// Export invalidation alone does not require another strip placement.
let topSet = Set.singleton TabEdges.Edge.Top
let topBottomSet = Set.ofList [TabEdges.Edge.Top;TabEdges.Edge.Bottom]
check "unchanged shown edges do not schedule placement" false
    (TabEdgeSettings.shownEdgesNeedPlacement allEdges topSet topSet)
check "new empty bottom edge schedules placement" true
    (TabEdgeSettings.shownEdgesNeedPlacement allEdges topSet topBottomSet)
check "removed empty bottom edge schedules placement" true
    (TabEdgeSettings.shownEdgesNeedPlacement allEdges topBottomSet topSet)
for previous,current in [Set.empty,topSet; topSet,Set.empty;topSet,topBottomSet] do
 check "top-only mode retains existing placement notifications" false
     (TabEdgeSettings.shownEdgesNeedPlacement TabEdges.topOnly previous current)
printfn "PASS: placement notification filtering"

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
for settingsButton in [false;true] do
 for left in [false;true] do
  for right in [false;true] do
   for menu in [false;true] do
    for close in [false;true] do
     let requested = { defaults with position = "first"; groupMenu = menu; closeAll = close; settingsButton = settingsButton; snapLeftButton = left; snapRightButton = right }
     let root = JObject()
     TabEdgeSettings.writeToolButtons root requested
     let actual = TabEdgeSettings.toolButtons root
     check "settings round trip" settingsButton actual.settingsButton
     check "left independent round trip" left actual.snapLeftButton
     check "right independent round trip" right actual.snapRightButton
     check "only empty choices restore close" (close || not (menu || settingsButton || left || right)) actual.closeAll
     check "hidden controls disabled" [false;false;false;false;false]
         (TabEdgeSettings.toolButtonChecksEnabled false [menu;settingsButton;left;right;close])
     for edge in TabEdges.priority do
      check "each occupied edge supports new buttons" (Some edge) (TabEdgeSettings.toolButtonEdge actual (Set.singleton edge))
for left in [false;true] do
 let onlySnap = {defaults with position="first"; groupMenu=false; closeAll=false; settingsButton=false; snapLeftButton=left; snapRightButton=not left}
 check "single snap choice is retained" onlySnap (TabEdgeSettings.restoreDefaultToolButton onlySnap)
 check "single snap choice cannot be cleared" [true;true;not left;left;true]
     (TabEdgeSettings.toolButtonChecksEnabled true [false;false;left;not left;false])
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

// The checklist keeps twelve boolean items in one object, including when hidden.
for keep in 0..11 do
 let checks = [0..11] |> List.map ((=) keep)
 check "only checked item is protected" (checks |> List.map not) (TabEdgeSettings.toolButtonChecksEnabled true checks)
 let requested = {defaults with position="none"; hideGroupItems=false; groupMenu=checks.[0]; settingsButton=checks.[1]; snapLeftButton=checks.[2]; snapRightButton=checks.[3]; snapUpButton=checks.[4]; snapDownButton=checks.[5]; snapTopLeftButton=checks.[6]; snapTopRightButton=checks.[7]; snapBottomLeftButton=checks.[8]; snapBottomRightButton=checks.[9]; snapMaximizeButton=checks.[10]; closeAll=checks.[11]}
 let root = JObject()
 TabEdgeSettings.writeToolButtons root requested
 let loaded = TabEdgeSettings.toolButtons (JObject.Parse(root.ToString()))
 check "hidden checklist preserves each selected slot" requested loaded
 check "hidden checklist disables every slot" (List.replicate 12 false) (TabEdgeSettings.toolButtonChecksEnabled false checks)
printfn "PASS: twelve checklist slots preserve the minimum-one rule and hidden-state persistence"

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
let oldKeys = ["ToolButtonsGroupMenu"; "ToolButtonsSettings"; "ToolButtonsSnapLeft"; "ToolButtonsSnapRight"; "ToolButtonsCloseAll"]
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
  check "old false choices become on" [true;true;true] [loaded.settingsButton;loaded.snapLeftButton;loaded.snapRightButton]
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
let root = JObject.Parse("""{"ToolButtonItems":{"GroupMenu":false,"Settings":false,"SnapLeft":false,"SnapRight":true,"CloseAll":false},"toolbuttonscloseall":true}""")
let selected = TabEdgeSettings.toolButtons root
TabEdgeSettings.migrateToolButtons root
check "new explicit off choices survive migration" selected (TabEdgeSettings.toolButtons root)
check "new choices take precedence" [false;false;false;true;false] [selected.groupMenu;selected.settingsButton;selected.snapLeftButton;selected.snapRightButton;selected.closeAll]
TabEdgeSettings.writeToolButtons root selected
assertNoOldKeys root
check "new settings serialize and reload" selected (TabEdgeSettings.toolButtons (JObject.Parse(root.ToString())))
let partial = TabEdgeSettings.toolButtons (JObject.Parse("""{"toolbuttonitems":{"settings":false},"ToolButtonsCloseAll":false}"""))
check "missing items use independent defaults" [false;false;true;true;true] [partial.groupMenu;partial.settingsButton;partial.snapLeftButton;partial.snapRightButton;partial.closeAll]
let empty = TabEdgeSettings.toolButtons (JObject.Parse("""{"ToolButtonItems":{"GroupMenu":false,"Settings":false,"SnapLeft":false,"SnapRight":false,"CloseAll":false}}"""))
check "all off still repairs close" true empty.closeAll
let legacyHidden = JObject.Parse("""{"TabEdgeTop":{"closeAllButtonEnd":false,"closeAllButtonStart":false}}""")
let hidden = TabEdgeSettings.toolButtons legacyHidden
check "legacy hidden position retained" "none" hidden.position
check "legacy close default retained" false hidden.closeAll
printfn "PASS: object migration, legacy close, missing items, cleanup and one-time defaults"

for shown in [false;true] do
 for up in [false;true] do
  for down in [false;true] do
   let requested = {defaults with position=(if shown then "first" else "none"); groupMenu=false; settingsButton=false; snapLeftButton=false; snapRightButton=false; snapUpButton=up; snapDownButton=down; closeAll=false}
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
  let requested = {defaults with position=(if shown then "first" else "none"); groupMenu=false; settingsButton=false; closeAll=false; snapLeftButton=false; snapRightButton=false; snapUpButton=false; snapDownButton=false;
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
  let requested = {defaults with position=(if shown then "first" else "none"); groupMenu=false; settingsButton=false; closeAll=false; snapLeftButton=false; snapRightButton=false; snapUpButton=false; snapDownButton=false; snapMaximizeButton=enabled}
  let root = JObject()
  TabEdgeSettings.writeToolButtons root requested
  let actual = TabEdgeSettings.toolButtons (JObject.Parse(root.ToString()))
  check "maximize visibility persists" enabled actual.snapMaximizeButton
  check "maximize satisfies minimum one" (not enabled) actual.closeAll
  check "maximize enables cursor setting when shown" (shown && enabled) (TabEdgeSettings.snapCursorEnabled actual)
printfn "PASS: maximize visibility, minimum one and cursor setting"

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
check "settings defaults off" false defaults.settingsButton
check "left defaults off" false defaults.snapLeftButton
check "right defaults off" false defaults.snapRightButton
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

// The checklist keeps the existing five boolean keys, including when hidden.
for keep in 0..4 do
 let checks = [0..4] |> List.map ((=) keep)
 check "only checked item is protected" (checks |> List.map not) (TabEdgeSettings.toolButtonChecksEnabled true checks)
 let requested = {defaults with position="none"; groupMenu=checks.[0]; settingsButton=checks.[1]; snapLeftButton=checks.[2]; snapRightButton=checks.[3]; closeAll=checks.[4]}
 let root = JObject()
 TabEdgeSettings.writeToolButtons root requested
 let loaded = TabEdgeSettings.toolButtons (JObject.Parse(root.ToString()))
 check "hidden checklist preserves each selected slot" requested loaded
 check "hidden checklist disables every slot" [false;false;false;false;false] (TabEdgeSettings.toolButtonChecksEnabled false checks)
printfn "PASS: five checklist slots preserve the minimum-one rule and hidden-state persistence"

for shown in [false;true] do
 for left in [false;true] do
  for right in [false;true] do
   let tools = { defaults with position=(if shown then "first" else "none"); snapLeftButton=left; snapRightButton=right }
   check "cursor enablement follows visible snap buttons" (shown && (left || right)) (TabEdgeSettings.snapCursorEnabled tools)
printfn "PASS: cursor setting enablement matrix"

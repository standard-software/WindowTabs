// Synthetic geometry checks; no windows, application data, or native calls.
#load "../WtProgram/Shared/SnapGeometry.fs"
#load "../WtProgram/Shared/WindowFrameMargin.fs"
#r "../WtProgram/bin/Debug/Newtonsoft.Json.dll"
#load "../WtProgram/Shared/TabBehaviorPolicy.fs"
#load "../WtProgram/Shared/SavedTabState.fs"
#load "../WtProgram/Shared/TabOrder.fs"
#load "../WtProgram/Shared/TabEdges.fs"
#load "../WtProgram/Shared/TabEdgeLayout.fs"

open Bemo
open Bemo.WindowFrameMargin

let mutable checks = 0
let equal name expected actual =
    checks <- checks + 1
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let restored = (120, 80, 800, 600)
for before in [(0, 0, 1920, 1040); (-32000, -32000, 160, 28)] do
    for otherScreen in [false; true] do
        for snap, percentage in [(false, false); (true, false); (true, true)] do
            for topOnly in [false; true] do
                let source = SnapGeometry.menuPlacementSource true otherScreen snap percentage topOnly
                equal "detached launch uses restored geometry" restored
                    (SnapGeometry.placementSourceBounds source before restored)

// The visible rectangle is shared across windows with different native margins.
let visible : Bounds = { x = 120; y = 80; width = 800; height = 600 }
for margin in [(0,0,0,0); (12,4,6,8); (-8,-8,-8,-8); (0,12,12,12)] do
    let native = inset margin visible
    equal "configured margins preserve requested frame" visible (outset margin native)
equal "configured margin write" { x=124; y=92; width=790; height=580 }
    (inset (12,4,6,8) visible)

// A zero-margin window's invisible native border surrounds the preview frame.
for dpi in [96; 144; 192] do
    let border = scale 96 dpi { top=0; left=8; right=8; bottom=8 }
    let native = outset border visible
    equal "native border preserves preview frame" visible (inset border native)
equal "native border write" { x=112; y=80; width=816; height=608 }
    (outset (0,8,8,8) visible)
// Restored moves carry an outer-frame base, exactly as detached moves do.
let outer : Bounds = { x=120; y=80; width=800; height=600 }
for dpi in [96; 144; 192] do
    let cached = scale 96 dpi { top=0; left=8; right=8; bottom=8 }
    let top, left, right, bottom = cached
    let negative = -top, -left, -right, -bottom
    let preview = outset negative outer
    equal "restored preview removes cached normal borders" (inset cached outer) preview
    equal "restored zero-margin write preserves outer frame" outer (inset (0,0,0,0) outer)
    equal "restored preview maps back to native frame" outer (outset cached preview)
    equal "snap writer differs from restored outer-frame writer" false (outer = outset cached outer)
for margin in [(12,4,6,8); (-8,-8,-8,-8)] do
    let baseFrame = outset margin outer
    equal "restored configured frame round trip" outer (inset margin baseFrame)

// Fresh arrival uses the first allowed edge, independent of the source tab.
for edges, expected in
    [ [TabEdges.Edge.Top; TabEdges.Edge.Left], TabEdges.Edge.Top
      [TabEdges.Edge.Left; TabEdges.Edge.Right], TabEdges.Edge.Left
      [TabEdges.Edge.Right; TabEdges.Edge.Bottom], TabEdges.Edge.Right
      [TabEdges.Edge.Bottom], TabEdges.Edge.Bottom ] do
    let allowed = TabEdges.allowedOf edges |> Option.get
    equal "fresh edge matches empty-group arrival" (Some expected) (TabEdges.edgeFor allowed TabEdges.StartsGroup)
    equal "launch edge matches empty-group arrival" expected (TabEdges.firstAllowed allowed)

let area = (0,0,1600,900)
for mode, enabled in [("none", false); ("windowtabs", true); ("all", true); ("unknown", false)] do
    let reserve = TabEdgeLayout.snapReserve (mode |> SnapTabMarginMode.normalize |> SnapTabMarginMode.enabled) (Some 25) []
    equal "global mode controls fresh top reserve" (if enabled then (0,24,1600,876) else area)
        (TabEdgeLayout.reserveArea reserve area)
    let right = SnapGeometry.calculateSnapBoundsWithPercent "snapright" 50 (TabEdgeLayout.reserveArea reserve area)
    equal "percent snap consumes fresh reserved area" (if enabled then (800,24,800,876) else (800,0,800,900)) right
printfn "%d launch placement geometry checks passed" checks

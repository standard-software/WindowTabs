#r "System.Drawing"
#load "SnapGeometry.fs"
#load "AddTabButton.fs"
open Bemo
let check name expected actual = if expected <> actual then failwithf "%s: %A <> %A" name expected actual
let area x y w h = (x,y,w,h), (x,y+24,w,h-24)
let areas = [area -1600 0 1600 900; area 0 0 1920 1080; area 1920 200 2560 1440]
let step index rect direction = SnapGeometry.horizontalStep 1.0 3 index rect areas direction
check "unsnapped goes to current left" (Some(1,"snapleft")) (step 1 (100,100,800,700) "snapleft")
check "left crosses to right of left display" (Some(0,"snapright")) (step 1 (0,24,800,1056) "snapleft")
check "right crosses to left of right display" (Some(2,"snapleft")) (step 1 (1120,24,800,1056) "snapright")
check "opposite direction stays on display" (Some(1,"snapright")) (step 1 (0,24,800,1056) "snapright")
check "left end wraps to rightmost" (Some(2,"snapright")) (step 0 (-1600,24,800,876) "snapleft")
check "right end wraps to leftmost" (Some(0,"snapleft")) (step 2 (3680,224,800,1416) "snapright")
check "tolerates rounding" (Some(0,"snapright")) (step 1 (2,26,800,1053) "snapleft")
check "requires full reserved height" (Some(1,"snapleft")) (step 1 (0,24,800,700) "snapleft")
check "full width must first become half" (Some(1,"snapleft")) (step 1 (0,24,1920,1056) "snapleft")
let irregular = [area 0 0 1000 800; area -1000 1000 1000 800; area -2200 0 1000 800]
check "vertical overlap preferred" (Some(2,"snapright")) (SnapGeometry.horizontalStep 1.0 3 0 (0,24,500,776) irregular "snapleft")
check "diagonal fallback" (Some(1,"snapright")) (SnapGeometry.horizontalStep 1.0 3 0 (0,24,500,776) (List.take 2 irregular) "snapleft")
let single = [area -700 100 1400 900]
check "single display left wraps right" (Some(0,"snapright")) (SnapGeometry.horizontalStep 1.0 3 0 (-700,124,600,876) single "snapleft")
check "single display right wraps left" (Some(0,"snapleft")) (SnapGeometry.horizontalStep 1.0 3 0 (100,124,600,876) single "snapright")
check "single unsnapped still snaps in requested direction" (Some(0,"snapleft")) (SnapGeometry.horizontalStep 1.0 3 0 (-500,200,600,600) single "snapleft")
let shuffled = [areas.[2]; areas.[0]; areas.[1]]
check "wrap uses geometry rather than list order" (Some(0,"snapright")) (SnapGeometry.horizontalStep 1.0 3 1 (-1600,24,800,876) shuffled "snapleft")
check "reverse wrap uses geometry rather than list order" (Some(1,"snapleft")) (SnapGeometry.horizontalStep 1.0 3 0 (3680,224,800,1416) shuffled "snapright")
let offset = [area 0 0 1000 800; area 1000 0 1000 800; area 2400 1200 1600 900]
check "wrap selects horizontal extreme despite vertical gap" (Some(2,"snapright")) (SnapGeometry.horizontalStep 1.0 3 0 (0,24,500,776) offset "snapleft")
// Each display contributes two snap positions to a complete repeated-click cycle.
for direction in ["snapleft"; "snapright"] do
    let mutable current = 0
    let mutable snapped = direction
    let visited = System.Collections.Generic.HashSet<int * string>()
    for _ in 1 .. 6 do
        check "each position visited once before looping" true (visited.Add(current,snapped))
        let _, (x,y,w,h) = areas.[current]
        let width = w / 2
        let rect = (if snapped = "snapleft" then x else x+w-width), y, width, h
        match step current rect direction with
        | Some(index, next) -> current <- index; snapped <- next
        | None -> failwith "loop must always have a destination"
    check "full cycle returns to starting position" (0,direction) (current,snapped)
// Widths treated as full by the existing snap must shrink before advancing.
for scale in [1.0; 1.25; 1.5; 2.0; 3.0] do
    let tolerance = int (ceil (3.0 * scale))
    for gap in [tolerance - 1; tolerance; tolerance + 1] do
        let width = 1920 - gap
        for direction in ["snapleft"; "snapright"] do
            let x = if direction = "snapleft" then 0 else gap
            let expected = Some(1, direction)
            check "near-full width stays local beyond pixel tolerance" expected
                (SnapGeometry.horizontalStep scale 3 1 (x,24,width,1056) areas direction)
            check "percentage halves all near-full widths" true
                (SnapGeometry.keepSnapLength scale 1920 width = 960)
let stacked = [area 0 0 1200 900; area 0 900 1200 900]
for index in [0; 1] do
    for direction in ["snapleft"; "snapright"] do
        let x = if direction = "snapleft" then 0 else 600
        let opposite = if direction = "snapleft" then "snapright" else "snapleft"
        check "equal horizontal centers prefer the current display" (Some(index,opposite))
            (SnapGeometry.horizontalStep 1.0 3 index (x,24+index*900,600,876) stacked direction)
let slots = [AddTabButton.GroupMenu; AddTabButton.Settings; AddTabButton.SnapPanel; AddTabButton.SnapLeft; AddTabButton.SnapRight; AddTabButton.SnapUp; AddTabButton.SnapDown; AddTabButton.SnapTopLeft; AddTabButton.SnapTopRight; AddTabButton.SnapBottomLeft; AddTabButton.SnapBottomRight; AddTabButton.SnapMaximize]
for width in [0; 20; 120; 400; 1000] do
 for closeStart in [false; true] do
  for closeEnd in [false; true] do
   for showAdd in [false; true] do
    let layout = AddTabButton.layoutWithTools 24 width true showAdd closeStart closeEnd slots (0,0)
    check "nonnegative tab length" true (layout.tabLength >= 0)
    check "leading slot order" (if layout.menuEnds.IsEmpty then [] else slots) layout.toolSlots
    let ends = AddTabButton.followingMenuEnds layout 0 [] 0.0
    check "all leading reservations" layout.menuEnds ends
    for _, at, size in layout.closeEnds @ ends do
     check "buttons inside strip" true (at >= 0 && at + size <= width)
for slot in slots do
 for right in [false; true] do
  let state, _ = AddTabButton.press true false (Some(slot,right)) None
  let _, click = AddTabButton.press false true (Some(slot,right)) state
  check "both buttons click" (Some(slot,right)) click
printfn "PASS: horizontal snap decisions and tool button layout"

// Hidden intermediate states must not reuse a different button's cached glyph.
let leadingLayout slots = AddTabButton.layoutWithTools 24 400 true false false false slots (0,0)
for first in [AddTabButton.GroupMenu; AddTabButton.Settings; AddTabButton.SnapPanel; AddTabButton.SnapLeft; AddTabButton.SnapRight; AddTabButton.SnapUp; AddTabButton.SnapDown; AddTabButton.SnapTopLeft; AddTabButton.SnapTopRight; AddTabButton.SnapBottomLeft; AddTabButton.SnapBottomRight; AddTabButton.SnapMaximize] do
 for second in [AddTabButton.GroupMenu; AddTabButton.Settings; AddTabButton.SnapPanel; AddTabButton.SnapLeft; AddTabButton.SnapRight; AddTabButton.SnapUp; AddTabButton.SnapDown; AddTabButton.SnapTopLeft; AddTabButton.SnapTopRight; AddTabButton.SnapBottomLeft; AddTabButton.SnapBottomRight; AddTabButton.SnapMaximize] do
    let a, b = leadingLayout [first], leadingLayout [second]
    check "single tool reservations stay equal" a.menuEnds b.menuEnds
    check "cache distinguishes glyphs at identical positions" (first=second)
        (AddTabButton.leadingToolKey a = AddTabButton.leadingToolKey b)
let leftRight = leadingLayout [AddTabButton.SnapLeft; AddTabButton.SnapRight]
let rightLeft = leadingLayout [AddTabButton.SnapRight; AddTabButton.SnapLeft]
check "reordered reservations stay equal" leftRight.menuEnds rightLeft.menuEnds
check "cache distinguishes glyph order" false (AddTabButton.leadingToolKey leftRight = AddTabButton.leadingToolKey rightLeft)
printfn "PASS: leading tool cache identity and order"

// Reserve before posting: arbitrary repeat bursts leave only one callback.
let gate = SnapGeometry.StepRequestGate()
let queued = System.Collections.Concurrent.ConcurrentQueue<unit -> unit>()
let mutable executed = 0
let request () =
    if gate.TryAcquire() then queued.Enqueue(fun () ->
        try
            for _ in 1..100 do check "no reentrant step while executing" false (gate.TryAcquire())
            executed <- executed + 1
        finally gate.Release())
System.Threading.Tasks.Parallel.For(0,1000,fun _ -> request()) |> ignore
check "one pending request across threads" 1 queued.Count
let mutable callback = Unchecked.defaultof<unit -> unit>
if queued.TryDequeue(&callback) then callback()
check "repeat burst ends after one step" 1 executed
check "no backlog after release" 0 queued.Count
request()
if queued.TryDequeue(&callback) then callback()
check "next independent press is accepted" 2 executed
printfn "PASS: bounded cross-thread step requests and reentrancy"

// Corner, maximize and panel buttons have distinct, nonempty glyphs at each scale.
for size in [16;24;36;48] do
 let signatures =
  [AddTabButton.SnapTopLeft;AddTabButton.SnapTopRight;AddTabButton.SnapBottomLeft;AddTabButton.SnapBottomRight;AddTabButton.SnapMaximize;AddTabButton.SnapPanel]
  |> List.map (fun slot ->
   use bitmap = new System.Drawing.Bitmap(size,size)
   use graphics = System.Drawing.Graphics.FromImage(bitmap)
   graphics.Clear(System.Drawing.Color.White)
   AddTabButton.drawGlyph graphics (System.Drawing.Rectangle(0,0,size,size)) (float size/24.0) System.Drawing.Color.Black slot
   let pixels = [for y in 0..size-1 do for x in 0..size-1 -> bitmap.GetPixel(x,y).ToArgb()]
   check "corner glyph is visible" true (pixels |> List.exists ((<>) (System.Drawing.Color.White.ToArgb())))
   pixels)
 check "corner, maximize and panel glyphs are distinct" 6 (signatures |> List.distinct |> List.length)
printfn "PASS: distinct corner, maximize and panel button glyphs at four sizes"

// Replay down/up/double-click/up through the production press decisions.
for right in [false; true] do
    let hit = Some(AddTabButton.SnapPanel,right)
    let mutable pressed = None
    let mutable opened = false
    let mutable clicks = 0
    for down, up in [true,false; false,true; AddTabButton.acceptsDoubleClick (Some AddTabButton.SnapPanel),false; false,true] do
        let next, clicked = AddTabButton.press down up hit pressed
        pressed <- next
        if clicked.IsSome then
            clicks <- clicks + 1
            opened <- not opened
    check "double click leaves snap panel open" true opened
    check "double click toggles once" 1 clicks
    let next, _ = AddTabButton.press true false hit pressed
    let _, clicked = AddTabButton.press false true hit next
    if clicked.IsSome then opened <- not opened
    check "next independent click closes panel" false opened
for slot in [AddTabButton.Settings; AddTabButton.GroupMenu; AddTabButton.CloseAll true; AddTabButton.CloseAll false] do
    check "existing single-action buttons suppress double click" false (AddTabButton.acceptsDoubleClick (Some slot))
for slot in [AddTabButton.SnapLeft; AddTabButton.SnapRight; AddTabButton.SnapUp; AddTabButton.SnapDown; AddTabButton.SnapTopLeft; AddTabButton.SnapTopRight; AddTabButton.SnapBottomLeft; AddTabButton.SnapBottomRight; AddTabButton.SnapMaximize; AddTabButton.AtStart; AddTabButton.AtEnd] do
    check "existing repeat buttons still accept double click" true (AddTabButton.acceptsDoubleClick (Some slot))
printfn "PASS: snap panel double-click and independent-click sequences"

// Empty strips reserve real tools independently of the add-tab preference.
for width in [0; 1; 16; 71; 72; 80; 95; 96; 143; 150; 191; 192; 400] do
 for showAdd in [false; true] do
  for closeStart, closeEnd in [false,false; true,false; false,true] do
   let tools = [AddTabButton.GroupMenu; AddTabButton.Settings; AddTabButton.SnapLeft]
   let empty = AddTabButton.layoutWithTools 24 width false showAdd closeStart closeEnd tools (0,0)
   let occupied = AddTabButton.layoutWithTools 24 width true false closeStart closeEnd tools (0,0)
   check "empty edge never reserves plus" 0 empty.addLength
   let count = tools.Length + (if closeStart || closeEnd then 1 else 0)
   if width >= 48*count then check "empty tools retain occupied order and sizes" occupied empty
   let shown = (empty.closeEnds @ empty.menuEnds) |> List.map (fun (_,_,size) -> size)
   check "empty tools stay until they no longer fit" (if width >= 24*count then List.replicate count 24 else []) shown
   for bar in [false; true] do
    let layout = if bar then AddTabButton.withTitleGap 24 empty else empty
    for centered, atEnd in [false,false; false,true; true,false; true,true] do
     let anchors, leading, origin = AddTabButton.emptyToolPositions layout centered atEnd 24 (0,0)
     let expected = if centered then float layout.tabLength / 2.0 elif atEnd then float layout.tabLength else 0.0
     check "empty anchor follows the edge default" expected origin
     let ends = AddTabButton.followingCloseEnds layout leading anchors origin @ AddTabButton.followingMenuEnds layout leading anchors origin
     check "every empty tool remains within the strip" true (ends |> List.forall (fun (_,at,size) -> at>=0 && at+size<=width))
     check "empty anchors do not create plus slots" [] (AddTabButton.slots false false)
printfn "PASS: empty edge tools, no plus reservation, default alignment and narrow strips"

#r "System.Drawing"
#load "SnapPanelLayout.fs"
open System.Drawing
open Bemo

let check name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

// Synthetic popup rectangles represent the final native window position, after flips.
let cases = [
    "ordinary popup", Rectangle(0,0,1920,1080), Rectangle(120,180,240,600), Size(560,400), Point(120,180)
    "popup flipped above opener", Rectangle(0,0,1920,1080), Rectangle(120,500,240,500), Size(560,400), Point(120,500)
    "popup flipped left of opener", Rectangle(0,0,1920,1080), Rectangle(1100,180,600,600), Size(560,400), Point(1100,180)
    "panel wider than popup near right edge", Rectangle(0,0,1920,1080), Rectangle(1680,180,240,600), Size(560,400), Point(1360,180)
    "panel taller than popup near bottom edge", Rectangle(0,0,1920,1080), Rectangle(120,900,240,160), Size(560,400), Point(120,680)
    "both trailing edges clamp", Rectangle(0,0,1920,1080), Rectangle(1680,900,240,160), Size(560,400), Point(1360,680)
    "negative monitor origin", Rectangle(-1920,-900,1920,1080), Rectangle(-1500,-800,240,600), Size(560,400), Point(-1500,-800)
    "reserved work area leading edges", Rectangle(32,40,1888,1040), Rectangle(0,0,240,600), Size(560,400), Point(32,40)
    "oversized panel anchors to work origin", Rectangle(-800,40,800,600), Rectangle(-600,200,240,300), Size(1000,900), Point(-800,40)
]
for scale in [1;2;3] do
    let point (p: Point) = Point(p.X*scale,p.Y*scale)
    let size (s: Size) = Size(s.Width*scale,s.Height*scale)
    let rect (r: Rectangle) = Rectangle(point r.Location,size r.Size)
    for name,work,popup,panel,expected in cases do
        let anchor = SnapPanelLayout.MenuWindow(rect popup)
        check (name + " monitor and DPI reference") (point popup.Location) (SnapPanelLayout.anchorPoint anchor)
        check name (point expected) (SnapPanelLayout.placement (rect work) (size panel) anchor)

// Popup height and item positions must not shift the panel origin.
for height in [40;300;700] do
    check "menu height does not move the panel" (Point(120,180))
        (SnapPanelLayout.placement (Rectangle(0,0,1920,1080)) (Size(560,400))
            (SnapPanelLayout.MenuWindow(Rectangle(120,180,240,height))))

let work = Rectangle(0,0,1920,1080)
let panel = Size(560,400)
for name,button,expected in [
    "direct button opens below", Rectangle(150,100,80,24), Point(150,124)
    "direct button still flips above", Rectangle(150,1040,80,24), Point(150,640)
    "direct button still aligns right", Rectangle(1860,100,60,24), Point(1360,124)
    "direct button near the right edge stops at the work area edge", Rectangle(1500,100,60,24), Point(1360,124)
] do
    check name expected (SnapPanelLayout.placement work panel (SnapPanelLayout.ToolButton button))
check "direct button monitor reference remains its bottom left" (Point(150,124))
    (SnapPanelLayout.anchorPoint (SnapPanelLayout.ToolButton(Rectangle(150,100,80,24))))
check "cursor placement retains work-area clamp" (Point(1360,680))
    (SnapPanelLayout.placement work panel (SnapPanelLayout.Cursor(Point(1900,1000))))
printfn "SnapPanelPlacement: PASS"

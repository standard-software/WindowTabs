#r "System.Drawing"
#load "SnapGeometry.fs"
#load "SnapPanelLayout.fs"
open System.Drawing
open Bemo
let check name expected actual = if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual
check "Move precedes Normal" [|SnapPanelLayout.Move;SnapPanelLayout.Snap None;SnapPanelLayout.Snap(Some 90);SnapPanelLayout.Snap(Some 70);SnapPanelLayout.Snap(Some 50);SnapPanelLayout.Snap(Some 30)|] SnapPanelLayout.modes
check "Move label uses existing localization" "MoveEdgeMenu" (SnapPanelLayout.modeLabel id SnapPanelLayout.Move)
let positions=[|"topleft";"top";"topright";"left";"movecenter";"right";"bottomleft";"bottom";"bottomright"|]
for screen in [Rectangle(0,0,320,240);Rectangle(-300,-200,301,199)] do
    let cells=SnapPanelLayout.cellsForMode screen SnapPanelLayout.Move
    check "Move is a nine-cell grid" [|0..8|] (cells |> Array.map fst)
    for region,cell in cells do
        let command,percent=SnapPanelLayout.actionForMode SnapPanelLayout.Move region
        check "pure move never has percentage" None percent
        check "reuses move position tokens" (Some positions.[region]) (SnapPanelLayout.pureMovePosition command)
        check "pure move uses the existing move route" true (command.StartsWith("position:"))
        for x in cell.Left..cell.Right-1 do
            for y in cell.Top..cell.Bottom-1 do
                check "Move draw and hit boundaries agree" (Some(0,region))
                    (SnapPanelLayout.hitForMode [|screen|] SnapPanelLayout.Move (Point(x,y)))
for mode in [SnapPanelLayout.Snap None;SnapPanelLayout.Snap(Some 30);SnapPanelLayout.Snap(Some 90)] do
    let r=Rectangle(0,0,320,240)
    for region,_ in SnapPanelLayout.cellsForMode r mode do
        let command,_=SnapPanelLayout.actionForMode mode region
        check "existing snap modes never enter pure moves" None (SnapPanelLayout.pureMovePosition command)
for area in [(0,24,1000,776);(-1600,-900,1576,876);(2000,40,501,201)] do
    let ax,ay,aw,ah=area
    for w,h in [(300,150);(aw,ah);(aw+100,ah+100);(aw-1,ah-1)] do
        check "pure center never halves or scales" (ax+max 0 ((aw-w)/2),ay+max 0 ((ah-h)/2))
            (SnapGeometry.moveCenterPosition area (w,h))
check "full center move stays full at origin" (0,24) (SnapGeometry.moveCenterPosition (0,24,1000,800) (1000,800))
check "percentage center is distinct from full-size center move" (250,224,500,400)
    (SnapGeometry.calculateSnapBoundsWithPercent "snapcenter" 50 (0,24,1000,800))
check "percentage center token never enters a pure move" None (SnapPanelLayout.pureMovePosition "snapcenter")
printfn "SnapPanelMove: PASS"

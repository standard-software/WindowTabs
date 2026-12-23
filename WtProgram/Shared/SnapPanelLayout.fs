namespace Bemo

open System.Drawing

// Pure panel geometry and screen placement.
module SnapPanelLayout =
    let percentages = [|90; 70; 50; 30|]
    // Outer 28% bands keep edges easy to reach and leave a generous center.
    let private cuts start length = [| start; start + length*28/100; start + length*72/100; start + length |]

    // Icon placement uses the same bands as hit testing; these are never drawn as cells.
    let cells (r: Rectangle) (percent: int option) =
        let xs, ys = cuts r.Left r.Width, cuts r.Top r.Height
        [| for row in 0 .. 2 do
               for col in 0 .. 2 do
                   let cell = Rectangle.FromLTRB(xs.[col], ys.[row], xs.[col+1], ys.[row+1])
                   let index = row*3+col
                   if index = 4 && percent.IsSome then
                       let mx, my = cell.Left+cell.Width/2, cell.Top+cell.Height/2
                       yield 9, Rectangle.FromLTRB(cell.Left,cell.Top,cell.Right,my)
                       yield 10, Rectangle.FromLTRB(cell.Left,my,mx,cell.Bottom)
                       yield 11, Rectangle.FromLTRB(mx,my,cell.Right,cell.Bottom)
                   elif percent.IsSome || index = 1 || index = 3 || index = 4 || index = 5 || index = 7 then
                       yield index, cell |]

    let action (percent: int option) index =
        let directions = [|"snaptopleft"; "snaptop"; "snaptopright"; "snapleft"; "snapmaximizedisplay";
                           "snapright"; "snapbottomleft"; "snapbottom"; "snapbottomright";
                           "snapcenter"; "snapcenterhorizontal"; "snapcentervertical"|]
        directions.[index], (if index = 4 then Some 100 else percent)

    let hit (rects: Rectangle array) (percent: int option) (point: Point) =
        rects |> Array.mapi (fun i r ->
            if not (r.Contains(point)) then None
            else
                let xs, ys = cuts r.Left r.Width, cuts r.Top r.Height
                let col = if point.X < xs.[1] then 0 elif point.X >= xs.[2] then 2 else 1
                let row = if point.Y < ys.[1] then 0 elif point.Y >= ys.[2] then 2 else 1
                let region =
                    if row=1 && col=1 then
                        if percent.IsNone then 4
                        elif point.Y < ys.[1] + (ys.[2]-ys.[1])/2 then 9
                        elif point.X < xs.[1] + (xs.[2]-xs.[1])/2 then 10 else 11
                    elif percent.IsSome || row=1 || col=1 then row*3+col
                    else
                        // Standard corners belong to the nearest edge; ties go vertical.
                        let dx = min (point.X-r.Left) (r.Right-1-point.X)
                        let dy = min (point.Y-r.Top) (r.Bottom-1-point.Y)
                        if dx < dy then 3+col else row*3+1
                Some(i, region)) |> Array.tryPick id

    type Mode = Snap of int option | Move

    // Move sits next to the default (Normal) so it is one step away.
    let modes = Array.append [|Move; Snap None|] (percentages |> Array.map (Some >> Snap))

    let private movePositions = [|"topleft";"top";"topright";"left";"movecenter";"right";"bottomleft";"bottom";"bottomright"|]

    let pureMovePosition direction =
        movePositions |> Array.tryFind (fun position -> direction = "position:" + position)

    let cellsForMode r mode =
        match mode with
        | Snap percent -> cells r percent
        | Move ->
            let xs,ys = cuts r.Left r.Width, cuts r.Top r.Height
            [|for row in 0..2 do
                  for col in 0..2 do
                      yield row*3+col, Rectangle.FromLTRB(xs.[col],ys.[row],xs.[col+1],ys.[row+1])|]

    let actionForMode mode index =
        match mode with
        | Snap percent -> action percent index
        | Move -> "position:" + movePositions.[index], None

    let hitForMode (rects: Rectangle array) mode (point: Point) =
        match mode with
        | Snap percent -> hit rects percent point
        | Move ->
            rects |> Array.mapi (fun i r ->
                cellsForMode r mode |> Array.tryPick (fun (region,cell) ->
                    if cell.Contains(point) then Some(i,region) else None)) |> Array.tryPick id

    let modeLabel label = function
        | Move -> label "MoveEdgeMenu"
        | Snap None -> label "SnapPanelStandard"
        | Snap(Some percent) -> sprintf "%d%%" percent

    // A common scale preserves exact topology and relative display sizes.
    // The median long edge starts at the default tab preview size; fit only if needed.
    let arrange scale (available: Size) (displays: Rectangle array) =
        if displays.Length = 0 then [||], Size.Empty
        else
            let union = displays |> Array.reduce (fun a b -> Rectangle.Union(a,b))
            let edges = displays |> Array.map (fun r -> max r.Width r.Height) |> Array.sort
            let ratio = min (320.0 * scale / float edges.[edges.Length/2])
                            (min (float available.Width / float union.Width) (float available.Height / float union.Height))
            let project (r: Rectangle) = Rectangle(int (float (r.X-union.X)*ratio), int (float (r.Y-union.Y)*ratio),
                                                  max 1 (int (float r.Width*ratio)), max 1 (int (float r.Height*ratio)))
            displays |> Array.map project, Size(max 1 (int (float union.Width*ratio)), max 1 (int (float union.Height*ratio)))

    let project (source: Rectangle) (destination: Rectangle) (bounds: Rectangle) =
        Rectangle.FromLTRB(destination.X + int (float (bounds.Left-source.Left)*float destination.Width/float source.Width),
                           destination.Y + int (float (bounds.Top-source.Top)*float destination.Height/float source.Height),
                           destination.X + int (float (bounds.Right-source.Left)*float destination.Width/float source.Width),
                           destination.Y + int (float (bounds.Bottom-source.Top)*float destination.Height/float source.Height))

    let location (work: Rectangle) (size: Size) (anchor: Point) =
        Point(max work.Left (min anchor.X (work.Right-size.Width)),
              max work.Top (min anchor.Y (work.Bottom-size.Height)))

    type Anchor =
        | ToolButton of Rectangle
        | MenuWindow of Rectangle
        | Cursor of Point

    let anchorPoint = function
        | ToolButton r -> Point(r.Left, r.Bottom)
        | MenuWindow r -> r.Location
        | Cursor p -> p

    // Below the opener, left edges aligned; flip up when it does not fit, and stop at the work area's right edge.
    let private belowOrAbove (work: Rectangle) (size: Size) (r: Rectangle) =
        Point((if r.Left + size.Width > work.Right then work.Right - size.Width else r.Left),
              (if r.Bottom + size.Height > work.Bottom then r.Top - size.Height else r.Bottom))

    let placement (work: Rectangle) (size: Size) anchor =
        match anchor with
        | ToolButton r -> location work size (belowOrAbove work size r)
        // Reuse the measured popup origin; only work-area clamping may shift it.
        | MenuWindow r -> location work size r.Location
        | Cursor p -> location work size p

    type PanelLayout = {
        Size: Size
        Scale: float
        Displays: Rectangle array
        Buttons: Rectangle array
        Caption: Rectangle
        Hint: Rectangle
        Cancel: Rectangle
    }

    // Equal content-width slots follow the original mode row. Long labels widen
    // the panel rather than shrinking its font or clipping an individual button.
    let panelWithLabelWidth (measureLabel: float -> int) scale (work: Size) (displays: Rectangle array) =
        let px n = max 1 (int (float n * scale))
        let pad, top, footer, cancelRow = px 12, px 56, px 64, px 44
        let maps, extent = arrange scale (Size(max (px 536) (work.Width-2*pad), max (px 180) (work.Height-top-footer-cancelRow))) displays
        let count, gap = modes.Length, px 4
        let minimumButtonWidth = measureLabel scale + 2 * px 8
        let width = max (max (px 560) (extent.Width+2*pad)) (2*pad+count*(minimumButtonWidth+gap))
        let height = extent.Height+top+footer+cancelRow
        let buttonWidth = (width-2*pad)/count-gap
        let button i = Rectangle(pad+i*(width-2*pad)/count,px 10,buttonWidth,px 32)
        let layout =
            { Size = Size(width,height)
              Scale = scale
              Displays = maps |> Array.map (fun r -> Rectangle(r.X+(width-extent.Width)/2,r.Y+top,r.Width,r.Height))
              Buttons = Array.init count button
              Caption = Rectangle(pad,height-footer-cancelRow,width-2*pad,px 28)
              Hint = Rectangle(pad,height-cancelRow-px 32,width-2*pad,px 28)
              Cancel = Rectangle(width-pad-px 96,height-pad-px 32,px 96,px 32) }
        // Preserve the original pixels unless the panel exceeds the work area.
        // Draw and hit-test the same fitted rectangles, including all controls.
        let fit = min 1.0 (min (float work.Width / float width) (float work.Height / float height))
        if fit >= 1.0 then layout
        else
            let coord n = int (float n * max 0.0 fit)
            let rect (r: Rectangle) =
                Rectangle.FromLTRB(coord r.Left, coord r.Top, coord r.Right, coord r.Bottom)
            { Size = Size(coord width, coord height)
              Scale = scale * max 0.0 fit
              Displays = layout.Displays |> Array.map rect
              Buttons = layout.Buttons |> Array.map rect
              Caption = rect layout.Caption
              Hint = rect layout.Hint
              Cancel = rect layout.Cancel }

    // Geometry-only callers can omit labels; production always supplies measurement.
    let panel scale work displays = panelWithLabelWidth (fun _ -> 0) scale work displays

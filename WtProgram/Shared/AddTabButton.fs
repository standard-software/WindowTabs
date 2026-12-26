namespace Bemo

// The add-tab button ([+]) of a tab strip. It is not a tab: it is in no
// order, cannot be selected and cannot be moved. A strip that shows one lays
// its tabs out in a strip one button shorter (the place kept at the far end),
// so the layout and the drop position of a dragged tab are calculated exactly
// as without it, only in a shorter strip. The buttons are drawn and hit
// outside that layout. Nothing here depends on a window or a tab's identity.
module AddTabButton =

    /// Snapshot action targets in visual order; the active tab is implicit.
    let launchTargets order active selected =
        order |> List.filter (fun tab -> Some tab = active || Set.contains tab selected)

    /// Missing paths are skipped without collapsing equal executables.
    let launchPrograms targets paths =
        targets |> List.choose (fun tab ->
            Map.tryFind tab paths |> Option.bind (fun path ->
                if System.String.IsNullOrWhiteSpace path then None else Some(tab, path)))

    /// Only a multi-selection needs to retain the former active tab.
    let selectionToRetain order active selected =
        match launchTargets order active selected with
        | _ :: _ :: _ as targets -> targets
        | _ -> []

    type Retention<'id when 'id: comparison> = {
        originalActive: 'id
        selected: Set<'id>
        arrival: 'id option
    }

    // Consume the batch on its first arrival, retaining only that window's
    // deferred activation. Residual requests cannot arm another transfer.
    let observeArrival hwnd retention =
        if retention.arrival.IsSome then retention else { retention with arrival = Some hwnd }

    // Only transfer the original active tab, never replay the selected set.
    // A changed selection or an ordinary foreground change cancels the transfer.
    // Other batch arrivals may precede this batch without consuming its wait.
    let advanceRetention members active batchForeground selected retention =
        let applying = active <> Some retention.originalActive && active.IsSome && active = retention.arrival
        let next = if applying then Set.remove active.Value selected else selected
        let expected = Set.intersect members retention.selected
        let unchanged = Set.remove retention.originalActive next = expected
        if not unchanged || not (Set.contains retention.originalActive members) then selected, None
        else
            match active with
            | Some arrival when arrival <> retention.originalActive && retention.arrival = Some arrival ->
                Set.add retention.originalActive next, None
            | Some _ when batchForeground -> selected, Some retention
            | Some current when current <> retention.originalActive -> selected, None
            | _ -> selected, Some retention

    /// The group of tabs a button belongs to: the one against the start of
    /// the strip (left, or top on a left or right strip) or against its end.
    ///
    /// CloseAll identifies a close-all button ([x]) at either end of an edge. It looks and is pressed like an add-tab
    /// button and belongs to no group of tabs. At the trailing end it follows
    /// the last add-tab button, or the last tab when add buttons are hidden.
    type Slot =
        | AtStart
        | AtEnd
        | GroupMenu
        | Settings
        | SnapLeft
        | SnapRight
        | SnapUp
        | SnapDown
        | SnapTopLeft
        | SnapTopRight
        | SnapBottomLeft
        | SnapBottomRight
        | SnapMaximize
        | SnapPanel
        | CloseAll of atStart: bool

    // Toggles and menus act once per double click; snap steps may repeat.
    let acceptsDoubleClick hit =
        match hit with
        | Some(CloseAll _) | Some GroupMenu | Some Settings | Some SnapPanel -> false
        | _ -> true

    // Tool buttons suppress both visible and pending tooltips.
    let suppressTooltip hit =
        match hit with
        | None -> false
        | Some _ -> true


    // Cache the six-tooth directions; only size and position vary per draw.
    let private settingsToothDirections =
        [| for i in 0 .. 5 do
            let angle = -90.0 + float i * 60.0
            for offset, atRoot in [ -30.0, true; -23.0, true; -15.0, false; 15.0, false; 23.0, true ] do
                let radians = (angle + offset) * System.Math.PI / 180.0
                yield float32 (cos radians), float32 (sin radians), atRoot |]

    let private drawSnapPanel (g: System.Drawing.Graphics) (pen: System.Drawing.Pen) cx cy half =
        // Four placement cells, with the upper-left cell selected.
        let height = half * 0.8f
        use fill = new System.Drawing.SolidBrush(pen.Color)
        g.FillRectangle(fill, cx - half, cy - height, half, height)
        pen.LineJoin <- System.Drawing.Drawing2D.LineJoin.Round
        g.DrawRectangle(pen, cx - half, cy - height, half * 2.0f, height * 2.0f)
        g.DrawLine(pen, cx, cy - height, cx, cy + height)
        g.DrawLine(pen, cx - half, cy, cx + half, cy)

    /// Shared transparent glyph for strip buttons and settings previews.
    let drawGlyph (g: System.Drawing.Graphics) (r: System.Drawing.Rectangle) (scale: float) (color: System.Drawing.Color) slot =
        let state = g.Save()
        try
            // Glyphs occupy 55-62% of the button thickness, including strokes.
            let thickness = float32 (min r.Width r.Height)
            use plus = new System.Drawing.Pen(color, max 1.0f (thickness * 0.065f))
            let cx = float32 r.X + float32 (r.Width - 1) / 2.0f
            let cy = float32 r.Y + float32 (r.Height - 1) / 2.0f
            let half = thickness * 0.275f
            g.SmoothingMode <- System.Drawing.Drawing2D.SmoothingMode.AntiAlias
            if slot = GroupMenu then
                // Match the cross stroke length and weight; keep all edges horizontal.
                let spacing = half * 0.75f
                for y in [cy - spacing; cy; cy + spacing] do
                    g.DrawLine(plus, cx - half, y, cx + half, y)
            elif slot = Settings then
                // Candidate C: six broad, rounded teeth and a large open hub.
                let radius = thickness * 0.62f / 2.0f
                let root = radius * 0.76f
                let hole = thickness * 0.62f * 0.45f / 2.0f
                let teeth = settingsToothDirections |> Array.map (fun (dx, dy, atRoot) ->
                    let toothRadius = if atRoot then root else radius
                    System.Drawing.PointF(cx + toothRadius * dx, cy + toothRadius * dy))
                let mix (a: System.Drawing.PointF) (b: System.Drawing.PointF) t =
                    System.Drawing.PointF(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t)
                let count = teeth.Length
                let incoming i = mix teeth.[i] teeth.[(i + count - 1) % count] 0.28f
                let outgoing i = mix teeth.[i] teeth.[(i + 1) % count] 0.28f
                use gear = new System.Drawing.Drawing2D.GraphicsPath(System.Drawing.Drawing2D.FillMode.Alternate)
                for i in 0 .. count - 1 do
                    let a, b, c = incoming i, teeth.[i], outgoing i
                    gear.AddBezier(a, mix a b (2.0f / 3.0f), mix c b (2.0f / 3.0f), c)
                    gear.AddLine(c, incoming ((i + 1) % count))
                gear.CloseFigure()
                gear.AddEllipse(cx - hole, cy - hole, hole * 2.0f, hole * 2.0f)
                use fill = new System.Drawing.SolidBrush(color)
                g.FillPath(fill, gear)
            elif slot = SnapLeft || slot = SnapRight then
                // A bracket marks the screen edge, separate from the inward arrow.
                let direction = if slot = SnapLeft then -1.0f else 1.0f
                let x offset = cx + direction * half * offset
                g.DrawLine(plus, x 1.0f, cy - half, x 1.0f, cy + half)
                g.DrawLine(plus, x 1.0f, cy - half, x 0.55f, cy - half)
                g.DrawLine(plus, x 1.0f, cy + half, x 0.55f, cy + half)
                g.DrawLine(plus, x -1.0f, cy, x 0.25f, cy)
                g.DrawLine(plus, x -0.35f, cy - half * 0.6f, x 0.25f, cy)
                g.DrawLine(plus, x -0.35f, cy + half * 0.6f, x 0.25f, cy)
            elif slot = SnapUp || slot = SnapDown then
                let direction = if slot = SnapUp then -1.0f else 1.0f
                let y offset = cy + direction * half * offset
                g.DrawLine(plus, cx - half, y 1.0f, cx + half, y 1.0f)
                g.DrawLine(plus, cx - half, y 1.0f, cx - half, y 0.55f)
                g.DrawLine(plus, cx + half, y 1.0f, cx + half, y 0.55f)
                g.DrawLine(plus, cx, y -1.0f, cx, y 0.25f)
                g.DrawLine(plus, cx - half * 0.6f, y -0.35f, cx, y 0.25f)
                g.DrawLine(plus, cx + half * 0.6f, y -0.35f, cx, y 0.25f)
            elif slot = SnapTopLeft || slot = SnapTopRight || slot = SnapBottomLeft || slot = SnapBottomRight then
                // A corner bracket and diagonal arrow share the cardinal glyph proportions.
                let dx = if slot = SnapTopLeft || slot = SnapBottomLeft then -1.0f else 1.0f
                let dy = if slot = SnapTopLeft || slot = SnapTopRight then -1.0f else 1.0f
                let x offset = cx + dx * half * offset
                let y offset = cy + dy * half * offset
                g.DrawLine(plus, x -0.3f, y 1.0f, x 1.0f, y 1.0f)
                g.DrawLine(plus, x 1.0f, y -0.3f, x 1.0f, y 1.0f)
                g.DrawLine(plus, x -1.0f, y -1.0f, x 0.3f, y 0.3f)
                g.DrawLine(plus, x -0.4f, y 0.3f, x 0.3f, y 0.3f)
                g.DrawLine(plus, x 0.3f, y -0.4f, x 0.3f, y 0.3f)
            elif slot = SnapMaximize then
                // The full work-area frame distinguishes maximize from corner arrows.
                g.DrawRectangle(plus, cx - half, cy - half, half * 2.0f, half * 2.0f)
                g.DrawLine(plus, cx - half, cy - half * 0.55f, cx + half, cy - half * 0.55f)
            elif slot = SnapPanel then
                drawSnapPanel g plus cx cy half
            elif (match slot with CloseAll _ -> true | _ -> false) then
                // 10 px across on a 24 px button, with a slightly heavier stroke.
                let arm = thickness * (5.0f / 24.0f)
                use cross = new System.Drawing.Pen(color, max 1.0f (thickness * 0.08f))
                g.DrawLine(cross, cx - arm, cy - arm, cx + arm, cy + arm)
                g.DrawLine(cross, cx - arm, cy + arm, cx + arm, cy - arm)
            else
                // 13 px across on a 24 px button.
                let half = thickness * (6.5f / 24.0f)
                g.DrawLine(plus, cx - half, cy, cx + half, cy)
                g.DrawLine(plus, cx, cy - half, cx, cy + half)
        finally g.Restore(state)

    /// Draw the complete button with the caller's current appearance colors.
    let drawButton (g: System.Drawing.Graphics) (r: System.Drawing.Rectangle) scale
                   (fillColor: System.Drawing.Color, borderColor: System.Drawing.Color, textColor: System.Drawing.Color) slot =
        let state = g.Save()
        try
            g.SmoothingMode <- System.Drawing.Drawing2D.SmoothingMode.None
            use fill = new System.Drawing.SolidBrush(fillColor)
            use border = new System.Drawing.Pen(borderColor, 1.0f)
            g.FillRectangle(fill, r)
            g.DrawRectangle(border, r.X, r.Y, r.Width - 1, r.Height - 1)
            drawGlyph g r scale textColor slot
        finally g.Restore(state)

    /// How long a button is along its strip: `wanted` (a tab's height), or
    /// nothing when the strip is too short to keep a button's place.
    let length (wanted: int) (stripLength: int) =
        if wanted > 0 && stripLength >= 2 * wanted then wanted else 0

    /// Match neighbouring outlines, retaining negative spacing as overlap.
    let offsets (leading, trailing) overlap =
        let gap = leading + trailing - overlap
        gap - leading, gap - trailing

    // tabStart, before, after and closeReservation are signed and may be
    // negative: exposed body edges return outline padding to the tab area.
    type Layout = {
        closeEnds: (bool * int * int) list
        menuEnds: (bool * int * int) list
        toolSlots: Slot list
        closeReservation: int
        tabStart: int
        tabLength: int
        addLength: int
        before: int
        after: int
        titleGap: int
        titleLeadingGap: int
    }

    /// Equal reservations can contain different glyphs; cache both identity and geometry.
    let leadingToolKey (layout: Layout) = layout.menuEnds, layout.toolSlots

    // Tabs may use the neighbouring buttons' space, but not cross the strip ends.
    let private limitOffsets firstSize tailSize (leading, trailing) =
        (if firstSize > 0 then max (-firstSize) leading else leading),
        (if tailSize > 0 then max (-tailSize) trailing else trailing)

    let placementOffsets (layout: Layout) offsets =
        let firstSize = layout.tabStart - layout.before - layout.titleLeadingGap
        let tailSize = layout.addLength + (layout.closeEnds @ layout.menuEnds |> List.sumBy (fun (first, _, size) -> if first then 0 else size))
        limitOffsets firstSize tailSize offsets

    /// Signed reservations return overlapped space to tabs. Buttons share edges.
    let layoutWithTools wanted stripLength hasTabs showAdd atStart atEnd toolSlots (leading, trailing) =
        let total = max 0 stripLength
        let count = (List.filter id [atStart; atEnd] |> List.length) + List.length toolSlots
        // Half of the strip is kept for the tabs. Without tabs, the buttons may fill it.
        let size =
            if count = 0 then 0
            elif hasTabs then length wanted (total / count)
            elif wanted > 0 && total / count >= wanted then wanted
            else 0
        let close =
            [ if atStart && size > 0 then yield true, 0, size
              if atEnd && size > 0 then yield false, total - size, size ]
        let menu =
            [ if size > 0 then
                for i in 0 .. List.length toolSlots - 1 do
                    yield true, (i + (if atStart then 1 else 0)) * size, size ]
        let ends = close @ menu
        let sizes = size * count
        let firstSize = ends |> List.sumBy (fun (first, _, size) -> if first then size else 0)
        let lastSize = sizes - firstSize
        let add = if hasTabs && showAdd then length wanted (total - sizes - (if firstSize > 0 then max 0 leading else 0) - max 0 trailing) else 0
        let leading, trailing = limitOffsets firstSize (lastSize + add) (leading, trailing)
        let before = if firstSize > 0 then min leading (max 0 (total - sizes - add)) else 0
        let after = if lastSize > 0 || add > 0 then min trailing (max 0 (total - sizes - add - before)) else 0
        let reserved = sizes + before + after
        { closeEnds = close; menuEnds = menu; toolSlots = (if size > 0 then toolSlots else []); closeReservation = reserved; tabStart = firstSize + before
          tabLength = max 0 (total - reserved - add); addLength = add; before = before; after = after; titleGap = 0; titleLeadingGap = 0 }

    /// Keep independent grips after the leading buttons and before a trailing
    /// close button. With no close button, keep the original trailing grip.
    /// A leading close button shares the leading grip with the other tools.
    /// Very short strips retain the original grip before adding the new one.
    let withTitleGap wanted (layout: Layout) =
        // Negative shape overlap must never borrow pixels from the grip.
        let before, after = max 0 layout.before, max 0 layout.after
        let adjustment = before - layout.before + after - layout.after
        let available = max 0 (layout.tabLength - adjustment)
        let hasLeadingClose = layout.closeEnds |> List.exists (fun (first, _, _) -> first)
        let hasTrailingClose = layout.closeEnds |> List.exists (fun (first, _, _) -> not first)
        let hasLeading = layout.closeEnds @ layout.menuEnds |> List.exists (fun (first, _, _) -> first)
        let primary = min (max 0 wanted) available
        let leadingGap, trailingGap =
            if hasLeadingClose then
                primary, (if hasTrailingClose then min (max 0 wanted) (available - primary) else 0)
            else
                (if hasLeading then min (max 0 wanted) (available - primary) else 0), primary
        let reserved = leadingGap + trailingGap
        { layout with titleGap = trailingGap; titleLeadingGap = leadingGap
                      tabLength = available - reserved; before = before; after = after
                      closeReservation = layout.closeReservation + adjustment + reserved
                      tabStart = layout.tabStart + before - layout.before + leadingGap }

    /// The bar covers the entire strip in its physical orientation.
    let titleBarRectangle horizontal length thickness =
        if horizontal then System.Drawing.Rectangle(0, 0, max 0 length, max 0 thickness)
        else System.Drawing.Rectangle(0, 0, max 0 thickness, max 0 length)

    /// Expose the body edge of tabs at unoccupied strip ends. Keep button
    /// anchors and neighbour spacing intact; every consumer uses this area.
    /// Title grips occupy their ends just like buttons, including while sliding.
    let withEdgeInsets centered (leading, trailing) (layout: Layout) =
        if centered || layout.tabLength <= 0 then layout else
        let ends = layout.closeEnds @ layout.menuEnds
        let first = if layout.titleLeadingGap > 0 || (ends |> List.exists (fun (first, _, _) -> first)) then 0 else max 0 leading
        let last = if layout.titleGap > 0 || layout.addLength > 0 || (ends |> List.exists (fun (first, _, _) -> not first)) then 0 else max 0 trailing
        { layout with tabStart = layout.tabStart - first
                      tabLength = layout.tabLength + first + last
                      closeReservation = layout.closeReservation - first - last
                      before = layout.before - first; after = layout.after - last }

    /// Match the sprite's floating-point allocation, including the mixed
    /// uniform-to-fixed transition. Callers truncate to integer image widths.
    let tabLengths area count pinnedCount pinnedMax normalMax overlap =
        let normalCount = count - pinnedCount
        let available = float area + float (max 0 (count - 1)) * overlap
        let pinned =
            if count <= 0 || pinnedCount = 0 || normalCount = 0 ||
               (available - float pinnedCount * pinnedMax) / float normalCount >= 1.0 then pinnedMax
            else available / float count
        let normal =
            if normalCount <= 0 then normalMax
            else min normalMax ((available - float pinnedCount * pinned) / float normalCount)
        pinned, normal

    /// Search integer expansion totals, not pairs: widths depend only on
    /// their sum. This also finds fixed points across discontinuous pinned
    /// allocation boundaries. Prefer exact alignment; otherwise retain the
    /// smallest inward gap without exceeding either actual body margin.
    let withFittedEdgeInsets centered maxMargins marginsAt (layout: Layout) =
        if centered || layout.tabLength <= 0 then layout else
        let limit = withEdgeInsets false maxMargins layout
        let mutable best = layout
        let mutable bestGap = System.Int32.MaxValue
        for total in 0 .. limit.tabLength - layout.tabLength do
            let allowed = withEdgeInsets false (marginsAt (layout.tabLength + total)) layout
            let firstMax = layout.tabStart - allowed.tabStart
            let lastMax = allowed.tabLength - layout.tabLength - firstMax
            let first = min firstMax total
            let last = total - first
            if last <= lastMax then
                let gap = firstMax + lastMax - total
                if gap < bestGap then
                    bestGap <- gap
                    best <- withEdgeInsets false (first, last) layout
        best

    /// Convert tab-area buttons exactly once before combining strip anchors.
    let inStripCoordinates offset anchored plus =
        anchored @ (plus |> List.map (fun (slot, rect) -> slot, offset rect))

    let layoutWithMenu wanted stripLength hasTabs showAdd atStart atEnd menuStart offsets =
        layoutWithTools wanted stripLength hasTabs showAdd atStart atEnd (if menuStart then [GroupMenu] else []) offsets

    /// Show a button only for an alignment group containing real tabs.
    let slots (hasStart: bool) (hasEnd: bool) =
        [ if hasStart then yield AtStart
          if hasEnd then yield AtEnd ]

    /// Idle layout preserves order within each alignment. Evaluate only distinct ends.
    let endpointValues isStart needFirst value tabs =
        let startTabs, endTabs = List.partition isStart tabs
        let startTail, endHead, endTail = List.tryLast startTabs, List.tryHead endTabs, List.tryLast endTabs
        let first = if needFirst then List.tryHead (if List.isEmpty startTabs then endTabs else startTabs) else None
        let values = [startTail; endHead; endTail; first] |> List.choose id |> List.distinct |> List.map (fun tab -> tab, value tab)
        let get tab = tab |> Option.map (fun t -> values |> List.find (fun (u, _) -> u = t) |> snd)
        get startTail, get endHead, get endTail, get first

    /// Tab widths are allocated and summed as doubles, while the available
    /// area is in physical pixels. Normalize arithmetic noise at either end
    /// before selecting shape offsets or rounding a following button anchor.
    /// This tolerance is far below one physical pixel at every DPI.
    let fittedExtent area extent =
        let near boundary = abs (extent - boundary) <= 0.0000001
        if near 0.0 then 0.0
        elif near (float area) then float area
        else extent

    /// Where each button starts along the strip. `area` is the length the
    /// tabs are laid out in (the strip less one button), `startEnd` where the
    /// start group ends and `endStart` where the end group starts.
    ///
    /// The end group's button stands in the place kept after the tabs. The
    /// start group's stands right after its last tab: in the free space
    /// between the groups, and left out while that space is too narrow for
    /// it; with no end group it can always fall back on the kept place.
    let positions (area: int) (button: int) (hasStart: bool) (hasEnd: bool) (startEnd: float) (endStart: float) : (Slot * int) list =
        if button <= 0 then []
        else
            // Signed overlap can move the reserved anchor before the strip.
            let area = max 0 area
            slots hasStart hasEnd |> List.choose (fun slot ->
                match slot with
                | CloseAll _ | GroupMenu | Settings | SnapLeft | SnapRight | SnapUp | SnapDown | SnapTopLeft | SnapTopRight | SnapBottomLeft | SnapBottomRight | SnapMaximize | SnapPanel -> None
                | AtEnd -> Some(AtEnd, area)
                | AtStart ->
                    let at = max 0 (int (ceil startEnd))
                    if not hasEnd then Some(AtStart, min at area)
                    elif float (at + button) <= floor endStart then Some(AtStart, at)
                    else None)

    /// Empty bands supply tool anchors only, never add buttons or synthetic tabs.
    let emptyToolPositions (layout: Layout) centered atEnd button (leading, trailing) =
        let origin = if centered then float layout.tabLength / 2.0 elif atEnd then float layout.tabLength else 0.0
        let positions =
            positions (layout.tabLength + layout.after) button (not atEnd || centered) (atEnd && not centered)
                (origin + float trailing) (origin - float leading)
        positions, leading, origin

    /// Without a trailing close button, put the grip before the last plus.
    /// The outermost button then reaches the configured strip end, while the
    /// grip remains reserved outside the tab area. Earlier groups stay put.
    let withTitleGapBeforeLastAdd (layout: Layout) positions =
        let trailingClose = layout.closeEnds |> List.exists (fun (first, _, _) -> not first)
        if layout.addLength <= 0 || layout.titleGap <= 0 || trailingClose || List.isEmpty positions then positions
        else
            let lastSlot = positions |> List.maxBy snd |> fst
            positions |> List.map (fun (slot, at) ->
                slot, at + (if slot = lastSlot then layout.titleGap else 0))

    /// Move leading buttons immediately before the first tab and trailing
    /// buttons with the last add position. Without an
    /// add button, use the same position with the close button's own length.
    /// The reserved end remains the upper bound when tabs fill the strip.
    let private followingEnds (layout: Layout) leading (positions: (Slot * int) list) firstTabStart ends =
        let all = layout.closeEnds @ layout.menuEnds
        let firstSize = all |> List.sumBy (fun (first, _, size) -> if first then size else 0)
        let trailingStart = all |> List.choose (fun (first, at, _) -> if first then None else Some at) |> function [] -> 0 | values -> List.min values
        ends |> List.map (fun (atStart, at, size) ->
            if atStart then
                let leading = if firstTabStart <= 0.0 then layout.before else fst (placementOffsets layout (leading, 0))
                let leading = if layout.titleLeadingGap > 0 then max 0 leading else leading
                true, layout.tabStart - firstSize + at - leading - layout.titleLeadingGap + max 0 (min layout.tabLength (int (floor firstTabStart))), size
            elif List.isEmpty positions then atStart, at, size
            else
                let last = positions |> List.map snd |> List.max
                let afterAdd = (if layout.addLength > 0 then layout.addLength else 0) + layout.titleGap
                false, min at (layout.tabStart + last + afterAdd + at - trailingStart), size)

    let followingCloseEnds layout leading positions firstTabStart = followingEnds layout leading positions firstTabStart layout.closeEnds
    let followingMenuEnds layout leading positions firstTabStart = followingEnds layout leading positions firstTabStart layout.menuEnds

    /// Limit overlap only when the painted rectangle would leave the strip.
    let clampRectangle width height (rect: System.Drawing.Rectangle) =
        let w, h = max 0 (min width rect.Width), max 0 (min height rect.Height)
        System.Drawing.Rectangle(max 0 (min rect.X (width - w)), max 0 (min rect.Y (height - h)), w, h)

    /// Buttons own their full painted rectangles, including overlap with tabs.
    let hitAt (x, y) (buttons: (Slot * System.Drawing.Rectangle) list) =
        buttons |> List.rev |> List.tryPick (fun (slot, r) -> if r.Contains(x, y) then Some slot else None)

    /// Only the same visible group-menu button can dismiss its own menu.
    /// The caller consumes that down event, so no suppression state survives.
    let consumesMenuDismissPress (opened: ('key * Slot) option) (hit: ('key * Slot) option) =
        match opened, hit with
        | Some(owner, GroupMenu), Some(target, GroupMenu) -> owner = target
        | _ -> false

    /// A press on a button and the release that makes it a click: the state
    /// after a mouse button went down or up, and the pressed button when the
    /// release completes a click on it. `hit` is the button under the pointer.
    let press (down: bool) (up: bool) (hit: 'button option) (current: 'button option) : 'button option * 'button option =
        if down then hit, None
        elif up then None, (match current, hit with
                            | Some pressed, Some released when pressed = released -> Some pressed
                            | _ -> None)
        else current, None

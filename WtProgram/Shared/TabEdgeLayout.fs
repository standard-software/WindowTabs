namespace Bemo

// Where the strips of the left, right and bottom edges go, how a left or
// right strip written across lays out its rows, and the room a snap leaves
// for the strips: rectangles and lengths in device pixels as plain integers,
// so that the rules can be checked without a window
// (TabEdgeLayout.Tests.fsx). The top strip keeps its own placement
// (WindowDecorator), sharing the visibility decision here.
//
// Rectangles are (x, y, width, height). `frame` is the group's normalized
// reference rectangle inset by an ordinary member's invisible frame;
// `monitors` contains the
// work areas clipped across the strip to the window's display in four-edge mode.
module TabEdgeLayout =
    open TabEdges

    type Box = int * int * int * int

    /// Choose by stable membership, never by foreground or z-order.
    /// Prefer nonzero success, then failure, then zero, in handle order.
    /// Among failures, prefer the cached member if it is still ordinary.
    /// Stop reading once a nonzero success makes later readings irrelevant.
    let ordinaryFrameReading preferred read members =
        let ordinary =
            members |> List.filter (fun (_, hasMargin) -> not hasMargin)
            |> List.sortBy fst
        let rec choose failed zero remaining =
            match remaining with
            | [] -> if Option.isSome failed then failed else zero
            | (memberId, _) :: rest ->
                let insets = read memberId
                let candidate = Some(memberId, insets)
                match insets with
                | Some value when value <> (0,0,0,0) -> candidate
                | None ->
                    let failed =
                        if Some memberId = preferred || Option.isNone failed then candidate else failed
                    choose failed zero rest
                | _ -> choose failed (if Option.isSome zero then zero else candidate) rest
        choose None None ordinary

    let ordinaryFrameSource members =
        let read memberId =
            members |> List.find (fun (id, _, _) -> id = memberId)
            |> fun (_, _, insets) -> insets
        members |> List.map (fun (id, hasMargin, _) -> id, hasMargin)
        |> ordinaryFrameReading None read |> Option.map fst

    /// Retain a failed reading only for the same member, DPI and window state.
    let frameSample previous source read =
        source |> Option.bind (fun key ->
            match read key with
            | Some insets -> Some(key, insets)
            | None -> previous |> Option.filter (fun (old, _) -> old = key))

    /// All edges share the ordinary member's visible sides, even when a
    /// margin-bearing app is front.
    let ordinaryFrame (left, top, right, bottom) ((x,y,w,h): Box) : Box =
        let cap value = max 0 (min 32 value)
        let left = min (max 0 (w-1)) (cap left)
        let right = min (max 0 (w-left-1)) (cap right)
        let top = min (max 0 (h-1)) (cap top)
        let bottom = min (max 0 (h-top-1)) (cap bottom)
        x+left,y+top,max 1 (w-left-right),max 1 (h-top-bottom)

    /// Top distances use the shared visible sides. Keep the group's vertical
    /// anchor so tab height offsets and snap room retain their existing meaning.
    let topFrame ((fx, _, fw, _): Box) ((_, y, _, h): Box) : Box =
        fx, y, fw, h

    /// Extend coverage along the strip, but keep its thickness on the home
    /// display. A neighbor across that boundary must not prevent folding.
    /// Top-only retains its all-monitor policy; no home means no evidence.
    let placementMonitors edge topOnly (home: Box option) (monitors: Box list) =
        if topOnly then monitors
        else
            match home with
            | None -> []
            | Some ((hx, hy, hw, hh) as homeArea) ->
                homeArea :: monitors
                |> List.choose (fun (mx, my, mw, mh) ->
                    let x, y, w, h =
                        if runsHorizontally edge then
                            let y = max hy my
                            mx, y, mw, min (hy + hh) (my + mh) - y
                        else
                            let x = max hx mx
                            x, my, min (hx + hw) (mx + mw) - x, mh
                    if w > 0 && h > 0 then Some (x, y, w, h) else None)
                |> List.distinct

    // ------------------------------------------------ outside or inside --

    // How much of `strip` one display shows across the strip: its height for
    // a top or bottom strip, its width for a left or right one - counted only
    // where the display and the strip also meet along the strip.
    let private acrossOn (edge: Edge) ((mx, my, mw, mh): Box) ((sx, sy, sw, sh): Box) =
        let ox = min (mx + mw) (sx + sw) - max mx sx
        let oy = min (my + mh) (sy + sh) - max my sy
        if runsHorizontally edge then (if ox > 0 then max 0 oy else 0)
        else (if oy > 0 then max 0 ox else 0)

    // Combine only length intervals whose display shows the full thickness.
    // Merge overlaps so mirrored or overlapping work areas never count twice.
    let private fitsOutside (edge: Edge) (monitors: Box list) ((sx, sy, sw, sh): Box) =
        let horizontal = runsHorizontally edge
        let intervals =
            monitors |> List.choose (fun (mx, my, mw, mh) ->
                let first, last, fullThickness =
                    if horizontal then
                        max mx sx, min (mx + mw) (sx + sw), my <= sy && my + mh >= sy + sh
                    else
                        max my sy, min (my + mh) (sy + sh), mx <= sx && mx + mw >= sx + sw
                if fullThickness && last > first then Some (first, last) else None)
            |> List.sort
        let covered, _ =
            intervals |> List.fold (fun (total, previousEnd) (first, last) ->
                let start = previousEnd |> Option.map (max first) |> Option.defaultValue first
                total + max 0L (int64 last - int64 start), Some (max start last)) (0L, None)
        sw > 0 && sh > 0 && covered * 10L >= int64 (if horizontal then sw else sh) * 9L

    let private showsInsideForStrip edge monitors inside outside visibleOutside =
        not (fitsOutside edge monitors visibleOutside) &&
        (monitors |> List.exists (fun m -> acrossOn edge m inside > acrossOn edge m outside))

    /// Prefer a sufficiently visible outside strip on every edge.
    /// Otherwise retain the existing per-display comparison.
    let showsInside (edge: Edge) (monitors: Box list) (inside: Box) (outside: Box) =
        showsInsideForStrip edge monitors inside outside outside

    /// With the window's monitor resolved, lack of room there is enough.
    /// A straddling frame may put both candidate strips beyond its boundary.
    let showsInsideHome edge monitors outside =
        not (List.isEmpty monitors) && not (fitsOutside edge monitors outside)

    /// The direction a strip takes (5-1): "always inside", or inside only
    /// when outside would leave the screen.
    let goesInside (direction: Direction) (edge: Edge) (monitors: Box list) (inside: Box) (outside: Box) =
        match direction with
        | Direction.AlwaysInside -> true
        | Direction.Outside -> showsInside edge monitors inside outside

    // ------------------------------------------------------- the lengths --

    /// A strip shortened at its two ends by (first, last) - its distances
    /// from the frame's ends, along x for a top or bottom strip and along y
    /// for a left or right one - and never below one pixel.
    let inset (edge: Edge) (first: int, last: int) ((x, y, w, h): Box) : Box =
        let cut length =
            let first = min (max 0 (length - 1)) (max 0 first)
            let last = min (max 0 (length - first - 1)) (max 0 last)
            first, max 1 (length - first - last)
        if runsHorizontally edge then
            let first, length = cut w
            (x + first, y, length, h)
        else
            let first, length = cut h
            (x, y + first, w, length)

    /// A left or right strip where a top or bottom strip (`corners`) covers
    /// one of its ends: the top and bottom strips win the corner, and the
    /// side strip starts below one over its upper half and ends above one
    /// over its lower half (7-2) - TabEdges.sideStripOutside's rule, judged
    /// on the strip itself, so that a corner strip clear of it changes
    /// nothing.
    let belowCorners ((x, y, w, h): Box) (corners: Box list) : Box =
        let middle = y + h / 2
        let mutable first = y
        let mutable last = y + h
        for (ox, oy, ow, oh) in corners do
            let across = ow > 0 && oh > 0 && ox < x + w && x < ox + ow
            let along = oy < y + h && y < oy + oh
            if across && along then
                if oy + oh / 2 < middle then first <- max first (oy + oh)
                else last <- min last oy
        (x, first, w, max 0 (last - first))

    // -------------------------------------------- a strip written across --

    /// The columns between the frame's side and the edge of the display
    /// there (6-1): measured on the display the column just outside the
    /// frame is on - of those, the one that shares most of the frame's
    /// height. 0 when that column is on no display: the frame stands at, or
    /// past, the edge of the screen.
    let sideGap (edge: Edge) (monitors: Box list) ((fx, fy, fw, fh): Box) =
        let isLeft = edge = Edge.Left
        let column = if isLeft then fx - 1 else fx + fw
        let shared (_, my, _, mh) = min (my + mh) (fy + fh) - max my fy
        monitors
        |> List.filter (fun (mx, _, mw, _ as m) -> mx <= column && column < mx + mw && shared m > 0)
        |> function
            | [] -> 0
            | found ->
                let (mx, _, mw, _) = found |> List.maxBy shared
                if isLeft then fx - mx else mx + mw - (fx + fw)

    /// How wide a strip written across stands outside (6-1): as wide as the
    /// tab width setting, narrower when the gap is, and down to the icon.
    /// None when not even the icon fits: then the icon-wide strip goes
    /// inside the window (and the window does not move).
    let acrossWidth (maxWidth: int) (iconWidth: int) (gap: int) =
        let width = min maxWidth gap
        if width >= min maxWidth iconWidth then Some(width) else None

    /// A row written across, shown by its icon alone: the padding at both
    /// ends, the icon, and the one-pixel hairline on the window's side.
    let iconOnlyWidth (padding: int) (iconSize: int) = padding * 2 + iconSize + 1

    /// The icon of a row `length` long: the icon of a top tab of that
    /// height (16 to 24 design pixels, 8 less than the tab, which is the
    /// strip less its hairline), never taller than the row. `px` turns
    /// design pixels into the display's.
    let rowIconSize (px: int -> int) (length: int) =
        max 1 (min (min (max (px 16) (length - px 8)) (px 24)) (length - 2))

    // --------------------------------------------------------- placing --

    /// One edge's strip as the placement needs it, every length already in
    /// the device pixels of the edge's display.
    type EdgeSpec = {
        edge: Edge
        direction: Direction
        /// A left or right strip written across (rows of text).
        across: bool
        /// Across the strip: the tab height of a bottom strip or a strip
        /// written upwards, the tab width setting of a strip written across.
        thickness: int
        /// A strip written across, shown by the icons alone
        /// (iconOnlyWidth); the thickness elsewhere.
        minThickness: int
        /// From the frame's ends: [left][right] on the bottom edge,
        /// [top][bottom] on a left or right one.
        outsideDistance: int * int
        insideDistance: int * int
        /// Appearance offset retained for callers; bottom placement and snap
        /// reserve ignore it so the outside strip starts just below the frame.
        heightOffset: int
    }

    type Placement = {
        rect: Box
        inside: bool
    }

    /// Where a bottom, left or right strip goes. The bottom strip stands
    /// below the frame, or inside its bottom; a left or right strip beside
    /// the frame or inside its side, cut short where a top or bottom strip
    /// (`corners`) takes the corner. Written across, a strip beside the
    /// frame narrows to the gap to the display's edge, and when not even the
    /// icons fit it goes inside, as wide as the icons (6-1); "always inside"
    /// puts the whole width inside (5-3). The distances are the outside ones
    /// for a strip outside and the inside ones for a strip inside.
    let place (spec: EdgeSpec) ((fx, fy, fw, fh) as frame: Box) (monitors: Box list) (corners: Box list) : Placement =
        let t = max 1 spec.thickness
        match spec.edge with
        | Edge.Top -> invalidArg "spec" "the top strip is WindowDecorator's"
        | Edge.Bottom ->
            let t = min t (max 1 fh)
            let outside = inset Edge.Bottom spec.outsideDistance (fx, fy + fh, fw, t)
            let inside = inset Edge.Bottom spec.insideDistance (fx, fy + fh - t, fw, t)
            let isInside = spec.direction = Direction.AlwaysInside || showsInsideHome Edge.Bottom monitors outside
            { rect = (if isInside then inside else outside); inside = isInside }
        | Edge.Left | Edge.Right ->
            let isLeft = spec.edge = Edge.Left
            let column x w : Box = (x, fy, w, fh)
            let outsideAt w = column (if isLeft then fx - w else fx + fw) w
            let insideAt w =
                let w = min w (max 1 fw)
                column (if isLeft then fx else fx + fw - w) w
            let finish isInside (strip: Box) =
                let distance = if isInside then spec.insideDistance else spec.outsideDistance
                { rect = belowCorners (inset spec.edge distance strip) corners; inside = isInside }
            let sideShowsInside outside =
                showsInsideHome spec.edge monitors (belowCorners outside corners)
            if spec.across then
                match spec.direction with
                | Direction.AlwaysInside -> finish true (insideAt t)
                | Direction.Outside ->
                    // End distances and corners affect the usable width on
                    // the window's display, supplied by the placement caller.
                    let preferredWidth =
                        monitors
                        |> List.choose (fun m -> acrossWidth t spec.minThickness (sideGap spec.edge [m] frame))
                        |> List.sortDescending
                        |> List.tryFind (fun w -> fitsOutside spec.edge monitors (finish false (outsideAt w)).rect)
                    let width =
                        match preferredWidth with
                        | Some _ -> preferredWidth
                        | None -> acrossWidth t spec.minThickness (sideGap spec.edge monitors frame)
                    match width with
                    | Some(w) ->
                        let outside = inset spec.edge spec.outsideDistance (outsideAt w)
                        if sideShowsInside outside then
                            finish true (insideAt (min t spec.minThickness))
                        else finish false (outsideAt w)
                    | None -> finish true (insideAt (min t spec.minThickness))
            else
                let outside = inset spec.edge spec.outsideDistance (outsideAt t)
                let isInside = spec.direction = Direction.AlwaysInside || sideShowsInside outside
                finish isInside (if isInside then insideAt t else outsideAt t)

    // ------------------------------------------ the rows of a strip written across --

    type Rows = {
        length: int
        overlap: int
        band: int
        icon: int
    } with
        /// From one row's start to the next: height less effective overlap.
        member this.pitch = max 1 (this.length - this.overlap)

    /// Horizontal rows use the top tab's height and corner band. Font metrics
    /// do not change the outline. Keep a positive pixel pitch.
    let rowsOf (px: int -> int) (tabHeight: int) (tabOverlap: int) =
        let length = max 1 (tabHeight - 1)
        let icon = rowIconSize px length
        let overlap = max (length - System.Int32.MaxValue) (min (length - 1) tabOverlap)
        { length = length; overlap = overlap; band = max 0 (px 18); icon = icon }

    /// Add the top tab's end margins around a full-height horizontal body.
    let rowsWithMargins px tabHeight tabOverlap (before, after) =
        let bodyLength = max 1 (tabHeight - 1)
        let rows = rowsOf px (tabHeight + before + after) tabOverlap
        { rows with icon = rowIconSize px bodyLength }

    /// Front to back, using the same complete z-order and drag-group ordering
    /// as the top strip, restricted to the tabs on this edge.
    let rowOrder zorder tabs dragGroup =
        let ordered = (zorder |> List.filter (fun t -> List.contains t tabs)) @
                      (tabs |> List.filter (fun t -> not (List.contains t zorder)))
        if List.isEmpty dragGroup then ordered
        else (ordered |> List.filter (fun t -> not (List.contains t dragGroup))) @
             (tabs |> List.filter (fun t -> List.contains t dragGroup))

    /// Along the strip, from the first row's start to the last row's end.
    let contentLength (rows: Rows) (count: int) =
        if count <= 0 then 0 else (count - 1) * rows.pitch + rows.length

    /// The same content padding as a top tab (18 at 100%).
    let rowPadding (px: int -> int) = px 18

    /// The narrowest a row is: its icon alone (iconOnlyWidth) - the width of
    /// a pinned row "icon only", and the least a strip narrows to (6-1).
    let iconOnlyRow (px: int -> int) (rows: Rows) = iconOnlyWidth (rowPadding px) rows.icon

    /// The part of the strip the rows are shown in, as (start, length). All
    /// of it while they fit. When they do not, a scroll button `button` long
    /// takes each end and the rows scroll between them (6-1); a strip too
    /// short for two buttons and a row keeps its whole length and scrolls by
    /// the wheel alone.
    let viewport (rows: Rows) (count: int) (stripLength: int) (button: int) =
        let button = max 0 button
        if contentLength rows count > stripLength && button > 0 && stripLength - 2 * button >= rows.length then
            (button, stripLength - 2 * button)
        else (0, max 0 stripLength)

    /// Whether the strip shows its scroll buttons.
    let scrolls (rows: Rows) (count: int) (stripLength: int) (button: int) =
        fst (viewport rows count stripLength button) > 0

    /// The length the rows are laid out along: the view while they fit, so
    /// that the rows aligned to the end stand at the bottom; all the rows
    /// when they do not, one after the other.
    let layoutLength (rows: Rows) (count: int) (view: int) = max view (contentLength rows count)

    let maxScroll (rows: Rows) (count: int) (view: int) = max 0 (contentLength rows count - max 0 view)

    let clampScroll (rows: Rows) (count: int) (view: int) (scroll: int) =
        max 0 (min (maxScroll rows count view) scroll)

    let pitch (rows: Rows) = rows.pitch

    // The scroll stops a whole row at a time: at the start of a row, and at
    // the very end (maxScroll), where the last row shows whole. `n` rows on
    // from `scroll`, or back from it.
    let private rowsOn (rows: Rows) (count: int) (view: int) (scroll: int) (n: int) =
        let p = pitch rows
        let scroll = clampScroll rows count view scroll
        let target =
            if n = 0 then scroll
            elif n > 0 then (scroll / p + n) * p
            else ((scroll + p - 1) / p + n) * p
        clampScroll rows count view target

    /// After a turn of the wheel (WM_MOUSEWHEEL's delta: 120 a notch,
    /// positive away from the user, towards the first row): a row a notch,
    /// from row start to row start.
    let wheelScroll (rows: Rows) (count: int) (view: int) (scroll: int) (delta: int) =
        let notches = delta / 120
        rowsOn rows count view scroll (-notches)

    /// How many rows a page is (a click on a scroll button): the rows the
    /// view shows whole, less one, so that the row at the edge stays in
    /// sight; never less than one.
    let pageRows (rows: Rows) (view: int) =
        max 1 ((max 0 (view - rows.overlap)) / pitch rows - 1)

    /// A page on, from row start to row start.
    let pageScroll (rows: Rows) (count: int) (view: int) (scroll: int) (down: bool) =
        let page = pageRows rows view
        rowsOn rows count view scroll (if down then page else -page)

    /// A row on (the pointer over a scroll button while a tab is dragged).
    let rowScroll (rows: Rows) (count: int) (view: int) (scroll: int) (down: bool) =
        rowsOn rows count view scroll (if down then 1 else -1)

    /// Keep sub-notch input per edge; positive deltas move towards the first row.
    let accumulateWheel (rows: Rows) count view scroll remainder delta =
        let total = remainder + delta
        wheelScroll rows count view scroll total, total % 120

    /// How many rows are out of sight, wholly or in part, before and after
    /// the view: (before, after).
    let hiddenRows (rows: Rows) (count: int) (view: int) (scroll: int) =
        if count <= 0 then (0, 0)
        else
            let scroll = clampScroll rows count view scroll
            let starts = [ for i in 0 .. count - 1 -> i * pitch rows ]
            let before = starts |> List.filter (fun s -> s < scroll) |> List.length
            let after = starts |> List.filter (fun s -> s + rows.length > scroll + view) |> List.length
            (before, after)

    /// The scroll that shows the row starting at `start` (content
    /// coordinates) whole, moving as little as it can.
    let scrollToShow (rows: Rows) (count: int) (view: int) (scroll: int) (start: int) =
        let scroll = clampScroll rows count view scroll
        let s =
            if start < scroll then start
            elif start + rows.length > scroll + view then ((start + rows.length - view + pitch rows - 1) / pitch rows) * pitch rows
            else scroll
        clampScroll rows count view s

    /// Partition each aligned group at overlap midpoints, independently of
    /// drawing order. End trims match the top strip's shape-specific bounds.
    let rowAt (rows: Rows) (starts: ('id * int) list) (leading: float) (trailing: float) (at: int) : 'id option =
        let sorted = starts |> List.sortBy snd |> List.toArray
        sorted |> Array.mapi (fun i (id, start) ->
            let previous = i > 0 && start - snd sorted.[i - 1] <= rows.pitch
            let next = i + 1 < sorted.Length && snd sorted.[i + 1] - start <= rows.pitch
            let first =
                if previous then float(snd sorted.[i - 1] + rows.length + start) / 2.0
                else float start + leading
            let last =
                if next then float(start + rows.length + snd sorted.[i + 1]) / 2.0
                else float(start + rows.length) - trailing
            if float at >= first && float at < last then Some id else None)
        |> Array.tryPick id

    // ----------------------------------------------------------- snapping --

    /// Room left by a snap (7-1), on each side of the work area.
    type Reserve = {
        top: int
        left: int
        right: int
        bottom: int
    }

    let noReserve = { top = 0; left = 0; right = 0; bottom = 0 }

    /// "Leave room for tabs when snapping", decided with the direction of
    /// each strip, for the destination and from nothing but it: an edge with
    /// tabs that stand outside gets room as thick as its strip - the tab
    /// height, or the tab width setting for a strip written across (Q-J) -
    /// and in that room its strip then stands outside; an edge "always
    /// inside" gets none. Nothing of where the window was, or whether it was
    /// maximised, goes in, so the same snap gives the same rectangle however
    /// often it is made (7-1). The top edge reserves tabHeight less one
    /// when supplied by the caller.
    /// `specs` are the edges other than the top that have tabs, `topHeight`
    /// the top strip's height when it has tabs and is not always inside.
    let snapReserve (enabled: bool) (topHeight: int option) (specs: EdgeSpec list) =
        if not enabled then noReserve
        else
            let room (edge: Edge) =
                match specs |> List.tryFind (fun s -> s.edge = edge) with
                | Some(s) when s.direction = Direction.Outside ->
                    max 0 s.thickness
                | _ -> 0
            { top = (match topHeight with Some(h) -> max 0 (h - 1) | None -> 0)
              left = room Edge.Left
              right = room Edge.Right
              bottom = room Edge.Bottom }

    /// The work area less the room, never less than a pixel either way
    /// (with tabs on edges other than the top; the top edge alone keeps
    /// SnapGeometry.reserveTabHeight's arithmetic as it is): the left and
    /// right rooms are taken together or not at all; the top's is taken
    /// first, as SnapGeometry.reserveTabHeight takes it, then the bottom's -
    /// each only where it leaves some work area. A strip whose room is not
    /// taken then goes inside.
    let reserveArea (r: Reserve) ((ax, ay, aw, ah): Box) : Box =
        let (ax, aw) = if r.left + r.right < aw then (ax + r.left, aw - r.left - r.right) else (ax, aw)
        let (ax, ay, aw, ah) = if r.top < ah then SnapGeometry.reserveTabHeight r.top (ax, ay, aw, ah) else (ax, ay, aw, ah)
        let ah = if r.bottom < ah then ah - r.bottom else ah
        (ax, ay, aw, ah)

    // A candidate can be dormant without being completed. Only a new
    // position notification renews an exhausted button-wait budget.
    module ExternalSnapRetry =
        let delayMs = 250
        let maxButtonChecks = 20
        type State = Idle | Checking of int | ButtonWaiting of int | StateWaiting | NotificationWaiting
        // Use elapsed monotonic time, not another full quiet period per tick.
        let remainingMs settleMs now changedAt = max 0L (int64 settleMs - max 0L (now - changedAt)) |> int
        let timerDelay settleMs state now changedAt =
            match state with
            | ButtonWaiting _ -> delayMs
            | _ -> max 1 (remainingMs settleMs now changedAt)
        let waitsForSettle settleMs state now changedAt =
            match state with
            | ButtonWaiting _ -> false
            | _ -> remainingMs settleMs now changedAt > 0
        type Input = Position | StateChanged | Tick of bool | Blocked | Complete | Reset
        type Action = Nothing | Schedule | Inspect
        let transition state input =
            match input with
            | Reset | Complete -> Idle, Nothing
            | Position ->
                match state with
                | Checking _ | ButtonWaiting _ -> state, Schedule
                | _ -> Checking maxButtonChecks, Schedule
            | StateChanged ->
                match state with
                | StateWaiting -> Checking maxButtonChecks, Schedule
                | _ -> state, Nothing
            | Blocked -> StateWaiting, Nothing
            | Tick held ->
                match state with
                | Checking remaining | ButtonWaiting remaining ->
                    if not held then Checking remaining, Inspect
                    elif remaining > 0 then ButtonWaiting (remaining - 1), Schedule
                    else NotificationWaiting, Nothing
                | _ -> state, Nothing

    // Cheap scheduling gates run before monitor, reserve and DWM reads.
    // Button waits are bounded separately, regardless of the foreground app.
    let externalSnapReadiness mode normal moving held =
        if not (SnapTabMarginMode.externalEnabled mode) then 0
        elif not normal || moving then 1
        elif held then 6
        else 5

    type ExternalSnapRoomMemory = {
        workArea: Box
        before: Box
        after: Box
    }

    // Compare physical edges, so a one-pixel frame rounding difference does
    // not turn an undo or our own echo into another snap request.
    let private sameSnapRoomBox ((x,y,w,h): Box) ((ox,oy,ow,oh): Box) =
        let near a b = abs (a-b) <= 1L
        near (int64 x) (int64 ox) && near (int64 y) (int64 oy) &&
        near (int64 x + int64 w) (int64 ox + int64 ow) &&
        near (int64 y + int64 h) (int64 oy + int64 oh)

    // Foreground changes and repeated location notices are not geometry changes.
    // Compare native rectangles for the same member, before DWM conversion.
    let externalSnapGeometryChanged previous bounds =
        previous |> Option.exists (fun old -> not (sameSnapRoomBox old bounds))

    // Only a known internal write may adopt an asynchronous accepted rectangle.
    // Native snaps and interactive moves retain their pre-operation baseline.
    let acceptInternalSnapGeometry pending normal moving arranged =
        pending && normal && not moving && arranged = 0

    /// Remember only the last snap, including its work area and written result.
    /// An undo or echo preserves it; another boundary placement replaces it.
    /// An arranged window at the before rectangle bypasses the before latch
    /// only with evidence of a new snap (`released`): a verified release of
    /// this member, or a changed native rectangle for this member. A plain
    /// write-back is not arranged. The written-result echo still wins.
    /// Reason codes: 0 disabled, 1 state, 2 remembered, 3 clear, 4 invalid, 5 apply.
    let externalSnapRoom mode normal moving released arranged (remembered: ExternalSnapRoomMemory option)
                         ((ax,ay,aw,ah) as area: Box) ((rx,ry,rw,rh): Box)
                         ((x,y,w,h) as bounds: Box) =
        let left, top = rx-ax, ry-ay
        let right, bottom = ax+aw-rx-rw, ay+ah-ry-rh
        let repeats =
            remembered |> Option.exists (fun previous ->
                previous.workArea = area &&
                (sameSnapRoomBox bounds previous.after ||
                 (sameSnapRoomBox bounds previous.before && not (released && arranged = 1))))
        if not (SnapTabMarginMode.externalEnabled mode) then None, 0, None
        elif not normal || moving then remembered, 1, None
        elif repeats then remembered, 2, None
        elif w <= 0 || h <= 0 || aw <= 0 || ah <= 0 ||
             x < ax-1 || y < ay-1 || x+w > ax+aw+1 || y+h > ay+ah+1 then None, 4, None
        else
            let near a b = abs (a-b) <= 1
            let nx = if left > 0 && near x ax then rx else x
            let ny = if top > 0 && near y ay then ry else y
            let nr = if right > 0 && near (x+w) (ax+aw) then rx+rw else x+w
            let nb = if bottom > 0 && near (y+h) (ay+ah) then ry+rh else y+h
            let target = nx,ny,nr-nx,nb-ny
            if nr <= nx || nb <= ny then None, 4, None
            elif target = bounds then None, 3, None
            else Some {workArea=area; before=bounds; after=target}, 5, Some target

    // Only an unambiguous work-area edge supplies an axis. Full-width or
    // full-height placements have no direction on that axis.
    // A window that already left room for its tabs sits on the reserved
    // area's edge instead of the work area's; both count as that side.
    let externalSnapDirectionWithInsets (mt,ml,mr,mb) ((ax,ay,aw,ah): Box) ((rx,ry,rw,rh): Box) ((x,y,w,h): Box) =
        // Measured DWM insets are physical pixels, independently per edge.
        // Keep the existing one-pixel rounding allowance and no global slack.
        let near inset a b = abs (int64 a - int64 b) <= 1L + int64 (max 0 inset)
        let left, right = (near ml x ax || near ml x rx), (near mr (x+w) (ax+aw) || near mr (x+w) (rx+rw))
        let top, bottom = (near mt y ay || near mt y ry), (near mb (y+h) (ay+ah) || near mb (y+h) (ry+rh))
        let horizontal = if left <> right then (if left then "left" else "right") else ""
        let vertical = if top <> bottom then (if top then "top" else "bottom") else ""
        if w <= 0 || h <= 0 || aw <= 0 || ah <= 0 ||
           x < ax-1 || y < ay-1 || x+w > ax+aw+1 || y+h > ay+ah+1 ||
           (horizontal = "" && vertical = "") then None
        else Some("snap" + vertical + horizontal)

    let externalSnapDirection area reserved bounds =
        externalSnapDirectionWithInsets (0,0,0,0) area reserved bounds

    // Reuse the margin latch and geometry. A detected snap with no reserved
    // margin still gets one alignment pass, without a native placement write.
    let externalSnapDetectionWithInsets insets mode normal moving released arranged remembered area reserved bounds =
        let memory, reason, target = externalSnapRoom mode normal moving released arranged remembered area reserved bounds
        if reason = 3 && (externalSnapDirectionWithInsets insets area reserved bounds).IsSome then
            Some {workArea=area; before=bounds; after=bounds}, 5, None
        else memory, reason, target

    let externalSnapDetection mode normal moving released arranged remembered area reserved bounds =
        externalSnapDetectionWithInsets (0,0,0,0) mode normal moving released arranged remembered area reserved bounds

    /// Clamp a popup on all four sides, limiting its size to the work area.
    let fitPopup ((wx, wy, ww, wh): Box) ((x, y, w, h): Box) : Box =
        let w, h = min w (max 1 ww), min h (max 1 wh)
        max wx (min x (wx + ww - w)), max wy (min y (wy + wh - h)), w, h

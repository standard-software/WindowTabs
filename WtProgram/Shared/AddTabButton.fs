namespace Bemo

// The add-tab button ([+]) of a tab strip. It is not a tab: it is in no
// order, cannot be selected and cannot be moved. A strip that shows one lays
// its tabs out in a strip one button shorter (the place kept at the far end),
// so the layout and the drop position of a dragged tab are calculated exactly
// as without it, only in a shorter strip. The buttons are drawn and hit
// outside that layout. Nothing here depends on a window or a tab's identity.
module AddTabButton =

    /// The group of tabs a button belongs to: the one against the start of
    /// the strip (left, or top on a left or right strip) or against its end.
    ///
    /// CloseAll identifies a close-all button at one end of an edge ([x]). It looks and is pressed like an add-tab
    /// button and belongs to no group of tabs. At the trailing end it follows
    /// the last add-tab button, or the last tab when add buttons are hidden.
    type Slot =
        | AtStart
        | AtEnd
        | CloseAll of atStart: bool

    /// How long a button is along its strip: `wanted` (a tab's height), or
    /// nothing when the strip is too short to keep a button's place.
    let length (wanted: int) (stripLength: int) =
        if wanted > 0 && stripLength >= 2 * wanted then wanted else 0

    let closeEnds (wanted: int) (stripLength: int) atStart atEnd =
        let count = (if atStart then 1 else 0) + (if atEnd then 1 else 0)
        let size = if count = 0 then 0 else length wanted (stripLength / count)
        [ if atStart && size > 0 then yield true, 0, size
          if atEnd && size > 0 then yield false, stripLength - size, size ]

    /// Match neighbouring outlines, retaining negative spacing as overlap.
    let offsets (leading, trailing) overlap =
        let gap = leading + trailing - overlap
        gap - leading, gap - trailing

    type Layout = {
        closeEnds: (bool * int * int) list
        closeReservation: int
        tabStart: int
        tabLength: int
        addLength: int
        before: int
        after: int
    }

    // Tabs may use the neighbouring buttons' space, but not cross the strip ends.
    let private limitOffsets firstSize tailSize (leading, trailing) =
        (if firstSize > 0 then max (-firstSize) leading else leading),
        (if tailSize > 0 then max (-tailSize) trailing else trailing)

    let placementOffsets (layout: Layout) offsets =
        let firstSize = layout.tabStart - layout.before
        let tailSize = layout.addLength + (layout.closeEnds |> List.sumBy (fun (first, _, size) -> if first then 0 else size))
        limitOffsets firstSize tailSize offsets

    /// Signed reservation returns overlapped space to the tabs.
    /// Retain the same offsets for placement; final rectangles are bounded separately.
    /// Adjacent add and close buttons share an edge, with no intervening gap.
    let layout wanted stripLength hasTabs showAdd atStart atEnd (leading, trailing) =
        let total = max 0 stripLength
        let ends = if hasTabs then closeEnds wanted total atStart atEnd else []
        let hasLeading = ends |> List.exists (fun (start, _, _) -> start)
        let hasTrailing = ends |> List.exists (fun (start, _, _) -> not start)
        let sizes = ends |> List.sumBy (fun (_, _, size) -> size)
        let firstSize = ends |> List.tryPick (fun (start, _, size) -> if start then Some size else None) |> Option.defaultValue 0
        let add = if hasTabs && showAdd then length wanted (total - sizes - (if hasLeading then max 0 leading else 0) - max 0 trailing) else 0
        let lastSize = ends |> List.sumBy (fun (first, _, size) -> if first then 0 else size)
        let leading, trailing = limitOffsets firstSize (lastSize + add) (leading, trailing)
        let before = if hasLeading then min leading (max 0 (total - sizes - add)) else 0
        let after = if hasTrailing || add > 0 then min trailing (max 0 (total - sizes - add - before)) else 0
        let reserved = sizes + before + after
        { closeEnds = ends; closeReservation = reserved; tabStart = firstSize + before
          tabLength = max 0 (total - reserved - add); addLength = add; before = before; after = after }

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
                | CloseAll _ -> None
                | AtEnd -> Some(AtEnd, area)
                | AtStart ->
                    let at = max 0 (int (ceil startEnd))
                    if not hasEnd then Some(AtStart, min at area)
                    elif float (at + button) <= floor endStart then Some(AtStart, at)
                    else None)

    /// Move the leading close button immediately before the first tab and the
    /// trailing close button with the last add position. Without an
    /// add button, use the same position with the close button's own length.
    /// The reserved end remains the upper bound when tabs fill the strip.
    let followingCloseEnds (layout: Layout) leading (positions: (Slot * int) list) firstTabStart =
        layout.closeEnds |> List.map (fun (atStart, at, size) ->
            if atStart then
                let leading = if firstTabStart <= 0.0 then layout.before else fst (placementOffsets layout (leading, 0))
                true, layout.tabStart - size - leading + max 0 (min layout.tabLength (int (floor firstTabStart))), size
            elif List.isEmpty positions then atStart, at, size
            else
                let last = positions |> List.map snd |> List.max
                let afterAdd = if layout.addLength > 0 then layout.addLength else 0
                false, min at (layout.tabStart + last + afterAdd), size)

    /// Limit overlap only when the painted rectangle would leave the strip.
    let clampRectangle width height (rect: System.Drawing.Rectangle) =
        let w, h = max 0 (min width rect.Width), max 0 (min height rect.Height)
        System.Drawing.Rectangle(max 0 (min rect.X (width - w)), max 0 (min rect.Y (height - h)), w, h)

    /// Buttons own their full painted rectangles, including overlap with tabs.
    let hitAt (x, y) (buttons: (Slot * System.Drawing.Rectangle) list) =
        buttons |> List.rev |> List.tryPick (fun (slot, r) -> if r.Contains(x, y) then Some slot else None)

    /// A press on a button and the release that makes it a click: the state
    /// after a mouse button went down or up, and the pressed button when the
    /// release completes a click on it. `hit` is the button under the pointer.
    let press (down: bool) (up: bool) (hit: 'button option) (current: 'button option) : 'button option * 'button option =
        if down then hit, None
        elif up then None, (match current, hit with
                            | Some pressed, Some released when pressed = released -> Some pressed
                            | _ -> None)
        else current, None

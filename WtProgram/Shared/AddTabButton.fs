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
    /// CloseAll identifies the group's single close-all button ([x]). It looks and is pressed like an add-tab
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

    /// One and a half times the existing scaled tab-outline inset, rounded up.
    let gap (tabInset: int) = (3 * max 0 tabInset + 1) / 2

    type Layout = {
        closeEnds: (bool * int * int) list
        closeReservation: int
        tabStart: int
        tabLength: int
        addLength: int
    }

    /// Reserve the add/close gap only if the add button fits.
    /// Keep the leading placement and reserve an outer gap after a trailing close button.
    let layout wanted stripLength hasTabs showAdd atStart atEnd spacing =
        let total = max 0 stripLength
        let spacing = max 0 spacing
        let available = if atEnd then max 0 (total - spacing) else total
        let ends = if hasTabs then closeEnds wanted available atStart atEnd else []
        let outer = if ends |> List.exists (fun (start, _, _) -> not start) then spacing else 0
        let reserved = outer + (ends |> List.sumBy (fun (_, _, size) -> size))
        let between = if ends |> List.exists (fun (start, _, _) -> not start) then spacing else 0
        let add = if hasTabs && showAdd then length wanted (total - reserved - between) else 0
        let reserved = reserved + (if add > 0 then between else 0)
        let start = ends |> List.tryPick (fun (start, _, size) -> if start then Some size else None) |> Option.defaultValue 0
        { closeEnds = ends; closeReservation = reserved; tabStart = start
          tabLength = total - reserved - add; addLength = add }

    /// Show a button only for an alignment group containing real tabs.
    let slots (hasStart: bool) (hasEnd: bool) =
        [ if hasStart then yield AtStart
          if hasEnd then yield AtEnd ]

    /// Where each button starts along the strip. `area` is the length the
    /// tabs are laid out in (the strip less one button), `startEnd` where the
    /// start group ends and `endStart` where the end group starts.
    ///
    /// The end group's button stands in the place kept after the tabs. The
    /// start group's stands right after its last tab: in the free space
    /// between the groups, and left out while that space is too narrow for
    /// it; with no end group it can always fall back on the kept place.
    let positions (area: int) (button: int) (hasStart: bool) (hasEnd: bool) (startEnd: float) (endStart: float) : (Slot * int) list =
        if button <= 0 || area < 0 then []
        else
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
    let followingCloseEnds (layout: Layout) spacing (positions: (Slot * int) list) firstTabStart =
        layout.closeEnds |> List.map (fun (atStart, at, size) ->
            if atStart then
                true, at + max 0 (min layout.tabLength (int (floor firstTabStart))), size
            elif List.isEmpty positions then atStart, at, size
            else
                let last = positions |> List.map snd |> List.max
                let afterAdd = if layout.addLength > 0 then layout.addLength + max 0 spacing else 0
                false, min at (layout.tabStart + last + afterAdd), size)

    /// A press on a button and the release that makes it a click: the state
    /// after a mouse button went down or up, and the pressed button when the
    /// release completes a click on it. `hit` is the button under the pointer.
    let press (down: bool) (up: bool) (hit: 'button option) (current: 'button option) : 'button option * 'button option =
        if down then hit, None
        elif up then None, (match current, hit with
                            | Some pressed, Some released when pressed = released -> Some pressed
                            | _ -> None)
        else current, None

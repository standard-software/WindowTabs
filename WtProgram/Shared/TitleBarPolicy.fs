namespace Bemo

/// Title-bar placement and input sequencing, without windows or settings I/O.
module TitleBarPolicy =
    let backgroundAlpha = 128

    type SnapBox = int * int * int * int
    type SnapRestore<'screen> = {
        before: SnapBox
        screen: 'screen
        maximized: SnapBox
    }
    type DoubleClickAction<'screen> =
        | Ignore
        | Maximize
        | Restore of SnapRestore<'screen>

    /// Compare physical edges, allowing only rounding in per-window margins.
    let sameSnapBox (x, y, w, h) (a, b, c, d) =
        let near left right = abs (left - right) <= 2L
        near (int64 x) (int64 a) && near (int64 y) (int64 b) &&
        near (int64 x + int64 w) (int64 a + int64 c) &&
        near (int64 y + int64 h) (int64 b + int64 d)

    let isSnapMaximize direction =
        direction = "snapmaximizedisplay" || direction = "snapmaximizedesktop"

    /// Repeated maximization retains the original restore point, including screen moves.
    /// A no-op without a matching record must not invent a restore point.
    let rememberSnap previous before screen accepted =
        match previous with
        | Some saved when sameSnapBox before saved.maximized -> Some { saved with maximized = accepted }
        | _ when sameSnapBox before accepted -> None
        | _ -> Some { before = before; screen = screen; maximized = accepted }

    let doubleClickAction locked normal current saved =
        if locked then Ignore
        else
            match saved with
            | Some state when normal && sameSnapBox current state.maximized -> Restore state
            | _ -> Maximize

    /// Keep a failed restore retryable; accepted partial movement also consumes it.
    let afterRestore saved actual =
        if sameSnapBox saved.maximized actual then Some saved else None

    /// Preserve spanning windows only while the source work area is unchanged.
    let restoreSnapBox savedArea (ax, ay, aw, ah as area) (x, y, w, h) =
        if savedArea = Some area then x, y, w, h
        else
            let width, height = min (max 1 aw) (max 1 w), min (max 1 ah) (max 1 h)
            max ax (min x (ax + max 1 aw - width)),
            max ay (min y (ay + max 1 ah - height)), width, height

    let outside requested inside = requested && not inside

    let changeToolPosition anyEnabled change placement =
        change()
        if anyEnabled then placement()

    let resizeAllowed locked maximized = not locked && not maximized

    /// Across rows occupy the full visible column, including pinned rows.
    let frameRows across width fallback =
        if across then 0, width - 1 else fallback

    /// The starting edge stays disarmed through the inclusive release band.
    let snapArmed edge armed (bandX, bandY) (_, wy, _, wh) (dx, dy, dw, _) (x, y) =
        let distance, band =
            match edge with
            | TabEdges.Edge.Left -> int64 x - int64 dx, bandX
            | TabEdges.Edge.Right -> int64 dx + int64 dw - 1L - int64 x, bandX
            | TabEdges.Edge.Top -> int64 y - int64 dy, bandY
            // Negative over the taskbar: going past the edge is not leaving it.
            | TabEdges.Edge.Bottom -> int64 wy + int64 wh - 1L - int64 y, bandY
        armed || distance > int64 band

    /// Physical outer-edge band and corner handles. Coordinates are strip-local.
    /// Return standard Win32 hit codes without creating windows or moving input.
    let resizeHit edge width height band corner x y =
        if width <= 0 || height <= 0 || band <= 0 || x < 0 || y < 0 || x >= width || y >= height then None
        else
            let horizontal = TabEdges.runsHorizontally edge
            let along, length = if horizontal then x, width else y, height
            let corner = min (max 0 corner) (length / 2)
            let first, last = along < corner, along >= length - corner
            let outer, middle, start, finish =
                match edge with
                | TabEdges.Edge.Top -> y < band, 12, 13, 14
                | TabEdges.Edge.Bottom -> y >= height - band, 15, 16, 17
                | TabEdges.Edge.Left -> x < band, 10, 13, 16
                | TabEdges.Edge.Right -> x >= width - band, 11, 14, 17
            if not outer then None
            else Some(if first then start elif last then finish else middle)

    /// Only exposed monitor edges activate title-bar snapping. Work-area edges
    /// trigger the gesture; physical display edges determine monitor adjacency.
    let snapDirection (bandX, bandY) (cornerX, cornerY) (wx, wy, ww, wh) (dx, dy, dw, dh) neighbors blockedEdge (x, y) =
        let near a b distance = abs (int64 a - int64 b) <= int64 distance
        let inRange value start length = value >= start && int64 value < int64 start + int64 length
        let blocked side =
            neighbors |> List.exists (fun (nx, ny, nw, nh) ->
                match side with
                | 0 -> nx + nw = dx && inRange y ny nh
                | 1 -> nx = dx + dw && inRange y ny nh
                | 2 -> ny + nh = dy && inRange x nx nw
                | _ -> ny = dy + dh && inRange x nx nw)
        // Display edges, shared ones included, snap like the native caption.
        ignore blocked
        ignore (cornerX, cornerY)
        let nearLeft n = blockedEdge <> Some TabEdges.Edge.Left && near x dx n
        let nearRight n = blockedEdge <> Some TabEdges.Edge.Right && near x (dx + dw - 1) n
        let nearTop n = blockedEdge <> Some TabEdges.Edge.Top && near y dy n
        // From the taskbar top when the taskbar stays shown (the work area ends there).
        let nearBottom n = blockedEdge <> Some TabEdges.Edge.Bottom && near y (wy + wh - 1) n
        if ww <= 0 || wh <= 0 || not (inRange x dx dw && inRange y dy dh) then None
        // Side edges split the work-area height: top quarter and bottom quarter
        // (the taskbar included) snap to the corner, the middle snaps to the side.
        elif nearLeft bandX || nearRight bandX then
            let side = if nearLeft bandX then "left" else "right"
            if int64 y < int64 wy + int64 wh / 4L then Some("snaptop" + side)
            elif int64 y < int64 wy + int64 wh * 3L / 4L then Some("snap" + side)
            else Some("snapbottom" + side)
        // The top edge maximizes in its middle half and snaps to the top at both ends.
        elif nearTop bandY then
            let fromLeft = int64 x - int64 wx
            if fromLeft >= int64 ww / 4L && fromLeft < int64 ww * 3L / 4L then Some "snapmaximizedisplay"
            else Some "snaptop"
        elif nearBottom bandY then Some "snapbottom"
        else None

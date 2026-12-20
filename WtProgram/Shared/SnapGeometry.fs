namespace Bemo

// Pure snap geometry shared by the tab menu's "Detach and snap" items
// (TabStripDecorator) and the snap performed when a tab is dragged out of a
// strip to form a new group (Desktop.dragDrop). No Win32, no settings, so the
// rules can be checked without starting WindowTabs (Tools\SnapGeometry.Tests.fsx).
//
// Rectangles are (x, y, width, height) tuples in device pixels, the same
// values System.Drawing.Rectangle carries at the call sites.
module SnapGeometry =
    /// One posted or executing step. Reserve before crossing threads; drop repeats.
    type StepRequestGate() =
        let mutable busy = 0
        member _.TryAcquire() = System.Threading.Interlocked.CompareExchange(&busy, 1, 0) = 0
        member _.Release() = System.Threading.Interlocked.Exchange(&busy, 0) |> ignore

    type PlacementSource =
        | RestoredPlacement
        | GroupScreenMove
        | GroupKeepSizeSnap of topOnly: bool

    // Preserve the execution path's choice of pre-restore or restored geometry.
    let placementSourceBounds source before restored =
        match source with
        | GroupScreenMove | GroupKeepSizeSnap true -> before
        | RestoredPlacement | GroupKeepSizeSnap false -> restored

    let menuPlacementSource detached otherScreen snap percentage topOnly =
        if detached then RestoredPlacement
        elif snap then
            if percentage then RestoredPlacement else GroupKeepSizeSnap topOnly
        elif otherScreen then GroupScreenMove
        else RestoredPlacement

    [<Literal>]
    let snapLeft = "snapleft"

    [<Literal>]
    let snapRight = "snapright"

    [<Literal>]
    let snapTop = "snaptop"

    [<Literal>]
    let snapBottom = "snapbottom"

    let isCorner direction =
        match direction with
        | "snaptopleft" | "snaptopright" | "snapbottomleft" | "snapbottomright" -> true
        | _ -> false

    // Which of the four triangles cut by the work area's two diagonals contains
    // the point: the right triangle snaps right, the left one left, the top one
    // top and the bottom one bottom.
    //
    // Use the integer mouse point itself, without a half-pixel offset.
    // On either diagonal left/right wins; the intersection snaps right.
    // Points on a taskbar or in a monitor gap use the extended diagonals.
    // Widen before subtraction. Decimal integers also avoid overflow in the
    // products for any Int32 point and rectangle dimensions.
    let directionForPoint (areaX: int, areaY: int, areaWidth: int, areaHeight: int) (x: int, y: int) =
        let w = decimal areaWidth
        let h = decimal areaHeight
        let px = decimal x - decimal areaX
        let py = decimal y - decimal areaY
        let d1 = px * h - py * w
        let d2 = px * h + py * w - w * h
        if d1 >= 0M && d2 >= 0M then snapRight
        elif d1 <= 0M && d2 <= 0M then snapLeft
        elif d1 > 0M then snapTop
        else snapBottom

    // The work area left after reserving room for the tab strip above a
    // snapped window ("Add tab height margin when snapping"). tabHeight <= 0
    // reserves nothing.
    let reserveTabHeight (tabHeight: int) (areaX: int, areaY: int, areaWidth: int, areaHeight: int) =
        if tabHeight > 0 then (areaX, areaY + tabHeight, areaWidth, areaHeight - tabHeight)
        else (areaX, areaY, areaWidth, areaHeight)

    // Treat more than 95% of the available length as full.
    // Also retain the three-logical-pixel tolerance for tiny areas.
    let fillsSnapLength scale available current =
        let tolerance = max 1 (int (System.Math.Ceiling(3.0 * scale)))
        int64 current * 100L > int64 available * 95L ||
        int64 current >= int64 available - int64 tolerance

    let keepSnapLength scale available current =
        if fillsSnapLength scale available current then available / 2
        else min current available

    // Preserve a full source extent across different work areas and tab margins.
    let screenSnapSize scale (fullWidth, fullHeight) (reservedWidth, reservedHeight) (width, height) =
        (if fillsSnapLength scale reservedWidth width then fullWidth else width),
        (if fillsSnapLength scale reservedHeight height then fullHeight else height)

    // Map the normal rectangle using the same ratios and position-only clamp
    // as "Same position". Oversized rectangles keep their size.
    let mapNormalBounds (sx, sy, sw, sh) (tx, ty, tw, th) (x, y, w, h) =
        let width = int (float w * float tw / float sw)
        let height = int (float h * float th / float sh)
        let left = tx + int (float (x-sx) * float tw / float sw)
        let top = ty + int (float (y-sy) * float th / float sh)
        max tx (min left (tx+tw-width)), max ty (min top (ty+th-height)), width, height

    // Only the retained axis changes to half when it already fills the area.
    // Returns (x, y, width, height) for a snap inside an (already reserved)
    // work area.
    // Snap right/left: maintain width, expand height to full
    // Snap top/bottom: maintain height, expand width to full
    let snapBoundsAtScale scale (snapDirection: string) (areaX: int, areaY: int, areaWidth: int, areaHeight: int) (currentWidth: int) (currentHeight: int) =
        let areaRight = areaX + areaWidth
        let areaBottom = areaY + areaHeight
        let clampedWidth = keepSnapLength scale areaWidth currentWidth
        let clampedHeight = keepSnapLength scale areaHeight currentHeight
        match snapDirection with
        | "snapright" -> (areaRight - clampedWidth, areaY, clampedWidth, areaHeight)
        | "snapleft" -> (areaX, areaY, clampedWidth, areaHeight)
        | "snaptop" -> (areaX, areaY, areaWidth, clampedHeight)
        | "snapbottom" -> (areaX, areaBottom - clampedHeight, areaWidth, clampedHeight)
        | "snaptopleft" -> (areaX, areaY, clampedWidth, clampedHeight)
        | "snaptopright" -> (areaRight - clampedWidth, areaY, clampedWidth, clampedHeight)
        | "snapbottomleft" -> (areaX, areaBottom - clampedHeight, clampedWidth, clampedHeight)
        | "snapbottomright" -> (areaRight - clampedWidth, areaBottom - clampedHeight, clampedWidth, clampedHeight)
        | _ -> (areaX, areaY, min currentWidth areaWidth, min currentHeight areaHeight)

    // Position-only staging keeps the original size, so do not halve its extent.
    // Pure center move: retain both dimensions, including full and oversized extents.
    // The caller supplies the work area after reserving tab margins.
    let moveCenterPosition (x, y, width, height) (windowWidth, windowHeight) =
        x + max 0 ((width - windowWidth) / 2), y + max 0 ((height - windowHeight) / 2)

    let snapStagingPosition direction (x, y, width, height) currentWidth currentHeight =
        match direction with
        | "snapright" -> x + width - min currentWidth width, y
        | "snapbottom" -> x, y + height - min currentHeight height
        | _ -> x, y

    let snapBounds direction area width height =
        snapBoundsAtScale 1.0 direction area width height

    // Percentage geometry extracted from the tab menu. The caller reserves
    // the tab margin and resolves the virtual desktop before calling.
    let calculateSnapBoundsWithPercent (snapDirection: string) (percent: int) (areaX: int, areaY: int, areaWidth: int, areaHeight: int) =
        let areaRight = areaX + areaWidth
        let areaBottom = areaY + areaHeight
        let percentFloat = float(percent) / 100.0
        match snapDirection with
        | "snapright" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = areaHeight
            let x = areaRight - newWidth
            let y = areaY
            (x, y, newWidth, newHeight)
        | "snapleft" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = areaHeight
            let x = areaX
            let y = areaY
            (x, y, newWidth, newHeight)
        | "snaptop" ->
            let newWidth = areaWidth
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaX
            let y = areaY
            (x, y, newWidth, newHeight)
        | "snapbottom" ->
            let newWidth = areaWidth
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaX
            let y = areaBottom - newHeight
            (x, y, newWidth, newHeight)
        | "snaptopleft" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaX
            let y = areaY
            (x, y, newWidth, newHeight)
        | "snaptopright" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaRight - newWidth
            let y = areaY
            (x, y, newWidth, newHeight)
        | "snapbottomleft" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaX
            let y = areaBottom - newHeight
            (x, y, newWidth, newHeight)
        | "snapbottomright" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaRight - newWidth
            let y = areaBottom - newHeight
            (x, y, newWidth, newHeight)
        | "snapcenter" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaX + (areaWidth - newWidth) / 2
            let y = areaY + (areaHeight - newHeight) / 2
            (x, y, newWidth, newHeight)
        | "snapcenterhorizontal" ->
            let newWidth = int(float(areaWidth) * percentFloat)
            let newHeight = areaHeight
            let x = areaX + (areaWidth - newWidth) / 2
            let y = areaY
            (x, y, newWidth, newHeight)
        | "snapcentervertical" ->
            let newWidth = areaWidth
            let newHeight = int(float(areaHeight) * percentFloat)
            let x = areaX
            let y = areaY + (areaHeight - newHeight) / 2
            (x, y, newWidth, newHeight)
        | "snapmaximizedisplay" | "snapmaximizedesktop" ->
            (areaX, areaY, areaWidth, areaHeight)
        | _ ->
            (areaX, areaY, areaWidth, areaHeight)

    // Align uniformly placed tabs to the horizontal component of a snap or move.
    // Corners use their left/right component. Vertical-only moves, centered or
    // maximized snaps, mixed/empty groups and a disabled setting leave tabs alone.
    let realignment (enabled: bool) (snapDirection: string) (alignments: 'a list) (left: 'a) (right: 'a) : 'a option =
        if not enabled || List.isEmpty alignments then None
        else
            let desired =
                match snapDirection with
                | "snapleft" | "snaptopleft" | "snapbottomleft"
                | "left" | "topleft" | "bottomleft" -> Some left
                | "snapright" | "snaptopright" | "snapbottomright"
                | "right" | "topright" | "bottomright" -> Some right
                | _ -> None
            match desired with
            | Some _ when alignments |> List.forall ((=) left) || alignments |> List.forall ((=) right) -> desired
            | _ -> None

    // Presets and placement use physical pixels, independently of display DPI.
    let sizePresets = [
        "640x400", 640, 400
        "VGA 640x480", 640, 480
        "SVGA 800x600", 800, 600
        "XGA 1024x768", 1024, 768
        "HD 1280x720", 1280, 720
        "WXGA 1280x800", 1280, 800
        "SXGA 1280x1024", 1280, 1024
        "1366x768", 1366, 768
        "WXGA+ 1440x900", 1440, 900
        "HD+ 1600x900", 1600, 900
        "WSXGA+ 1680x1050", 1680, 1050
        "Full HD 1920x1080", 1920, 1080
        "WUXGA 1920x1200", 1920, 1200
        "WQHD 2560x1440", 2560, 1440
        "WQXGA 2560x1600", 2560, 1600
        "4K UHD 3840x2160", 3840, 2160
    ]

    let sizeBounds (areaX, areaY, areaWidth, areaHeight) (x, y) (width, height) =
        if width <= 0 || height <= 0 || width > areaWidth || height > areaHeight then None
        else
            Some(max areaX (min x (areaX + areaWidth - width)),
                 max areaY (min y (areaY + areaHeight - height)), width, height)

    // Map position between unreserved work areas, as screen moves do.
    // The requested size remains in physical pixels and is clamped separately.
    let sizePosition sameScreen (sourceX, sourceY, sourceWidth, sourceHeight)
                     (targetX, targetY, targetWidth, targetHeight) (x, y) =
        if sameScreen then x, y
        else
            let leftPercent = float (x - sourceX) / float sourceWidth
            let topPercent = float (y - sourceY) / float sourceHeight
            targetX + int (float targetWidth * leftPercent),
            targetY + int (float targetHeight * topPercent)

    // Only size menus use destination DPI; existing snap margins are unchanged.
    let sizeWorkArea sameScreen currentScale targetScale tabHeightAt enabled area =
        let scale = if sameScreen then currentScale else targetScale
        let margin = if enabled then tabHeightAt scale - 1 else 0
        reserveTabHeight margin area

    // The pointer uses the full work area; reserved tab margins affect only
    // the destination rectangle. Shared by the drag guide and final drop.
    let dropBounds workArea reservedArea point =
        calculateSnapBoundsWithPercent (directionForPoint workArea point) 50 reservedArea

    // Capture visible geometry before dragging can park or restore any member.
    type DropSnapSource = {
        size: int * int
        workSize: int * int
        reservedSize: int * int
        scale: float
    }

    // Screen snaps map work-area proportions, not the monitor DPI ratio.
    // Promote full reserved source extents before mapping to retain half snaps.
    let dropKeepSizeBounds sameScreen targetScale source workArea reservedArea point =
        let w, h = screenSnapSize source.scale source.workSize source.reservedSize source.size
        let width, height =
            if sameScreen then w, h
            else
                let sw, sh = source.workSize
                let _, _, tw, th = workArea
                int (float tw * (float w / float sw)), int (float th * (float h / float sh))
        snapBoundsAtScale targetScale (directionForPoint workArea point) reservedArea width height

    // Drawing-only inset: shared boundaries inside the work area stay aligned.
    let previewInset gap (workX, workY, workWidth, workHeight) (x, y, width, height) =
        let gap = max 0 gap
        let left = if x = workX then gap else 0
        let top = if y = workY then gap else 0
        let right = if int64 x + int64 width = int64 workX + int64 workWidth then gap else 0
        let bottom = if int64 y + int64 height = int64 workY + int64 workHeight then gap else 0
        if width <= left + right || height <= top + bottom then x, y, width, height
        else x + left, y + top, width - left - right, height - top - bottom

    // One progress value moves all four edges together.
    let previewEase progress =
        let u = max 0.0 (min 1.0 progress)
        1.0 - (1.0 - u) ** 3.0

    let previewInterpolate (x, y, width, height) (tx, ty, tw, th) progress =
        let p = previewEase progress
        let lerp a b = int (System.Math.Round(float a + (float b - float a) * p))
        let left, top = lerp x tx, lerp y ty
        let right, bottom = lerp (x + width) (tx + tw), lerp (y + height) (ty + th)
        left, top, max 1 (right - left), max 1 (bottom - top)

    let previewCentered scale (x, y, width, height) =
        let w, h = max 1 (int (float width * scale)), max 1 (int (float height * scale))
        x + (width - w) / 2, y + (height - h) / 2, w, h

    /// Choose a horizontal step using physical work areas and reserved snap areas.
    /// Keeping both areas preserves monitor adjacency independently of tab margins.
    let horizontalStep scale tolerance currentIndex (x, y, width, height) areas direction =
        let near a b = abs (int64 a - int64 b) <= int64 tolerance
        let (_, (ax, ay, aw, ah)) = List.item currentIndex areas
        let aligned =
            near y ay && near (y + height) (ay + ah) &&
            (if direction = snapLeft then near x ax else near (x + width) (ax + aw)) &&
            not (fillsSnapLength scale aw width)
        if not aligned then Some(currentIndex, direction)
        else
            let ((sx, sy, sw, sh), _) = List.item currentIndex areas
            let center = int64 sx * 2L + int64 sw
            areas |> List.mapi (fun index ((tx, ty, tw, th), _) ->
                let targetCenter = int64 tx * 2L + int64 tw
                let inDirection = if direction = snapLeft then targetCenter < center else targetCenter > center
                let overlap = min (sy + sh) (ty + th) - max sy ty
                let horizontalGap = max 0 (if direction = snapLeft then sx - (tx + tw) else tx - (sx + sw))
                let verticalGap = max 0 (-overlap)
                let distance = int64 horizontalGap * int64 horizontalGap + int64 verticalGap * int64 verticalGap
                index, inDirection, (if overlap > 0 then 0 else 1), distance, abs (targetCenter - center))
            |> List.filter (fun (index, valid, _, _, _) -> index <> currentIndex && valid)
            |> List.sortBy (fun (index, _, overlap, distance, centerDistance) -> overlap, distance, centerDistance, index)
            |> List.tryHead
            |> Option.map (fun (index, _, _, _, _) -> index)
            |> Option.defaultWith (fun () ->
                // Wrap to the opposite horizontal extreme, including a single display.
                areas |> List.mapi (fun index ((tx, _, tw, _), _) ->
                    let center = int64 tx * 2L + int64 tw
                    index, (if direction = snapLeft then -center else center))
                |> List.minBy (fun (index, order) -> order, (if index = currentIndex then 0 else 1), index)
                |> fst)
            |> fun index -> Some(index, if direction = snapLeft then snapRight else snapLeft)

    // Order display bounds independently of taskbars and reserved tab margins.
    let orderedNeighbor vertical forward currentIndex areas =
        let indices =
            areas |> List.mapi (fun index ((x, y, _, _), _) ->
                index, (if vertical then (y, x) else (x, y)))
            |> List.sortBy (fun (index, position) -> position, index)
            |> List.map fst
        let position = indices |> List.findIndex ((=) currentIndex)
        indices.[(position + (if forward then 1 else indices.Length - 1)) % indices.Length]

    let verticalStep scale tolerance currentIndex (x, y, width, height) areas direction =
        let near a b = abs (int64 a - int64 b) <= int64 tolerance
        let _, (ax, ay, aw, ah) = List.item currentIndex areas
        let aligned =
            near x ax && near (x + width) (ax + aw) &&
            (if direction = snapTop then near y ay else near (y + height) (ay + ah)) &&
            not (fillsSnapLength scale ah height)
        if not aligned then Some(currentIndex, direction)
        else
            let index = orderedNeighbor true (direction = snapBottom) currentIndex areas
            Some(index, if direction = snapTop then snapBottom else snapTop)

    let cornerStep scale tolerance currentIndex (x, y, width, height) areas direction =
        let near a b = abs (int64 a - int64 b) <= int64 tolerance
        let _, (ax, ay, aw, ah) = List.item currentIndex areas
        let right = direction = "snaptopright" || direction = "snapbottomright"
        let bottom = direction = "snapbottomleft" || direction = "snapbottomright"
        let aligned =
            (if right then near (x + width) (ax + aw) else near x ax) &&
            (if bottom then near (y + height) (ay + ah) else near y ay) &&
            not (fillsSnapLength scale aw width) && not (fillsSnapLength scale ah height)
        if not aligned then Some(currentIndex, direction)
        else
            let opposite =
                match direction with
                | "snaptopleft" -> "snapbottomright"
                | "snaptopright" -> "snapbottomleft"
                | "snapbottomleft" -> "snaptopright"
                | _ -> "snaptopleft"
            Some(orderedNeighbor false right currentIndex areas, opposite)

    let step scale tolerance currentIndex bounds areas direction =
        if direction = snapTop || direction = snapBottom then
            verticalStep scale tolerance currentIndex bounds areas direction
        elif isCorner direction then
            cornerStep scale tolerance currentIndex bounds areas direction
        else horizontalStep scale tolerance currentIndex bounds areas direction

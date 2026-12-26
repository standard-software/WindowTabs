namespace Bemo

// Device-pixel rectangles; no native calls or persisted animation state.
module SnapImageGeometry =
    type Box = int * int * int * int
    let cover (x,y,w,h) (tx,ty,tw,th) =
        let left, top = min x tx, min y ty
        left, top, max (x+w) (tx+tw) - left, max (y+h) (ty+th) - top
    let relative (hx,hy,_,_) (x,y,w,h) = x-hx, y-hy, w, h
    let translateFrame (x,y,w,h) (fx,fy,fw,fh) (tx,ty,tw,th) =
        tx+fx-x, ty+fy-y, tw+fw-w, th+fh-h
    let sourceCrop (x,y,w,h) (fx,fy,fw,fh) (sw,sh) =
        if fw <= 0 || fh <= 0 || fx < x || fy < y || fx+fw > x+w || fy+fh > y+h then None
        // DWM may report the visible frame's size, but it always counts the
        // source rectangle from the outer window, invisible borders included.
        elif (sw,sh) = (w,h) || (sw,sh) = (fw,fh) then Some(fx-x,fy-y,fw,fh)
        else None
    let captureAllowed affinityRead affinity windowDpi monitorDpi =
        affinityRead && affinity = 0u && windowDpi > 0u && windowDpi = monitorDpi

    let opacity time = byte (System.Math.Round(255.0 * (1.0 - max 0.0 (min 1.0 (time * 2.0)))))

    // Uniform cover scaling, anchored at the upper left. DWM takes integer crops.
    let uniformCrop (x,y,w,h) (_,_,fw,fh) =
        if w <= 0 || h <= 0 || fw <= 0 || fh <= 0 then x,y,0,0
        else
            let scale = max (float fw / float w) (float fh / float h)
            x,y,min w (max 1 (int (System.Math.Round(float fw / scale)))),
                min h (max 1 (int (System.Math.Round(float fh / scale))))

    let intersect (x,y,w,h) (ax,ay,aw,ah) =
        let l,t,r,b = max x ax, max y ay, min (x+w) (ax+aw), min (y+h) (ay+ah)
        if r>l && b>t then Some(l,t,r-l,b-t) else None

    // Nonoverlapping pieces, with no pixels from any excluded old footprint.
    let subtract area cut =
        match intersect area cut with
        | None -> [area]
        | Some(l,t,w,h) ->
            let x,y,aw,ah = area
            [x,y,aw,t-y; x,t+h,aw,y+ah-t-h; x,t,l-x,h; l+w,t,x+aw-l-w,h]
            |> List.filter (fun (_,_,w,h) -> w>0 && h>0)

    let background areas excluded =
        let union = areas |> List.fold (fun kept area ->
            kept @ (kept |> List.fold (fun pieces cut -> pieces |> List.collect (fun p -> subtract p cut)) [area])) []
        excluded |> List.fold (fun pieces cut -> pieces |> List.collect (fun p -> subtract p cut)) union

    let inflate amount (x,y,w,h) = x-amount,y-amount,w+2*amount,h+2*amount
    let contains outer inner = intersect outer inner = Some inner

    // Each strip keeps its pixels at 1:1. Its alignment selects the fixed end
    // (or centre); the interpolated window frame clips only the long axis.
    let band horizontal anchor startBand endBand currentFrame time (sw,sh) =
        let x,y,w,h = SnapAnimation.rectangle startBand endBand time
        let fx,fy,fw,fh = currentFrame
        let px = if horizontal then x + int (System.Math.Round(float (w-sw)*anchor)) else x
        let py = if horizontal then y else y + int (System.Math.Round(float (h-sh)*anchor))
        let full = px,py,sw,sh
        let clip = if horizontal then fx,py,fw,sh else px,fy,sw,fh
        match intersect full clip with
        | None -> (0,0,0,0),(px,py,0,0)
        | Some(x,y,w,h) -> (x-px,y-py,w,h),(x,y,w,h)

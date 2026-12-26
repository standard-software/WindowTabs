namespace Bemo

// Time is normalized independently of frame count.
module SnapAnimation =
    let durationMs = 300.0

    let progress time =
        if time <= 0.0 then 0.0
        elif time >= 1.0 then 1.0
        else
            let mutable lo, hi = 0.0, 1.0
            for _ in 1 .. 40 do
                let t = (lo + hi) / 2.0
                let x = 2.4 * (1.0 - t) * (1.0 - t) * t + t * t * t
                if x < time then lo <- t else hi <- t
            let t = (lo + hi) / 2.0
            t * t * (3.0 - 2.0 * t)

    // Interpolate all four edges, rather than rounding size independently.
    let rectangle (x, y, w, h) (tx, ty, tw, th) time =
        let p = progress time
        let edge a b = int (System.Math.Round(float a + (float b - float a) * p))
        let left, top = edge x tx, edge y ty
        let right, bottom = edge (x + w) (tx + tw), edge (y + h) (ty + th)
        left, top, right - left, bottom - top

    let shouldAnimate enabled changed responsive sameDpi normal =
        enabled && changed && responsive && sameDpi && normal

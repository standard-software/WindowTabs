namespace Bemo

module HoverActivateOnEnter =
    // The caller re-hits the previous screen point after any layout change.
    let enter previous current pointerMoved =
        pointerMoved && previous <> current && Option.isSome current

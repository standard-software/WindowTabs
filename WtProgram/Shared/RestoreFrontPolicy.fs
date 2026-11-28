namespace Bemo

module RestoreFrontPolicy =
    // Notifications from original siblings and outside applications keep the
    // hold. An explicit choice of a different member or a foreground newcomer releases it.
    let shouldCancel hasHold userInitiated isMember wasMember chosenIsHeld =
        hasHold && isMember && ((userInitiated && not chosenIsHeld) || not wasMember)

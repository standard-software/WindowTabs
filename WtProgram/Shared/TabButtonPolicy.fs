namespace Bemo

module TabButtonPolicy =
    let activeOnly = "activeOnly"
    let all = "all"
    let none = "none"

    let normalize mode =
        match mode with
        | "all" | "none" -> mode
        | _ -> activeOnly

    type Decision = {
        showClose: bool
        showPin: bool
        pinClickable: bool
    }

    // Active means the group's active tab (the strip's frontmost tab when
    // the top edge is the only one), independently of keyboard focus.
    // Hit testing supplies hover=true for the tab under the current pointer.
    let decide closeMode pinMode isActive hover pinned iconOnly closeRoom pinRoom =
        let allowed mode =
            match normalize mode with
            | "all" -> true
            | "none" -> false
            | _ -> isActive
        let pinVisible = pinned && not iconOnly && pinRoom
        { showClose = not pinned && not iconOnly && closeRoom && hover && allowed closeMode
          showPin = pinVisible
          pinClickable = pinVisible && allowed pinMode }

// Shared by the close-all button tooltip and its confirmation dialog.
module CloseAllButtonPolicy =
    type DialogAction = CancelDialog | Ignore | CloseImmediately | OpenDialog

    let dialogAction isOpen hasWindows confirm =
        if isOpen then CancelDialog
        elif not hasWindows then Ignore
        elif confirm then OpenDialog
        else CloseImmediately

    let validTarget groupAlive current exists target =
        groupAlive && Set.contains target current && exists target

    let shouldRestoreFocus closedByButton wasActive neverDeactivated userClosing shuttingDown targetExists targetClosing =
        closedByButton && wasActive && neverDeactivated && userClosing && not shuttingDown && targetExists && not targetClosing

    let selectedTargets confirm order active selected =
        let members = Set.ofList order
        match active with
        | Some tab when confirm && Set.contains tab members ->
            let targets = Set.add tab (Set.intersect members selected)
            if targets.Count > 1 then Some targets else None
        | _ -> None

    let selectedCount targets = targets |> Option.map Set.count

    let initialChecks order targets =
        order |> List.map (fun tab -> targets |> Option.forall (Set.contains tab))

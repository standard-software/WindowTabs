namespace Bemo

// Only hidden infrastructure windows use this policy, never settings/dialogs.
module InstallerShutdown =
    type Action = Default | Close

    let classify message =
        match message with
        | 0x0010 -> Close // WM_CLOSE
        | _ -> Default

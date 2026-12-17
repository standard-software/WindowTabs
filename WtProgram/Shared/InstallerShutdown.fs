namespace Bemo

// Only hidden infrastructure windows use this policy, never settings/dialogs.
module InstallerShutdown =
    type Action = Default | Close | AcceptQuery | IgnoreEnd | FreezeSession

    let classify message (wParam: int64) (lParam: int64) =
        let closeApp = lParam &&& 0x1L <> 0L
        match message with
        | 0x0010 -> Close // WM_CLOSE
        | 0x0011 when closeApp -> AcceptQuery // WM_QUERYENDSESSION
        | 0x0011 -> FreezeSession
        | 0x0016 when closeApp -> // WM_ENDSESSION
            if wParam <> 0L then Close else IgnoreEnd
        | _ -> Default

    // Serialize shutdown intent with the final restart side effects. Saving
    // happens outside this gate so a UI save callback cannot deadlock shutdown.
    type RestartGate() =
        let gate = obj()
        let mutable stopping = false
        member _.IsStopped = System.Threading.Volatile.Read(&stopping)
        member _.RequestStop() =
            lock gate (fun () -> System.Threading.Volatile.Write(&stopping, true))
        member _.RunUnlessStopped(action) =
            lock gate (fun () ->
                if not stopping then action())

    let restartGate = RestartGate()

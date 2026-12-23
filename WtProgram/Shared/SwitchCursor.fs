namespace Bemo

open System
open System.Collections.Generic
open System.Windows.Forms

// These windows belong to tab-group UI threads, not the busy main UI thread.
// Never change the process/system cursor or attach Explorer's input queue.
module SwitchCursor =
    [<System.Runtime.InteropServices.DllImport("user32.dll")>]
    extern int private GetMessageTime()

    let private windows = HashSet<nativeint>()
    let private refreshMessage = 0x8371
#if DEBUG
    // Anonymous lifetime IDs distinguish recreated windows without logging HWNDs.
    let private windowIds = Dictionary<nativeint, int>()
    let mutable private nextWindowId = 0
    let mutable private switchEpoch = 0
    let shouldTraceSetCursor epoch previousEpoch elapsedMs =
        epoch <> previousEpoch || elapsedMs >= 1000.0
    let private trace text = SettingsTrace.log ("switch-cursor " + text)
#endif

    let refresh reason =
#if DEBUG
        if reason = "begin" || reason = "reacquire" then
            Threading.Interlocked.Increment(&switchEpoch) |> ignore
        let epoch = Threading.Volatile.Read(&switchEpoch)
        let mutable posted = 0
#endif
        let targets = lock windows (fun () -> Seq.toArray windows)
        for hwnd in targets do
#if DEBUG
            let id = lock windows (fun () ->
                match windowIds.TryGetValue hwnd with
                | true, id -> id
                | _ -> -1)
#endif
#if DEBUG
            // Diagnostic payload only: the handler still uses live switch state.
            let phase = if reason = "begin" then 1 elif reason = "end" then 2 else 3
            let accepted = WinUserApi.PostMessage(hwnd, refreshMessage, nativeint epoch, nativeint phase)
#else
            let accepted = WinUserApi.PostMessage(hwnd, refreshMessage, IntPtr.Zero, IntPtr.Zero)
#endif
#if DEBUG
            if accepted then posted <- posted + 1
            trace (sprintf "post epoch=%d reason=%s window=%d accepted=%b" epoch reason id accepted)
#else
            ignore accepted
#endif
#if DEBUG
        trace (sprintf "refresh epoch=%d reason=%s switching=%b registered=%d attempted=%d posted=%d"
            epoch reason (DialogState.isSwitching()) targets.Length targets.Length posted)
#endif

    let blocksInput switching message =
        switching && SwitchInput.isInputMessage message

    let wrap (next: Win32Message -> int) =
#if DEBUG
        let id = Threading.Interlocked.Increment(&nextWindowId)
        let mutable ownerThread = 0
        let mutable previousEpoch = -1
        let mutable previousSample = 0L
        let windowTrace text =
            trace (sprintf "window=%d ownerThread=%d receiverThread=%d %s"
                id ownerThread Threading.Thread.CurrentThread.ManagedThreadId text)
#endif
        fun (msg: Win32Message) ->
            if msg.msg = WindowMessages.WM_CREATE then
                lock windows (fun () -> windows.Add(msg.hwnd) |> ignore)
#if DEBUG
                ownerThread <- Threading.Thread.CurrentThread.ManagedThreadId
                let count = lock windows (fun () -> windowIds.[msg.hwnd] <- id; windows.Count)
                windowTrace (sprintf "register registered=%d" count)
#endif
            if msg.msg = WindowMessages.WM_NCDESTROY then
                lock windows (fun () -> windows.Remove(msg.hwnd) |> ignore)
#if DEBUG
                let count = lock windows (fun () -> windowIds.Remove(msg.hwnd) |> ignore; windows.Count)
                windowTrace (sprintf "unregister registered=%d" count)
#endif
            let switching = DialogState.isSwitching()
            if msg.msg = refreshMessage then
                // Update a stationary pointer too, on its owning UI thread only.
#if DEBUG
                let mutable mouseSelf = None
                let mutable action = "probe-failed"
#endif
                try
                    let point = Cursor.Position.Pt.POINT
                    let overSelf = WinUserApi.WindowFromPoint(point) = msg.hwnd
#if DEBUG
                    mouseSelf <- Some overSelf
                    action <- "skip-not-under-pointer"
#endif
                    if overSelf then
                        if switching then
#if DEBUG
                            action <- "wait-set-failed"
#endif
                            Cursor.Current <- Cursors.WaitCursor
#if DEBUG
                            action <- "wait-set"
#endif
                        else
#if DEBUG
                            action <- "default-restore-failed"
#endif
                            { msg with msg = WindowMessages.WM_SETCURSOR; wParam = msg.hwnd;
                                       lParam = nativeint ((0x0200 <<< 16) ||| 1) }.def() |> ignore
#if DEBUG
                            action <- "default-restored"
#endif
                finally
#if DEBUG
                    windowTrace (sprintf "refresh-received epoch=%d postedEpoch=%d postedPhase=%d switching=%b mouseSelf=%A action=%s"
                        (Threading.Volatile.Read(&switchEpoch)) (msg.wParam.ToInt64()) (msg.lParam.ToInt64()) switching mouseSelf action)
#else
                    ()
#endif
                0
            elif msg.msg = WindowMessages.WM_SETCURSOR && switching then
#if DEBUG
                let epoch = Threading.Volatile.Read(&switchEpoch)
                let now = Diagnostics.Stopwatch.GetTimestamp()
                let elapsedMs = float (now - previousSample) * 1000.0 / float Diagnostics.Stopwatch.Frequency
                let sample = shouldTraceSetCursor epoch previousEpoch elapsedMs
                if sample then
                    previousEpoch <- epoch
                    previousSample <- now
                let mutable waitSet = false
#endif
                try
                    Cursor.Current <- Cursors.WaitCursor
#if DEBUG
                    waitSet <- true
#endif
                finally
#if DEBUG
                    if sample then
                        windowTrace (sprintf "setcursor epoch=%d switching=true waitSet=%b" epoch waitSet)
#else
                    ()
#endif
                1
            elif SwitchInput.isInputMessage msg.msg && DialogState.shouldDiscardSwitchInput(GetMessageTime()) then
                // GetMessageTime also dates posted wheel messages. Drop input queued
                // before release even if this owner thread was blocked until now.
                // Never drain another thread's queue or touch toast input.
                0
            else next msg

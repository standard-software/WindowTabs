namespace Bemo

open System
open System.Runtime.InteropServices

module private CaptionDragInputNative =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Point =
        val mutable x: int
        val mutable y: int
        new(x, y) = { x = x; y = y }

    [<DllImport("user32.dll")>]
    extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd)
    [<DllImport("user32.dll")>]
    extern int GetAwarenessFromDpiAwarenessContext(IntPtr context)
    [<DllImport("user32.dll")>]
    extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr hwnd, Point& point)
    [<DllImport("user32.dll")>]
    extern bool SetForegroundWindow(IntPtr hwnd)
    [<DllImport("user32.dll")>]
    extern IntPtr GetForegroundWindow()
    [<DllImport("user32.dll")>]
    extern int16 GetAsyncKeyState(int key)
    [<DllImport("user32.dll")>]
    extern int GetSystemMetrics(int index)

/// Coordinate conversion shared with the native caption hook.
module CaptionDragInput =
    let receiverPoint (hwnd: IntPtr) (x, y) =
        let awareness =
            try
                HookThreadTiming.time "native.GetAwarenessFromDpiAwarenessContext" (fun () ->
                    CaptionDragInputNative.GetAwarenessFromDpiAwarenessContext(
                        HookThreadTiming.time "native.GetWindowDpiAwarenessContext" (fun () ->
                            CaptionDragInputNative.GetWindowDpiAwarenessContext(hwnd))))
            with _ -> -1
        let convert() =
            let mutable point = CaptionDragInputNative.Point(x, y)
            let ok =
                try
                    HookThreadTiming.time "native.PhysicalToLogicalPointForPerMonitorDPI" (fun () ->
                        CaptionDragInputNative.PhysicalToLogicalPointForPerMonitorDPI(hwnd, &point))
                with _ -> false
            if ok then Some(point.x, point.y) else None
        awareness, CaptionDragPolicy.receiverPoint awareness (x, y) convert

    // GetAsyncKeyState uses physical buttons, as in CaptionDragPlugin.
    let primaryButtonHeld() =
        let key = CaptionDragPolicy.primaryButtonKey (CaptionDragInputNative.GetSystemMetrics(23) <> 0)
        CaptionDragInputNative.GetAsyncKeyState(key) < 0s

    let foreground (hwnd: IntPtr) =
        CaptionDragInputNative.SetForegroundWindow(hwnd) |> ignore
        CaptionDragInputNative.GetForegroundWindow() = hwnd

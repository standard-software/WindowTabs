namespace Bemo
open System
open System.Drawing
open System.Runtime.InteropServices

module ThumbnailNative =
    [<DllImport("user32.dll")>]
    extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint32 color, byte alpha, uint32 flags)
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type NativeRect =
        val mutable left: int
        val mutable top: int
        val mutable right: int
        val mutable bottom: int
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Properties =
        val mutable flags: uint32
        val mutable destination: NativeRect
        val mutable source: NativeRect
        val mutable opacity: byte
        val mutable visible: int
        val mutable clientOnly: int
    [<DllImport("dwmapi.dll")>]
    extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, IntPtr& thumbnail)
    [<DllImport("dwmapi.dll")>]
    extern int DwmUnregisterThumbnail(IntPtr thumbnail)
    [<DllImport("dwmapi.dll")>]
    extern int DwmQueryThumbnailSourceSize(IntPtr thumbnail, Size& size)
    [<DllImport("dwmapi.dll")>]
    extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, Properties& properties)

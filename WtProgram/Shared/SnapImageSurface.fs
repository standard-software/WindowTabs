namespace Bemo
open System
open System.Drawing
open System.Runtime.InteropServices
open System.Windows.Forms

exception SnapImageFailure of string

module private SnapImageNative =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type Pair =
        val mutable x: int
        val mutable y: int
    [<Struct; StructLayout(LayoutKind.Sequential, Pack = 1)>]
    type Blend =
        val mutable operation: byte
        val mutable flags: byte
        val mutable alpha: byte
        val mutable format: byte
    [<DllImport("user32.dll")>]
    extern IntPtr GetWindow(IntPtr hwnd, uint32 command)
    [<DllImport("user32.dll")>]
    extern IntPtr GetDC(IntPtr hwnd)
    [<DllImport("user32.dll")>]
    extern int ReleaseDC(IntPtr hwnd, IntPtr dc)
    [<DllImport("gdi32.dll")>]
    extern bool BitBlt(IntPtr destination, int x, int y, int width, int height, IntPtr source, int sx, int sy, uint32 operation)
    [<DllImport("user32.dll")>]
    extern bool GetWindowDisplayAffinity(IntPtr hwnd, uint32& affinity)
    [<DllImport("user32.dll")>]
    extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr screen, Pair& position, Pair& size,
                                    IntPtr source, Pair& origin, uint32 key, Blend& blend, uint32 flags)
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type BitmapHeader =
        val mutable size: int
        val mutable width: int
        val mutable height: int
        val mutable planes: int16
        val mutable bits: int16
        val mutable compression: int
        val mutable imageSize: int
        val mutable xPels: int
        val mutable yPels: int
        val mutable used: int
        val mutable important: int
    [<DllImport("gdi32.dll")>]
    extern IntPtr CreateDIBSection(IntPtr dc, BitmapHeader& info, uint32 usage, IntPtr& bits, IntPtr section, uint32 offset)
    [<DllImport("gdi32.dll")>]
    extern bool GdiFlush()
    [<DllImport("gdi32.dll")>]
    extern IntPtr CreateCompatibleDC(IntPtr dc)
    [<DllImport("gdi32.dll")>]
    extern bool DeleteDC(IntPtr dc)
    [<DllImport("gdi32.dll")>]
    extern IntPtr SelectObject(IntPtr dc, IntPtr value)
    [<DllImport("gdi32.dll")>]
    extern bool DeleteObject(IntPtr value)

// One top-down 32-bit bitmap from the screen copy to the layered window, so a
// large area is copied once. The rows below the screen hold the masked strips.
type private SnapPixels(width: int, height: int) =
    let mutable dc, image, previous, bits = IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero
    let release() =
        if previous <> IntPtr.Zero then SnapImageNative.SelectObject(dc, previous) |> ignore
        if dc <> IntPtr.Zero then SnapImageNative.DeleteDC(dc) |> ignore
        if image <> IntPtr.Zero then SnapImageNative.DeleteObject(image) |> ignore
        previous <- IntPtr.Zero
        dc <- IntPtr.Zero
        image <- IntPtr.Zero
    do
        let mutable header = SnapImageNative.BitmapHeader(size = 40, width = width, height = -height, planes = 1s, bits = 32s)
        dc <- SnapImageNative.CreateCompatibleDC(IntPtr.Zero)
        image <- SnapImageNative.CreateDIBSection(IntPtr.Zero, &header, 0u, &bits, IntPtr.Zero, 0u)
        if dc = IntPtr.Zero || image = IntPtr.Zero then
            release()
            raise (SnapImageFailure "snapshot-bitmap")
        previous <- SnapImageNative.SelectObject(dc, image)
    member _.Dc = dc
    member _.Width = width
    member _.Height = height
    member _.CopyScreen(x, y, h) =
        let screen = SnapImageNative.GetDC(IntPtr.Zero)
        if screen = IntPtr.Zero then raise (SnapImageFailure "capture-dc")
        try
            if not (SnapImageNative.BitBlt(dc, 0, 0, width, h, screen, x, y, 0x00CC0020u)) then raise (SnapImageFailure "capture-copy")
        finally SnapImageNative.ReleaseDC(IntPtr.Zero, screen) |> ignore
        SnapImageNative.GdiFlush() |> ignore
    /// The screen copy has no alpha of its own.
    member _.MakeOpaque(rows: int) =
        let line = Array.zeroCreate<int> width
        for y in 0..rows-1 do
            let at = bits + nativeint (y*width*4)
            Marshal.Copy(at, line, 0, width)
            for x in 0..width-1 do line.[x] <- line.[x] ||| 0xFF000000
            Marshal.Copy(line, 0, at, width)
    /// Copies an opaque part to `row`, keeping it only where the mask shows.
    /// Captured colours already include the glass backdrop: a binary outline
    /// retains it without dark fringes.
    member _.AddMasked(x: int, y: int, mask: Bitmap, row: int) =
        let w,h = mask.Width,mask.Height
        let shape = mask.LockBits(Rectangle(0,0,w,h), Imaging.ImageLockMode.ReadOnly, Imaging.PixelFormat.Format32bppArgb)
        try
            let colors, alpha = Array.zeroCreate<int> w, Array.zeroCreate<int> w
            for i in 0..h-1 do
                Marshal.Copy(bits + nativeint (((y+i)*width+x)*4), colors, 0, w)
                Marshal.Copy(shape.Scan0 + nativeint (i*shape.Stride), alpha, 0, w)
                for k in 0..w-1 do if (alpha.[k] &&& 0xFF000000) = 0 then colors.[k] <- 0
                Marshal.Copy(colors, 0, bits + nativeint ((row+i)*width*4), w)
        finally mask.UnlockBits(shape)
    interface IDisposable with
        member _.Dispose() = release()

// DWM gives a layered source a thumbnail only while it is shown, but it may
// be entirely outside the displays: this one is never on screen.
type private FrozenSnapSource(pixels: SnapPixels) =
    let window = NativeWindow()
    let outside = SystemInformation.VirtualScreen
    do
        try
            window.CreateHandle(CreateParams(Width = pixels.Width, Height = pixels.Height,
                Style = 0x80000000, ExStyle = (0x08000000 ||| 0x80000 ||| 0x80 ||| 0x20)))
            let mutable position = SnapImageNative.Pair(x = outside.Right+100, y = outside.Top)
            let mutable size = SnapImageNative.Pair(x = pixels.Width, y = pixels.Height)
            let mutable origin = SnapImageNative.Pair()
            let mutable blend = SnapImageNative.Blend(alpha = 255uy, format = 1uy)
            if not (SnapImageNative.UpdateLayeredWindow(window.Handle, IntPtr.Zero, &position, &size,
                        pixels.Dc, &origin, 0u, &blend, 2u)) ||
               not (WinUserApi.SetWindowPos(window.Handle, IntPtr.Zero, 0, 0, 0, 0,
                        SetWindowPosFlags.SWP_NOMOVE ||| SetWindowPosFlags.SWP_NOSIZE ||| SetWindowPosFlags.SWP_NOZORDER |||
                        SetWindowPosFlags.SWP_NOACTIVATE ||| SetWindowPosFlags.SWP_SHOWWINDOW)) then
                raise (SnapImageFailure "snapshot-upload")
        with _ ->
            window.DestroyHandle()
            reraise()
    member _.Handle = window.Handle
    interface IDisposable with
        member _.Dispose() = window.DestroyHandle()

type SnapImageBand = {
    hwnd: IntPtr
    horizontal: bool
    anchor: float
    bounds: Rect
}

// A fixed composition destination. Only thumbnail properties change in motion.
type SnapImageSurface(source: IntPtr, coverage: Rect, oldOuter: Rect, oldFrame: Rect, oldBands: SnapImageBand list) =
    inherit Form(FormBorderStyle = FormBorderStyle.None, ShowInTaskbar = false,
                 StartPosition = FormStartPosition.Manual, AutoScaleMode = AutoScaleMode.None)
    let thumbnails = ResizeArray<IntPtr>()
    let mutable frozen : FrozenSnapSource option = None
    let mutable oldBandCrops : Map<IntPtr, SnapImageGeometry.Box> = Map.empty
    let mutable initial = IntPtr.Zero
    let mutable live, old = IntPtr.Zero, IntPtr.Zero
    let mutable liveCrop = (0,0,0,0)
    let mutable finalFrame = oldFrame
    let mutable bands : (IntPtr * SnapImageBand * Rect * int * int * bool) list = []
    let box (r: Rect) = r.x,r.y,r.width,r.height
    let nativeRect (x,y,w,h) =
        ThumbnailNative.NativeRect(left=x, top=y, right=x+w, bottom=y+h)
    let update thumbnail crop destination opacity =
        let _,_,w,h = destination
        let mutable p = Unchecked.defaultof<ThumbnailNative.Properties>
        p.flags <- 0x1Fu
        p.destination <- nativeRect (SnapImageGeometry.relative (box coverage) destination)
        p.source <- nativeRect crop
        p.opacity <- opacity
        p.visible <- if w>0 && h>0 && opacity>0uy then 1 else 0
        p.clientOnly <- 0
        ThumbnailNative.DwmUpdateThumbnailProperties(thumbnail, &p) = 0
    let register destination hwnd =
        let mutable handle = IntPtr.Zero
        let hr = ThumbnailNative.DwmRegisterThumbnail(destination, hwnd, &handle)
        if handle <> IntPtr.Zero then thumbnails.Add(handle)
        if hr <> 0 || handle = IntPtr.Zero then raise (SnapImageFailure "thumbnail-register")
        handle
    let size thumbnail =
        let mutable value = Size.Empty
        if ThumbnailNative.DwmQueryThumbnailSourceSize(thumbnail, &value) <> 0 || value.Width<=0 || value.Height<=0 then
            raise (SnapImageFailure "thumbnail-size")
        value.Width,value.Height
    let require ok = if not ok then raise (SnapImageFailure "thumbnail-update")
    override _.ShowWithoutActivation = true
    override this.CreateParams =
        let p = base.CreateParams
        p.ExStyle <- p.ExStyle ||| 0x08000000 ||| 0x80 ||| 0x80000 ||| 0x00200000
        p
    override _.OnPaintBackground(_) = ()
    override this.WndProc(message: Message byref) =
        match message.Msg with
        | 0x84 -> message.Result <- IntPtr(1)
        | 0x21 -> message.Result <- IntPtr(4)
        | value when value >= 0x0200 && value <= 0x020E -> message.Result <- IntPtr.Zero
        | _ -> base.WndProc(&message)

    // Above participating strips, below every foreign topmost window.
    member this.Restack(handles: IntPtr list) =
        let participants = Set.ofList (source :: handles)
        let mutable highest = source
        let mutable current = SnapImageNative.GetWindow(source, 3u)
        while current <> IntPtr.Zero do
            if participants.Contains current then highest <- current
            current <- SnapImageNative.GetWindow(current, 3u)
        let os = OS()
        let topmost = os.windowFromHwnd(highest).isTopMost
        // If another application's topmost window is below the group, there
        // is no stack slot satisfying both constraints. Use the window backend.
        let mutable below = SnapImageNative.GetWindow(highest, 2u)
        while below <> IntPtr.Zero do
            let window = os.windowFromHwnd(below)
            if below <> this.Handle && not (participants.Contains below) &&
               window.isTopMost && not window.pid.isCurrentProcess then
                raise (SnapImageFailure "surface-zorder")
            below <- SnapImageNative.GetWindow(below, 2u)
        if os.windowFromHwnd(this.Handle).isTopMost <> topmost then
            if not (WinUserApi.SetWindowPos(this.Handle, (if topmost then IntPtr(-1) else IntPtr(-2)), 0,0,0,0,
                        SetWindowPosFlags.SWP_NOMOVE ||| SetWindowPosFlags.SWP_NOSIZE |||
                        SetWindowPosFlags.SWP_NOACTIVATE ||| SetWindowPosFlags.SWP_NOOWNERZORDER)) then
                raise (SnapImageFailure "surface-band")
        let mutable previous = SnapImageNative.GetWindow(highest, 3u)
        if previous = this.Handle then previous <- SnapImageNative.GetWindow(this.Handle, 3u)
        // HWND_TOP stays in the normal band; do not insert a normal surface
        // after a topmost HWND, which can promote it on some placement paths.
        if not topmost && previous <> IntPtr.Zero && os.windowFromHwnd(previous).isTopMost then previous <- IntPtr.Zero
        WinUserApi.SetWindowPos(this.Handle, previous, coverage.x, coverage.y, coverage.width, coverage.height,
            SetWindowPosFlags.SWP_NOACTIVATE ||| SetWindowPosFlags.SWP_NOOWNERZORDER ||| SetWindowPosFlags.SWP_SHOWWINDOW)

    member this.Prepare(maskFor: IntPtr -> Bitmap option) =
        this.Bounds <- coverage.Rectangle
        let mutable affinity = 0u
        let affinityRead = SnapImageNative.GetWindowDisplayAffinity(source, &affinity)
        let monitorDpi = uint32 (Math.Round(Dpi.scaleForRect oldOuter * 96.0))
        if not (SnapImageGeometry.captureAllowed affinityRead affinity (WinUserApi.GetDpiForWindow(source)) monitorDpi) then
            raise (SnapImageFailure "capture-affinity-or-dpi")
        if coverage.width<=0 || coverage.height<=0 || int64 coverage.width * int64 coverage.height > 33554432L then
            raise (SnapImageFailure "capture-size")
        // One source window: the screen capture at the top, masked old strips
        // in an atlas below it. Transparent strip pixels never replay wallpaper.
        let masks = ResizeArray<SnapImageBand * Bitmap>()
        try
            for band in oldBands do
                match maskFor band.hwnd with
                | Some mask when mask.Width=band.bounds.width && mask.Height=band.bounds.height -> masks.Add(band,mask)
                | Some mask -> mask.Dispose()
                | None -> ()
            let atlasHeight = coverage.height + (masks |> Seq.sumBy (fun (_,mask) -> mask.Height))
            if int64 coverage.width * int64 atlasHeight > 33554432L then raise (SnapImageFailure "capture-size")
            use pixels = new SnapPixels(coverage.width, atlasHeight)
            pixels.CopyScreen(coverage.x, coverage.y, coverage.height)
            pixels.MakeOpaque(coverage.height)
            let mutable row = coverage.height
            for band,mask in masks do
                pixels.AddMasked(band.bounds.x-coverage.x, band.bounds.y-coverage.y, mask, row)
                oldBandCrops <- oldBandCrops.Add(band.hwnd,(0,row,mask.Width,mask.Height))
                row <- row+mask.Height
            frozen <- Some(new FrozenSnapSource(pixels))
        finally
            for _,mask in masks do mask.Dispose()
        // Validate live registrations before the final writer is allowed to run.
        for hwnd in source :: (oldBands |> List.map (fun b -> b.hwnd)) do
            let thumb = register this.Handle hwnd
            size thumb |> ignore
            require (update thumb (0,0,1,1) (box oldFrame) 0uy)
        initial <- register this.Handle frozen.Value.Handle
        let frozenWidth,frozenHeight = size initial
        if frozenWidth <> coverage.width || frozenHeight < coverage.height then raise (SnapImageFailure "snapshot-size")
        require (update initial (0,0,coverage.width,coverage.height) (box coverage) 255uy)
        if not (ThumbnailNative.SetLayeredWindowAttributes(this.Handle, 0u, 255uy, 2u)) then raise (SnapImageFailure "surface-alpha")
        if not (this.Restack(oldBands |> List.map (fun b -> b.hwnd))) then raise (SnapImageFailure "surface-show")

    member this.SetFinal(outer: Rect, frame: Rect, finalBands: SnapImageBand list, shadow: int) =
        finalFrame <- frame
        let finalAreas = SnapImageGeometry.inflate shadow (box outer) :: (finalBands |> List.map (fun b -> box b.bounds))
        if finalAreas |> List.exists (SnapImageGeometry.contains (box coverage) >> not) then raise (SnapImageFailure "coverage-changed")
        // Cover everything of the final window outside the old visible frame, its
        // old shadow included: a gap there would show the window before it arrives.
        let oldAreas = box oldFrame :: (oldBands |> List.map (fun b -> box b.bounds))
        for area in SnapImageGeometry.background finalAreas oldAreas do
            let thumb = register this.Handle frozen.Value.Handle
            require (update thumb (SnapImageGeometry.relative (box coverage) area) area 255uy)
        live <- register this.Handle source
        liveCrop <-
            match SnapImageGeometry.sourceCrop (box outer) (box frame) (size live) with
            | Some crop -> crop
            | None -> raise (SnapImageFailure "thumbnail-source")
        old <- register this.Handle frozen.Value.Handle
        let newBands =
            finalBands |> List.map (fun band ->
                let thumb = register this.Handle band.hwnd
                let sw,sh = size thumb
                if (sw,sh) <> (band.bounds.width,band.bounds.height) then raise (SnapImageFailure "band-source")
                let from = oldBands |> List.tryFind (fun b -> b.hwnd=band.hwnd) |> Option.map (fun b -> b.bounds)
                           |> Option.defaultWith (fun () ->
                               let x,y,w,h = SnapImageGeometry.translateFrame (box frame) (box band.bounds) (box oldFrame)
                               Rect(Pt(x,y),Sz(w,h)))
                thumb,band,from,sw,sh,false)
        let oldBandImages =
            oldBands |> List.sortBy (fun b -> if oldBandCrops.ContainsKey b.hwnd then 0 else 1)
            |> List.distinctBy (fun b -> box b.bounds) |> List.map (fun band ->
                let thumb = register this.Handle frozen.Value.Handle
                let dest = finalBands |> List.tryFind (fun b -> b.hwnd=band.hwnd) |> Option.map (fun b -> b.bounds)
                           |> Option.defaultWith (fun () ->
                               let x,y,w,h = SnapImageGeometry.translateFrame (box oldFrame) (box band.bounds) (box frame)
                               Rect(Pt(x,y),Sz(w,h)))
                thumb,{band with bounds=dest},band.bounds,band.bounds.width,band.bounds.height,true)
        bands <- newBands @ oldBandImages
        require (this.Present(0.0))
        require (update initial (0,0,coverage.width,coverage.height) (box coverage) 0uy)
        if not (this.Restack(finalBands |> List.map (fun b -> b.hwnd))) then raise (SnapImageFailure "surface-restack")

    member _.Present(time: float) =
        let frame = SnapAnimation.rectangle (box oldFrame) (box finalFrame) time
        let opacity = SnapImageGeometry.opacity time
        let mutable ok = update live (SnapImageGeometry.uniformCrop liveCrop frame) frame 255uy
        let oldCrop = SnapImageGeometry.relative (box coverage) (box oldFrame)
        ok <- update old (SnapImageGeometry.uniformCrop oldCrop frame) frame opacity && ok
        for thumb,band,from,sw,sh,isOld in bands do
            let crop,dest = SnapImageGeometry.band band.horizontal band.anchor (box from) (box band.bounds) frame time (sw,sh)
            let crop =
                if isOld then
                    let x,y,w,h = crop
                    let ox,oy,_,_ = oldBandCrops.TryFind band.hwnd
                                    |> Option.defaultValue (from.x-coverage.x,from.y-coverage.y,sw,sh)
                    x+ox,y+oy,w,h
                else crop
            ok <- update thumb crop dest (if isOld then opacity else 255uy) && ok
        ok

    override this.Dispose(disposing) =
        try
            for thumb in thumbnails do ThumbnailNative.DwmUnregisterThumbnail(thumb) |> ignore
            thumbnails.Clear()
        finally
            try
                frozen |> Option.iter (fun value -> (value :> IDisposable).Dispose())
                frozen <- None
            finally base.Dispose(disposing)

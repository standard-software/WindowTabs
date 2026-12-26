namespace Bemo
open System
open System.Drawing
open System.Runtime.InteropServices

type ContextMenuItem =
    | CmiRegular of CmiRegular
    | CmiPreview of CmiRegular * (unit -> Rect option)
    | CmiPreviewFrom of CmiRegular * (unit -> Rect option) * (unit -> Rect option)
    | CmiAtMenuWindowRect of CmiRegular * (Rectangle option -> unit)
    | CmiSeparator
    | CmiPopUp of CmiPopUp

and CmiRegular = {
    text: string
    image: Option<Img>
    click: unit -> unit
    flags: List2<int>
    }

and CmiPopUp = {
    text: string
    image: Option<Img>
    items: List2<ContextMenuItem>
    flags: List2<int>
    }

module Win32Menu =
    let private beforeShowEvent = Event<unit>()
    // Runs on the menu caller's thread before native menu setup.
    let beforeShow = beforeShowEvent.Publish

    // Geometry uses physical screen pixels, including negative monitor origins.
    let menuAnchorPosition (work: Rectangle) (target: Rectangle) (size: Size) =
        let candidates =
            [ Point(target.Left, target.Bottom); Point(target.Left, target.Top - size.Height)
              Point(target.Right - size.Width, target.Bottom); Point(target.Right - size.Width, target.Top - size.Height) ]
        match candidates |> List.tryFind (fun p -> work.Contains(Rectangle(p, size))) with
        | Some p -> p
        | None ->
            let clamp start finish length value = max start (min value (finish - length))
            let y = clamp work.Top work.Bottom size.Height target.Top
            let sides = [ Point(target.Right, y); Point(target.Left - size.Width, y) ]
            match sides |> List.tryFind (fun p ->
                let rect = Rectangle(p, size)
                work.Contains(rect) && not (target.IntersectsWith(rect))) with
            | Some p -> p
            | None ->
                // Visibility takes priority when no non-overlapping placement fits.
                // An oversized axis starts at the work area's leading edge.
                Point(clamp work.Left work.Right size.Width target.Left,
                      clamp work.Top work.Bottom size.Height target.Bottom)

    /// Beside a bar and next to the pointer: below or above a horizontal bar,
    /// right or left of a vertical one, sliding along it to stay on the display.
    let barMenuPosition horizontal (work: Rectangle) (bar: Rectangle) (at: Point) (size: Size) =
        let clamp start finish length value = max start (min value (finish - length))
        let x = clamp work.Left work.Right size.Width at.X
        let y = clamp work.Top work.Bottom size.Height at.Y
        let candidates =
            if horizontal then [ Point(x, bar.Bottom); Point(x, bar.Top - size.Height) ]
            else [ Point(bar.Right, y); Point(bar.Left - size.Width, y) ]
        candidates |> List.tryFind (fun p -> work.Contains(Rectangle(p, size)))
        // Visibility takes priority when neither side has room.
        |> Option.defaultValue (Point(x, y))

    // Resolve only the actual window under the point; a covered menu must not
    // contribute item hits. Keeping this selection pure allows overlap tests.
    let internal tryFindMenuForWindow (windowAtPoint: IntPtr) (visibleMenus: Map<IntPtr, IntPtr>) =
        if windowAtPoint = IntPtr.Zero then None
        else visibleMenus |> Map.tryPick (fun menu window ->
            if window = windowAtPoint then Some menu else None)
    /// Top-level menu handle (valid while menu is displayed)
    let mutable lastTopMenuHandle = IntPtr.Zero
    /// Whether dark mode is enabled for the current menu
    let mutable isDarkMode = false

    [<DllImport("user32.dll")>]
    extern bool EndMenu()

    // Owner window of the menu that is open now (IntPtr.Zero when none). Each
    // tab group shows its menu from its own thread, so nothing in Windows stops
    // a right-click on another group from opening a second menu beside the
    // first; show closes the open one itself.
    let private openMenuGate = obj()
    let mutable private openMenuOwner = IntPtr.Zero

    // EndMenu only ends a menu of the calling thread. From another thread the
    // menu's owner is sent WM_CANCELMODE, which ends its menu loop the same
    // way. Sent rather than posted so the old menu is gone before the new one
    // appears; the timeout keeps a hung owner from holding the new menu up.
    let private closeMenuOwnedBy (owner: IntPtr) =
#if DEBUG
        MenuTrace.snapshot owner "closeMenuOwnedBy"
#endif
        let mutable result = IntPtr.Zero
        WinUserApi.SendMessageTimeout(owner, WindowMessages.WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero,
            SendMessageTimeoutFlags.SMTO_ABORTIFHUNG, 200, &result) |> ignore

    /// Show a popup menu at `pt`. `scale` is the DPI scale of the monitor the
    /// menu is anchored on; the caller decides it once and uses the same value
    /// for whatever it draws into the menu, so no picture is produced at one
    /// scale and displayed at another.
    let private showPlaced (position: Rectangle -> Rectangle -> Size -> Point) alignment (onDisplayOf: Rect -> Rect) (consumeDismissPress: Pt -> bool) (anchor: Rect option) (hwnd:IntPtr) (pt:Pt) (scale:float) (items:List2<_>) (enableDarkMode:bool) =
        if DialogState.isSwitching() then () else
        beforeShowEvent.Trigger()
        let placement = anchor |> Option.bind (fun target ->
            let mutable rect = (onDisplayOf target).RECT
            let monitor = WinUserApi.MonitorFromRect(&rect, MonitorFlags.MONITOR_DEFAULTTONEAREST)
            Mon.fromHMonitor monitor |> Option.map (fun mon -> target, mon.workRect))
        // Set dark mode or light mode for this menu
        DarkMode.setDarkModeForMenus(enableDarkMode)
        isDarkMode <- enableDarkMode

        let id = ref 0

        let nextId() =
            id := id.Value + 1
            id.Value

        let handlers = ref (Map2())
        let previews = ref (Map.empty<int, (unit -> Rect option) * (unit -> Rect option)>)
        use preview = new SnapPreview()
#if DEBUG
        preview.TraceMenuOwner <- hwnd
#endif
        let mutable previewId = None

        let menus = ref (Set2())
        let bitmaps = ResizeArray<IntPtr>()
        let safely (f: unit -> unit) = try f() with _ -> ()
        // Keep menu bitmaps alive through click handlers, including on failure.
        // This scope also covers exceptions while creating nested menus.
        use menuResources =
            { new IDisposable with
                member this.Dispose() =
                    lastTopMenuHandle <- IntPtr.Zero
                    menus.Value.items.iter (fun hMenu ->
                        safely (fun () -> WinUserApi.DestroyMenu(hMenu).ignore))
                    for hBitmap in bitmaps do
                        safely (fun () -> WinGdiApi.DeleteObject(hBitmap).ignore) }

        // Track item ID to (menuHandle, zero-based position) for GetMenuItemRect
        let cachedItemRects = ref (Map.empty<int, RECT>)
        // Retain measured popup bounds after native tracking destroys its windows.
        let cachedMenuRects = ref (Map.empty<IntPtr, Rectangle>)
        let idToMenuPos = ref (Map.empty<int, IntPtr * int>)
        let menuPosCounter = ref (Map.empty<IntPtr, int>)

        // Track submenu handle to its parent menu handle (cascade hierarchy)
        let subMenuParent = ref (Map.empty<IntPtr, IntPtr>)

        // Menu item bitmaps are device pixels. The menu itself is drawn by the
        // system at the DPI of the monitor it pops up on, so the icons follow
        // that scale instead of staying 16 px next to 1.5x-sized menu text.
        // Above 100% the images handed in are 32 px (see
        // TabStripDecorator.updateGroupInfo), so this is a downscale rather
        // than a blurry upscale; at 100% it is 16 -> 16, i.e. unchanged.
        let menuIconSize = Dpi.px scale 16

        let rec createMenu (items:List2<_>) : int =
            let hMenu = WinUserApi.CreatePopupMenu()
            let addImage id (image:Option<Img>) =
                image.iter <| fun image ->
                    // resize always creates a new bitmap, even at the same size.
                    let resized = image.resize(Sz(menuIconSize, menuIconSize))
                    use bitmap = resized.bitmap
                    let hBitmap = resized.hbitmap
                    bitmaps.Add(hBitmap)
                    WinUserApi.SetMenuItemBitmaps(hMenu, id, 1, hBitmap, hBitmap).ignore
            menus := menus.Value.add hMenu
            menuPosCounter := (!menuPosCounter).Add(hMenu, 0)
            items.iter <| fun item ->
                let pos = (!menuPosCounter).[hMenu]
                menuPosCounter := (!menuPosCounter).Add(hMenu, pos + 1)
                let previewForItem =
                    match item with
                    | CmiPreview(_, calculate) -> Some(calculate, fun () -> None)
                    | CmiPreviewFrom(_, calculate, source) -> Some(calculate, source)
                    | _ -> None
                let anchoredClick = match item with CmiAtMenuWindowRect(_, click) -> Some click | _ -> None
                match item with
                | CmiAtMenuWindowRect(item, _)
                | CmiRegular(item)
                | CmiPreview(item, _)
                | CmiPreviewFrom(item, _, _) ->
                    let id = nextId()
                    if not (item.flags.any(fun flag -> flag &&& (MenuFlags.MF_GRAYED ||| MenuFlags.MF_DISABLED) <> 0)) then
                        previewForItem |> Option.iter (fun calculate -> previews := (!previews).Add(id, calculate))
                    idToMenuPos := (!idToMenuPos).Add(id, (hMenu, pos))
                    WinUserApi.AppendMenu(hMenu,
                        item.flags.append(MenuFlags.MF_STRING).reduce((|||)),
                        id, item.text).ignore
                    addImage id item.image
                    let click =
                        match anchoredClick with
                        | Some invoke -> fun () ->
                            invoke ((!cachedMenuRects).TryFind(hMenu))
                        | None -> item.click
                    handlers := handlers.Value.add id click
                | CmiSeparator ->
                    let id = nextId()
                    WinUserApi.AppendMenu(hMenu, MenuFlags.MF_SEPARATOR, id, "").ignore
                | CmiPopUp(item) ->
                    let hSubMenu = createMenu item.items
                    subMenuParent := (!subMenuParent).Add(IntPtr(hSubMenu), hMenu)
                    let flags = item.flags.append(MenuFlags.MF_POPUP).reduce((|||))
                    WinUserApi.AppendMenu(hMenu, flags, hSubMenu, item.text).ignore
                    addImage hSubMenu item.image
            int(hMenu)

        let hMenu = IntPtr(createMenu items)
        lastTopMenuHandle <- hMenu

        // Windows opens a submenu to the left only when it does not fit on the
        // right, and each level decides independently.  So when level 2 opens
        // to the left (menu near the right screen edge), level 3 can still
        // open to the right and cover level 1.  Enforce a consistent cascade:
        // once a submenu has opened to the left of its parent, place its child
        // submenus on the left side too (unless there is no room on the left).
        let windowRect (w:IntPtr) =
            let mutable r = RECT()
            WinUserApi.GetWindowRect(w, &r) |> ignore
            r
        let cacheMenuWindowRect (window: IntPtr) =
            let menu = WinUserApi.SendMessage(window, WindowMessages.MN_GETHMENU, IntPtr.Zero, IntPtr.Zero)
            if menus.Value.contains(menu) then
                let mutable rect = RECT()
                if WinUserApi.GetWindowRect(window, &rect) && rect.Right > rect.Left && rect.Bottom > rect.Top then
                    cachedMenuRects := (!cachedMenuRects).Add(menu, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom))
        let centerX (r:RECT) = (r.Left + r.Right) / 2
        // Map our currently visible menus to their windows (class #32768)
#if DEBUG
        let mutable tracedWindows = Map.empty<IntPtr, IntPtr>
#endif
        let visibleMenuWindows() =
            let rec collectMenuWindows (prev:IntPtr) acc =
                let w = WinUserApi.FindWindowEx(IntPtr.Zero, prev, "#32768", IntPtr.Zero)
                if w = IntPtr.Zero then acc else collectMenuWindows w (w :: acc)
            collectMenuWindows IntPtr.Zero []
            |> List.choose(fun w ->
                if WinUserApi.IsWindowVisible(w) then
                    let hm = WinUserApi.SendMessage(w, WindowMessages.MN_GETHMENU, IntPtr.Zero, IntPtr.Zero)
                    if menus.Value.contains(hm) then Some(hm, w) else None
                else None)
            |> Map.ofList
#if DEBUG
            |> fun current ->
                let changes event (before: Map<IntPtr, IntPtr>) (after: Map<IntPtr, IntPtr>) =
                    before |> Map.iter (fun menu window ->
                        if Map.tryFind menu after <> Some window then
                            MenuTrace.log (fun () -> sprintf "%s owner=%X menu=%X window=%X" event (hwnd.ToInt64()) (menu.ToInt64()) (window.ToInt64())))
                changes "menu-window-hidden" tracedWindows current
                changes "menu-window-visible" current tracedWindows
                tracedWindows <- current
                current
#endif
        // If childMenu's parent submenu opened to the left of the grandparent
        // menu and childMenu (proposed at x, width wide) would open on the
        // right side of the parent, return the x that places it on the left.
        let leftCascadeX (childMenu:IntPtr) (x:int) (width:int) =
            match (!subMenuParent).TryFind(childMenu) with
            | None -> None
            | Some(parentMenu) ->
                let hmenuToHwnd = visibleMenuWindows()
                let parentWnd = hmenuToHwnd.TryFind(parentMenu)
                let grandWnd = (!subMenuParent).TryFind(parentMenu) |> Option.bind hmenuToHwnd.TryFind
                match parentWnd, grandWnd with
                | Some(pw), Some(gw) ->
                    let pr, gr = windowRect pw, windowRect gw
                    let parentOpenedLeft = centerX pr < centerX gr
                    let childOnRight = x + width / 2 > centerX pr
                    if parentOpenedLeft && childOnRight then
                        // Reproduce the horizontal overlap Windows used
                        // between the parent and grandparent menus
                        let overlapX = pr.Right - gr.Left
                        let newX = pr.Left - width + overlapX
                        if newX >= System.Windows.Forms.SystemInformation.VirtualScreen.Left
                        then Some(newX) else None
                    else None
                | _ -> None

        // Primary, flicker-free path: a thread-local CBT hook subclasses each
        // menu window as it is created, and the subclass rewrites the
        // WM_WINDOWPOSCHANGING that positions the window before it is shown.
        let subclassed = ref (Map.empty<IntPtr, IntPtr>)
        let removeSubclass (hwndMenu:IntPtr) =
            match (!subclassed).TryFind(hwndMenu) with
            | Some(orig) ->
                WinUserApi.SetWindowLong(hwndMenu, WindowLongFieldOffset.GWL_WNDPROC, orig) |> ignore
                subclassed := (!subclassed).Remove(hwndMenu)
            | None -> ()
        let menuWndProc = WNDPROC(fun hwndMenu msg wParam lParam ->
            let orig = match (!subclassed).TryFind(hwndMenu) with Some(o) -> o | None -> IntPtr.Zero
            if msg = WindowMessages.WM_WINDOWPOSCHANGING then
                try
                    let wp = Marshal.PtrToStructure(lParam, typeof<WINDOWPOS>) :?> WINDOWPOS
                    if wp.IsMove then
                        let hm = WinUserApi.SendMessage(hwndMenu, WindowMessages.MN_GETHMENU, IntPtr.Zero, IntPtr.Zero)
                        let width = if wp.IsSize then wp.cx else (let r = windowRect hwndMenu in r.Right - r.Left)
                        let height = if wp.IsSize then wp.cy else (let r = windowRect hwndMenu in r.Bottom - r.Top)
                        match placement with
                        | Some(target, work) when hm = hMenu && width > 0 && height > 0 ->
                            let at = position work.Rectangle target.Rectangle (Size(width, height))
                            wp.x <- at.X
                            wp.y <- at.Y
                            Marshal.StructureToPtr(wp, lParam, false)
                        | _ -> ()
                        match leftCascadeX hm wp.x width with
                        | Some(newX) ->
#if DEBUG
                            MenuTrace.log (fun () -> sprintf "cascade-subclass owner=%X menu=%X window=%X x=%d y=%d newX=%d width=%d flags=%X" (hwnd.ToInt64()) (hm.ToInt64()) (hwndMenu.ToInt64()) wp.x wp.y newX width wp.flags)
#endif
                            wp.x <- newX
                            Marshal.StructureToPtr(wp, lParam, false)
                        | None -> ()
                with _ -> ()
#if DEBUG
            if msg = WindowMessages.WM_NCDESTROY then
                MenuTrace.log (fun () -> sprintf "menu-window-destroy owner=%X window=%X" (hwnd.ToInt64()) (hwndMenu.ToInt64()))
#endif
            // Capture before teardown, including selection by keyboard between timer ticks.
            if msg = WindowMessages.WM_DESTROY then
                try cacheMenuWindowRect hwndMenu with _ -> ()
            if msg = WindowMessages.WM_NCDESTROY then removeSubclass hwndMenu
            let result =
                if orig = IntPtr.Zero then 0
                else WinUserApi.CallWindowProc(orig, hwndMenu, msg, wParam, lParam)
            // Read the actual position after native placement and cascade corrections.
            if msg = WindowMessages.WM_WINDOWPOSCHANGED then
                try cacheMenuWindowRect hwndMenu with _ -> ()
            result)
        let cbtProc = HOOKPROC(fun nCode wParam lParam ->
#if DEBUG
            // HCBT_ACTIVATE and HCBT_SETFOCUS carry the affected HWND.
            if nCode = 5 || nCode = 9 then
                MenuTrace.log (fun () -> sprintf "cbt-focus owner=%X code=%d window=%X foreground=%X" (hwnd.ToInt64()) nCode (wParam.ToInt64()) (WinUserApi.GetForegroundWindow().ToInt64()))
                if wParam = hwnd then
                    // Capture synchronously on the callback thread, without symbols,
                    // paths, signatures, arguments, or exception text. Native frames
                    // and callers on other threads are not available here.
                    MenuTrace.log (fun () ->
                        let frames = Diagnostics.StackTrace(false).GetFrames()
                        let names =
                            if isNull frames then [||] else
                            frames |> Array.truncate 64 |> Array.choose (fun frame ->
                                let methodInfo = frame.GetMethod()
                                if isNull methodInfo then None else Some methodInfo.Name)
                        sprintf "cbt-owner-stack owner=%X code=%d methods=%s"
                            (hwnd.ToInt64()) nCode (String.Join(" > ", names)))
#endif
            if nCode = WindowHookCbtEvents.HCBT_CREATEWND then
                try
                    if Win32Helper.GetClassName(wParam) = "#32768" then
                        let orig = WinUserApi.SetWindowLong(wParam, WindowLongFieldOffset.GWL_WNDPROC, menuWndProc)
                        subclassed := (!subclassed).Add(wParam, orig)
#if DEBUG
                        MenuTrace.log (fun () -> sprintf "menu-window-create owner=%X window=%X" (hwnd.ToInt64()) (wParam.ToInt64()))
#endif
                with _ -> ()
            WinUserApi.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam))
        let menuWndProcHandle = GCHandle.Alloc(menuWndProc)
        let cbtProcHandle = GCHandle.Alloc(cbtProc)
        let cbtHook = WinUserApi.SetWindowsHookEx(WindowHookTypes.WH_CBT, cbtProc, IntPtr.Zero, WinBaseApi.GetCurrentThreadId())

        // Fallback: fix up any submenu that was still shown on the wrong side
        let movedSubMenus = ref (Set.empty<IntPtr>)
        let enforceCascadeDirection() =
            let hmenuToHwnd = visibleMenuWindows()
            // A submenu that closed becomes eligible for repositioning again
            movedSubMenus := (!movedSubMenus) |> Set.filter hmenuToHwnd.ContainsKey
            for kvp in hmenuToHwnd do
                let childMenu, cw = kvp.Key, kvp.Value
                if not ((!movedSubMenus).Contains(childMenu)) then
                    let cr = windowRect cw
                    match leftCascadeX childMenu cr.Left (cr.Right - cr.Left) with
                    | Some(newX) ->
#if DEBUG
                        MenuTrace.log (fun () -> sprintf "cascade-fallback owner=%X menu=%X window=%X x=%d y=%d newX=%d" (hwnd.ToInt64()) (childMenu.ToInt64()) (cw.ToInt64()) cr.Left cr.Top newX)
#endif
                        WinUserApi.SetWindowPos(cw, IntPtr.Zero, newX, cr.Top, 0, 0,
                            SetWindowPosFlags.SWP_NOSIZE ||| SetWindowPosFlags.SWP_NOZORDER ||| SetWindowPosFlags.SWP_NOACTIVATE).ignore
                        movedSubMenus := (!movedSubMenus).Add(childMenu)
                    | None -> ()

        // When a foreground window already exists, the menu is shown without
        // activating the group. Windows only closes such a menu for clicks
        // inside the application. So a mouse press
        // anywhere outside the menu's windows, or another window becoming the
        // foreground, ends it here.
        let mouseButtons = [ 0x01; 0x02; 0x04 ] // VK_LBUTTON, VK_RBUTTON, VK_MBUTTON
        // Bit 0 reports a press since the previous call; read once now so the
        // right-click that opened the menu does not count.
        let pressedSinceLastCheck () =
            mouseButtons |> List.fold (fun acc vk -> (WinUserApi.GetAsyncKeyState(vk) &&& 0x8001s) <> 0s || acc) false
        pressedSinceLastCheck () |> ignore
        let mutable foregroundAtOpen = WinUserApi.GetForegroundWindow()
        let foregroundSeenElsewhere = ref false
        // WindowFromPoint resolves overlap in screen z-order, including windows
        // outside this menu. Rectangle unions would count covered menus too.
        let menuAtPoint (x: int) (y: int) =
            let windowAtPoint = WinUserApi.WindowFromPoint(POINT(x, y))
            visibleMenuWindows() |> tryFindMenuForWindow windowAtPoint
        let pointOverMenu (x: int) (y: int) =
            menuAtPoint x y |> Option.isSome
#if DEBUG
        let mutable tracedForeground = foregroundAtOpen
        let traceSnapshot reason =
            MenuTrace.log (fun () ->
                let mutable cursor = POINT()
                WinUserApi.GetCursorPos(&cursor) |> ignore
                sprintf "close-request reason=%s owner=%X menu=%X foreground=%X openedForeground=%X x=%d y=%d pointOverMenu=%b" reason (hwnd.ToInt64()) (hMenu.ToInt64()) (WinUserApi.GetForegroundWindow().ToInt64()) (foregroundAtOpen.ToInt64()) cursor.X cursor.Y (pointOverMenu cursor.X cursor.Y))
#endif
        let closeOnOutsideInput (cursor: POINT) =
            let pressed = pressedSinceLastCheck ()
            // Zero means "no window is in the foreground", which Windows
            // reports for a moment while a menu is being worked - opening a
            // submenu from its parent item does it - and that is not a switch
            // to another window. A real switch also stays put, so it has to
            // hold for two reads before the menu is ended.
            let foregroundNow = WinUserApi.GetForegroundWindow()
#if DEBUG
            if foregroundNow <> tracedForeground then
                MenuTrace.log (fun () -> sprintf "foreground-change owner=%X before=%X after=%X openedForeground=%X previousAway=%b pressed=%b x=%d y=%d" (hwnd.ToInt64()) (tracedForeground.ToInt64()) (foregroundNow.ToInt64()) (foregroundAtOpen.ToInt64()) foregroundSeenElsewhere.Value pressed cursor.X cursor.Y)
                tracedForeground <- foregroundNow
#endif
            let switchedAway =
                foregroundNow <> IntPtr.Zero && foregroundNow <> foregroundAtOpen
            if switchedAway && foregroundSeenElsewhere.Value then
#if DEBUG
                traceSnapshot "foreground-switch"
#endif
                EndMenu() |> ignore
            elif pressed && not (pointOverMenu cursor.X cursor.Y) then
#if DEBUG
                traceSnapshot "outside-press"
#endif
                EndMenu() |> ignore
            foregroundSeenElsewhere := switchedAway

        // Polling misses a press on the window that is already active: the
        // foreground does not change, and a short click can fall between two
        // reads. A low-level mouse hook, installed only while the menu is open,
        // is told about every press wherever it lands. Its callback runs on
        // this thread, which the menu loop keeps pumping.
        // Is the point on an item that only opens a submenu? Such an item does
        // nothing when clicked - hovering opens it - so the press can be
        // dropped, and dropping it is what keeps Windows from losing the
        // foreground window under a menu whose owner is not the active window.
        let pointOverSubMenuParent (x: int) (y: int) =
            match menuAtPoint x y with
            | None -> false
            | Some hMenu ->
                let count = WinUserApi.GetMenuItemCount(hMenu)
                seq { 0 .. count - 1 }
                |> Seq.exists (fun i ->
                    let mutable ir = RECT()
                    WinUserApi.GetMenuItemRect(hwnd, hMenu, i, &ir)
                    && x >= ir.Left && x < ir.Right && y >= ir.Top && y < ir.Bottom
                    && WinUserApi.GetSubMenu(hMenu, i) <> IntPtr.Zero)
        // A right-click ON the menu does nothing in Windows menus, but on a menu
        // whose owner is not the foreground window it puts the desktop into
        // "no foreground window" - and the next submenu to open from there is
        // taken down together with the whole menu. The press is swallowed
        // instead, so that state is never entered.
        let cacheItemRects () =
            visibleMenuWindows() |> Map.iter (fun _ window -> cacheMenuWindowRect window)
            for kvp in !idToMenuPos do
                let menu, position = kvp.Value
                let mutable rect = RECT()
                if WinUserApi.GetMenuItemRect(hwnd, menu, position, &rect) then
                    cachedItemRects := (!cachedItemRects).Add(kvp.Key, rect)
        let mouseHookProc = HOOKPROC(fun nCode wParam lParam ->
            let mutable swallow = false
            if nCode >= 0 then
                try
                    let msg = wParam.ToInt32()
                    if msg = 0x0201 || msg = 0x0202 then cacheItemRects()
                    // MSLLHOOKSTRUCT starts with the point, in physical pixels
                    let x = Marshal.ReadInt32(lParam, 0)
                    let y = Marshal.ReadInt32(lParam, 4)
                    // WM_RBUTTONDOWN, WM_RBUTTONUP, WM_RBUTTONDBLCLK
                    if msg = 0x0204 || msg = 0x0205 || msg = 0x0206 then
                        if pointOverMenu x y then swallow <- true
                        elif msg = 0x0204 then
#if DEBUG
                            traceSnapshot "hook-right"
#endif
                            EndMenu() |> ignore
                    // WM_LBUTTONDOWN, WM_LBUTTONUP, WM_LBUTTONDBLCLK
                    elif msg = 0x0201 || msg = 0x0202 || msg = 0x0203 then
                        if pointOverSubMenuParent x y then swallow <- true
                        elif msg = 0x0201 && not (pointOverMenu x y) then
                            // Consume only the opener's toggle press. Passing it on
                            // would arm a new strip click after this modal loop ends.
                            // No marker or hook survives to consume a later click.
                            let consume = try consumeDismissPress (Pt(x, y)) with _ -> false
#if DEBUG
                            traceSnapshot "hook-left"
#endif
                            let ended = EndMenu()
                            if consume && ended then swallow <- true
                    // WM_MBUTTONDOWN, WM_XBUTTONDOWN
                    elif msg = 0x0207 || msg = 0x020B then
                        if not (pointOverMenu x y) then
#if DEBUG
                            traceSnapshot (if msg = 0x0207 then "hook-middle" else "hook-x")
#endif
                            EndMenu() |> ignore
#if DEBUG
                    if msg >= 0x0201 && msg <= 0x020D then
                        MenuTrace.log (fun () -> sprintf "mouse-hook owner=%X msg=%X x=%d y=%d flags=%X swallow=%b" (hwnd.ToInt64()) msg x y (Marshal.ReadInt32(lParam, 12)) swallow)
#endif
                with _ -> ()
            if swallow then 1
            else WinUserApi.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam))
        let mouseHookProcHandle = GCHandle.Alloc(mouseHookProc)

        // Timer to cache cursor position and item rects while menu is displayed
        let cachedCursor = ref (POINT())
        let trackTimer = new System.Windows.Forms.Timer(Interval = 16)
        trackTimer.Tick.Add(fun _ ->
            if DialogState.isSwitching() then EndMenu() |> ignore
            let mutable pt = POINT()
            WinUserApi.GetCursorPos(&pt) |> ignore
            cachedCursor := pt
            try closeOnOutsideInput pt with _ -> ()
            try cacheItemRects() with _ -> ()
            try
                let hovered =
                    menuAtPoint pt.X pt.Y |> Option.bind (fun menu ->
                        (!idToMenuPos) |> Map.tryPick (fun id (owner, _) ->
                            if owner <> menu then None else
                            (!cachedItemRects).TryFind(id) |> Option.bind (fun r ->
                                if pt.X >= r.Left && pt.X < r.Right && pt.Y >= r.Top && pt.Y < r.Bottom
                                then Some id else None)))
                if hovered <> previewId then
                    previewId <- hovered
                    let selected = hovered |> Option.bind (fun id -> (!previews).TryFind(id))
                    let bounds = selected |> Option.bind (fun (calculate, _) -> calculate())
                    let source = if bounds.IsSome then selected |> Option.bind (fun (_, source) -> source()) else None
                    preview.UpdateBounds(bounds, enableDarkMode, visibleMenuWindows() |> Map.toList |> List.map snd, ?startBounds = source)
            with _ -> preview.HideImmediately()
            try
                enforceCascadeDirection()
                if preview.Visible then preview.KeepBehind(visibleMenuWindows() |> Map.toList |> List.map snd)
            with _ -> preview.HideImmediately()
        )
        // The mouse hook is system-wide and the CBT hook thread-wide, so both
        // have to come off however the menu ends. The hook goes in INSIDE the
        // protected block - installing it, starting the timer, closing another
        // group's menu and the menu loop itself are one unit - and every step
        // of the cleanup stands on its own, so one failing step cannot skip
        // the ones after it and leave a low-level hook in every application's
        // input path for the rest of the session.
        let mutable mouseHook = IntPtr.Zero
        let id =
            try
                mouseHook <- WinUserApi.SetWindowsHookEx(WindowHookTypes.WH_MOUSE_LL, mouseHookProc, WinBaseApi.GetModuleHandle(IntPtr.Zero), 0)
                let previousOwner = lock openMenuGate (fun () ->
                    let previous = openMenuOwner
                    openMenuOwner <- hwnd
                    previous)
                if previousOwner <> IntPtr.Zero && previousOwner <> hwnd then
                    closeMenuOwnedBy previousOwner

                // With no foreground window, native submenu tracking can activate
                // the owner mid-loop and dismiss the cascade. Establish it before
                // tracking, but never activate a group over an existing foreground.
                let foregroundBefore = WinUserApi.GetForegroundWindow()
                if foregroundBefore = IntPtr.Zero then
                    let activated = WinUserApi.SetForegroundWindow(hwnd)
                    foregroundAtOpen <- WinUserApi.GetForegroundWindow()
#if DEBUG
                    MenuTrace.log (fun () -> sprintf "menu-foreground-prepare owner=%X before=%X after=%X success=%b"
                                                (hwnd.ToInt64()) (foregroundBefore.ToInt64()) (foregroundAtOpen.ToInt64()) activated)
#else
                    ignore activated
#endif
                else foregroundAtOpen <- foregroundBefore
                foregroundSeenElsewhere := false
#if DEBUG
                tracedForeground <- foregroundAtOpen
#endif
                // Activation can pump messages; start polling only after its
                // resulting foreground has become the dismissal baseline.
                trackTimer.Start()

#if DEBUG
                MenuTrace.register hwnd traceSnapshot
                MenuTrace.log (fun () -> sprintf "menu-open owner=%X menu=%X openedForeground=%X x=%d y=%d mouseHook=%X cbtHook=%X" (hwnd.ToInt64()) (hMenu.ToInt64()) (foregroundAtOpen.ToInt64()) pt.x pt.y (mouseHook.ToInt64()) (cbtHook.ToInt64()))
#endif
                let selected =
                    match placement with
                    | None ->
                        WinUserApi.TrackPopupMenuEx(hMenu, TrackPopupMenuFlags.TPM_RETURNCMD, pt.x, pt.y, hwnd, IntPtr.Zero)
                    | Some(target, work) ->
                        let mutable parameters = TPMPARAMS()
                        parameters.cbSize <- Marshal.SizeOf(typeof<TPMPARAMS>)
                        parameters.rcExclude <- target.RECT
                        // Keep the initial anchor on the target monitor at its edges.
                        let x = max work.left (min target.left (work.right - 1))
                        let y = max work.top (min target.bottom (work.bottom - 1))
                        let flags = TrackPopupMenuFlags.TPM_RETURNCMD ||| alignment ||| 0x10000 // TPM_WORKAREA
                        WinUserApi.TrackPopupMenuEx(hMenu, flags, x, y, hwnd, &parameters)
#if DEBUG
                MenuTrace.log (fun () -> sprintf "track-return owner=%X menu=%X result=%d foreground=%X" (hwnd.ToInt64()) (hMenu.ToInt64()) selected (WinUserApi.GetForegroundWindow().ToInt64()))
                visibleMenuWindows() |> ignore
#endif
                selected
            finally
#if DEBUG
                MenuTrace.log (fun () -> sprintf "menu-cleanup owner=%X menu=%X" (hwnd.ToInt64()) (hMenu.ToInt64()))
                MenuTrace.unregister hwnd
#endif
                safely (fun () ->
                    lock openMenuGate (fun () ->
                        if openMenuOwner = hwnd then openMenuOwner <- IntPtr.Zero))

                safely (fun () -> preview.HideImmediately())
                safely trackTimer.Stop
                safely trackTimer.Dispose

                safely (fun () -> if mouseHook <> IntPtr.Zero then WinUserApi.UnhookWindowsHookEx(mouseHook).ignore)
                safely mouseHookProcHandle.Free
                safely (fun () -> WinUserApi.UnhookWindowsHookEx(cbtHook).ignore)
                // Restore any menu window that is somehow still subclassed
                safely (fun () -> (!subclassed) |> Map.toList |> List.iter(fun (hwndMenu, _) -> removeSubclass hwndMenu))
                ShutdownTrace.write "menu mouse and CBT hook cleanup complete"
                safely cbtProcHandle.Free
                safely menuWndProcHandle.Free

        if id <> 0 then
            match handlers.Value.tryFind id with
            | Some(click) -> if not (DialogState.isSwitching()) then click()
            | None -> ()

    let showAnchoredWithLeftDismiss consumeDismissPress anchor hwnd pt scale items enableDarkMode =
        showPlaced menuAnchorPosition TrackPopupMenuFlags.TPM_VERTICAL id consumeDismissPress anchor hwnd pt scale items enableDarkMode

    /// A menu for a press on a bar: never over the bar, near the pointer.
    let showBesideBar horizontal (bar: Rect) hwnd (pt: Pt) scale items enableDarkMode =
        showPlaced (fun work target size -> barMenuPosition horizontal work target (Point(pt.x, pt.y)) size)
            (if horizontal then TrackPopupMenuFlags.TPM_VERTICAL else 0)
            // A bar can span displays; the menu belongs on the pointer's.
            (fun _ -> Rect(pt, Sz(1, 1))) (fun _ -> false) (Some bar) hwnd pt scale items enableDarkMode

    let showAnchored anchor hwnd pt scale items enableDarkMode =
        showAnchoredWithLeftDismiss (fun _ -> false) anchor hwnd pt scale items enableDarkMode

    let show hwnd pt scale items enableDarkMode =
        showAnchored None hwnd pt scale items enableDarkMode

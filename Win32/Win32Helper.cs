using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Windows.Forms;
using System.Drawing.Drawing2D;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Reflection;

namespace Bemo
{
    public class Win32Helper
    {
        public static int GetCurrentVersion()
        {
            return FileVersionInfo.GetVersionInfo(Assembly.GetExecutingAssembly().Location).FileBuildPart;
        }
        public static String FormatTitle(String title)
        {
            return String.Format("WindowTabs v{0} | {1}", GetCurrentVersion(), title);
        }
        public static void DisableVisualStyles(IntPtr handle)
        {
            UxThemeApi.SetWindowTheme(handle, " ", " ");
        }
        public static bool GetMinMaxAnimation()
        {   ANIMATIONINFO info = new ANIMATIONINFO();
            info.cbSize = (uint) Marshal.SizeOf(typeof(ANIMATIONINFO));
            WinUserApi.SystemParametersInfo(SystemParametersInfoParameters.SPI_GETANIMATION, 0, ref info, 0);
            return info.iMinAnimate != 0;
        }
        public static void SetMinMaxAnimation(bool enabled)
        {
            ANIMATIONINFO info = new ANIMATIONINFO();
            info.cbSize = (uint)Marshal.SizeOf(typeof(ANIMATIONINFO));
            info.iMinAnimate = enabled ? 1 : 0;
            WinUserApi.SystemParametersInfo(SystemParametersInfoParameters.SPI_SETANIMATION, 0, ref info, SPIF.SPIF_UPDATEINIFILE);
        }
        public static IntPtr IntPtrAnd(IntPtr i1, IntPtr i2)
        {
            IntPtr result = new IntPtr();
            if (IntPtr.Size == 4)
            {
                result = new IntPtr(i1.ToInt32() & i2.ToInt32());
            }
            else
            {
                result = new IntPtr(i1.ToInt64() & i2.ToInt64());
            }
            return result;
        }
        public static IntPtr IntPtrOr(IntPtr i1, IntPtr i2)
        {
            IntPtr result = new IntPtr();
            if (IntPtr.Size == 4)
            {
                result = new IntPtr(i1.ToInt32() | i2.ToInt32());
            }
            else
            {
                result = new IntPtr(i1.ToInt64() | i2.ToInt64());
            }
            return result;
        }
        public static IntPtr IntPtrNot(IntPtr i)
        {
            IntPtr result = new IntPtr();
            if (IntPtr.Size == 4)
            {
                result = new IntPtr(~i.ToInt32());
            }
            else
            {
                result = new IntPtr(~i.ToInt64());
            }
            return result;
        }
        public static IntPtr IntPtrFromBool(bool b)
        {
            return b ? new IntPtr(1) : IntPtr.Zero;
        }
        public static bool IntPtrToBool(IntPtr p)
        {
            return p == IntPtr.Zero ? false : true;
        }
        // PW_RENDERFULLCONTENT (Win 8.1+): capture the DWM-composed surface so
        // the image matches what is actually on screen (modern frame, GPU-
        // rendered content) instead of the legacy theme rendering.
        private const int PW_RENDERFULLCONTENT = 0x00000002;

        public static Bitmap PrintWindow(IntPtr hwnd)
        {
            RECT windowRect;
            WinUserApi.GetWindowRect(hwnd, out windowRect);
            IntPtr hdc = WinUserApi.GetWindowDC(hwnd);
            Bitmap bmp = new Bitmap(windowRect.Width, windowRect.Height, PixelFormat.Format32bppArgb);
            Graphics gfxBmp = Graphics.FromImage(bmp);
            gfxBmp.FillRectangle(new SolidBrush(Color.FromArgb(0,0,0,0)), new Rectangle(Point.Empty, bmp.Size));
            IntPtr hdcBitmap = gfxBmp.GetHdc();
            bool succeeded = WinUserApi.PrintWindow(hwnd, hdcBitmap, PW_RENDERFULLCONTENT);
            if (!succeeded)
            {
                // Fall back to the legacy rendering path
                succeeded = WinUserApi.PrintWindow(hwnd, hdcBitmap, 0);
            }
            gfxBmp.ReleaseHdc(hdcBitmap);
            if (!succeeded)
            {
                gfxBmp.FillRectangle(new SolidBrush(Color.Gray), new Rectangle(Point.Empty, bmp.Size));
            }
            IntPtr hRgn = WinGdiApi.CreateRectRgn(0, 0, 0, 0);
            WinUserApi.GetWindowRgn(hwnd, hRgn);
            Region region = Region.FromHrgn(hRgn);
            if (!region.IsEmpty(gfxBmp))
            {
                gfxBmp.ExcludeClip(region);
                gfxBmp.Clear(Color.FromArgb(0, 0, 0, 0));
            }
            region.Dispose();
            WinGdiApi.DeleteObject(hRgn);
            gfxBmp.Dispose();
            WinUserApi.ReleaseDC(hwnd, hdc);

            // The window rect of a DWM window includes the invisible resize
            // borders; the visible window is the extended frame bounds. Crop
            // them off so the preview has no transparent/stale margin.
            RECT frameRect;
            if (DwmApi.DwmGetWindowAttribute(hwnd, DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS, out frameRect, Marshal.SizeOf(typeof(RECT))) == 0)
            {
                int cropX = frameRect.Left - windowRect.Left;
                int cropY = frameRect.Top - windowRect.Top;
                if (cropX >= 0 && cropY >= 0 &&
                    frameRect.Width > 0 && frameRect.Height > 0 &&
                    cropX + frameRect.Width <= bmp.Width &&
                    cropY + frameRect.Height <= bmp.Height &&
                    (cropX > 0 || cropY > 0 || frameRect.Width < bmp.Width || frameRect.Height < bmp.Height))
                {
                    Bitmap cropped = bmp.Clone(new Rectangle(cropX, cropY, frameRect.Width, frameRect.Height), bmp.PixelFormat);
                    bmp.Dispose();
                    return cropped;
                }
            }
            return bmp;
        }
 
        public static void UpdateLayeredWindow(IntPtr hwnd, Point location, Bitmap bitmap, byte alpha)
        {
            try
            {
                BLENDFUNCTION blend = new BLENDFUNCTION();
                blend.BlendOp = AlphaChannelFlags.AC_SRC_OVER;
                blend.BlendFlags = 0;
                blend.AlphaFormat = AlphaChannelFlags.AC_SRC_ALPHA;
                blend.SourceConstantAlpha = alpha;
                POINT srcLocation = new POINT();
                POINT dstLocation = POINT.FromPoint(location);
                SIZE dstSize = SIZE.FromSize(bitmap.Size);
                IntPtr hdc = WinUserApi.GetWindowDC(hwnd);
                IntPtr bmpDc = WinGdiApi.CreateCompatibleDC(hdc);
                IntPtr hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
                IntPtr originalBitmap = WinGdiApi.SelectObject(bmpDc, hBitmap);
                WinUserApi.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dstLocation, ref dstSize, bmpDc, ref srcLocation, 0, ref blend, UpdateLayeredWindowFlags.ULW_ALPHA);
                WinGdiApi.SelectObject(bmpDc, originalBitmap);
                WinGdiApi.DeleteObject(hBitmap);
                WinGdiApi.DeleteDC(bmpDc);
                WinUserApi.ReleaseDC(hwnd, hdc);
            }
            catch
            {
            }
        }
        public static void UpdateLayeredWindow(IntPtr hwnd, Point location)
        {
            POINT dstLocation = POINT.FromPoint(location);
            WinUserApi.UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dstLocation, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero, 0);
        }
        // Send a message to another thread's window without risking an
        // unbounded block: a plain SendMessage waits until the target thread
        // processes the message, so a busy or deadlocked target freezes the
        // caller too (one half of the display-change freeze).
        private static IntPtr SendMessageSafe(IntPtr handle, int msg, IntPtr wParam, IntPtr lParam, int timeoutMs)
        {
            IntPtr result;
            if (WinUserApi.SendMessageTimeout(handle, msg, wParam, lParam,
                    SendMessageTimeoutFlags.SMTO_ABORTIFHUNG, timeoutMs, out result) == IntPtr.Zero)
            {
                return IntPtr.Zero;
            }
            return result;
        }
        public static IntPtr GetWindowIcon(IntPtr handle, int iconType)
        {
            IntPtr icon;
            icon = SendMessageSafe(handle, WindowMessages.WM_GETICON, (IntPtr)iconType, IntPtr.Zero, 500);
            if (icon == IntPtr.Zero)
            {
                if (iconType == IconTypeCodes.ICON_SMALL)
                {
                    icon = SendMessageSafe(handle, WindowMessages.WM_GETICON, (IntPtr)IconTypeCodes.ICON_SMALL2, IntPtr.Zero, 500);
                }
                icon = WinUserApi.GetClassLong(handle, iconType == IconTypeCodes.ICON_SMALL ? ClassLongFieldOffset.GCL_HICONSM : ClassLongFieldOffset.GCL_HICON);
            }
            return icon;
        }
        private static readonly int currentProcessId = System.Diagnostics.Process.GetCurrentProcess().Id;
        public static String GetWindowText(IntPtr handle)
        {
            // GetWindowText never hangs on another process's window (it reads
            // the cached title), but for a window of the CURRENT process it
            // dispatches WM_GETTEXT synchronously to the owning thread. When
            // that thread is itself blocked waiting on this one (e.g. a
            // tab-group thread inside a synchronous service call into the
            // main thread while the main thread enumerates windows), both
            // threads deadlock. Route own-process windows of OTHER threads
            // through SendMessageTimeout instead.
            if (GetWindowProcessId(handle) == currentProcessId && !IsUiThread(handle))
            {
                StringBuilder buffer = new StringBuilder(256);
                IntPtr result;
                WinUserApi.SendMessageTimeout(handle, WindowMessages.WM_GETTEXT, buffer.Capacity, buffer,
                    SendMessageTimeoutFlags.SMTO_ABORTIFHUNG, 500, out result);
                return buffer.ToString();
            }
            StringBuilder windowText = new StringBuilder(256);
            WinUserApi.GetWindowText(handle, windowText, windowText.Capacity);
            return windowText.ToString();
        }
        public static String GetClassName(IntPtr handle)
        {
            StringBuilder className = new StringBuilder(256);
            WinUserApi.GetClassName(handle, className, className.Capacity);
            return className.ToString();
        }
        public static bool IsUiThread(IntPtr handle)
        {
            return WinBaseApi.GetCurrentThreadId() == GetWindowThreadId(handle);
        }
        public static IntPtr GetTopLevelWindowFromPoint(Point pt)
        {
            IntPtr hwnd = WinUserApi.WindowFromPoint(POINT.FromPoint(pt));
            return WinUserApi.GetAncestor(hwnd, GetAncestorConstants.GA_ROOT);
        }
        public static int GetWindowThreadId(IntPtr hwnd)
        {
            int pid;
            return WinUserApi.GetWindowThreadProcessId(hwnd, out pid);
        }
        public static int GetWindowProcessId(IntPtr hwnd)
        {
            int pid;
            WinUserApi.GetWindowThreadProcessId(hwnd, out pid);
            return pid;
        }
        public static WINDOWPLACEMENT GetWindowPlacement(IntPtr hwnd)
        {
            WINDOWPLACEMENT wp = new WINDOWPLACEMENT();
            WinUserApi.GetWindowPlacement(hwnd, ref wp);
            return wp;
        }
        // For visible group followers only. ShowWindow/SetWindowPlacement with
        // SW_SHOWMAXIMIZED activate and raise; even SW_SHOWNOACTIVATE can raise.
        // Apply the new frame and final bounds together. A frame-only change at
        // the old size sends an intermediate WM_SIZE (e.g. SIZE_RESTORED with
        // maximized dimensions), which can leave application layout stale even
        // after a subsequent MoveWindow sends the correct size.
        public delegate void PlacementTiming(string stage, double milliseconds);
        public delegate bool PlacementCurrent();

        // A style with the top bit set (WS_POPUP) does not fit a checked
        // IntPtr -> int conversion in a 64-bit process.
        private static int WindowLongAsInt(IntPtr value)
        {
            return unchecked((int)value.ToInt64());
        }

        public static bool SetWindowMaximizedNoActivate(IntPtr hwnd, bool maximized, RECT bounds)
        {
            return SetWindowMaximizedNoActivate(hwnd, maximized, bounds, null, null);
        }

        public static bool SetWindowMaximizedNoActivate(IntPtr hwnd, bool maximized, RECT bounds,
            PlacementTiming timing, PlacementCurrent current)
        {
            if (!WinUserApi.IsWindow(hwnd) || WinUserApi.IsIconic(hwnd)) return false;
            if (current != null && !current()) return true;
            int style = WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE));
            int updated = maximized ? style | WindowsStyles.WS_MAXIMIZE : style & ~WindowsStyles.WS_MAXIMIZE;
            if (updated == style) return true;
#if DEBUG
            long started = Stopwatch.GetTimestamp();
#endif
            WinUserApi.SetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE, new IntPtr(updated));
#if DEBUG
            if (timing != null) timing("group.follower.style", (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
#endif
            // Once the style has changed, finish its frame/bounds together.
            // Per-window serialization applies a newer request afterward;
            // cancellation here would strand the new style at the old size.
            if (WinUserApi.IsIconic(hwnd)) return false;
            if (WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE)) != updated) return false;
#if DEBUG
            started = Stopwatch.GetTimestamp();
#endif
            bool result = WinUserApi.SetWindowPos(hwnd, IntPtr.Zero,
                bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                SetWindowPosFlags.SWP_NOACTIVATE | SetWindowPosFlags.SWP_NOZORDER |
                SetWindowPosFlags.SWP_NOOWNERZORDER | SetWindowPosFlags.SWP_FRAMECHANGED);
#if DEBUG
            if (timing != null) timing("group.follower.frameBounds", (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
#endif
            return result;
        }

        [DllImport("user32.dll", EntryPoint = "IsWindowArranged")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool NativeIsWindowArranged(IntPtr hwnd);

        private static volatile bool windowArrangedUnavailable;

        // -1 means unavailable, never evidence of a successful release.
        public static int WindowArrangedState(IntPtr hwnd)
        {
            if (windowArrangedUnavailable) return -1;
            try { return NativeIsWindowArranged(hwnd) ? 1 : 0; }
            catch (EntryPointNotFoundException) { windowArrangedUnavailable = true; return -1; }
            catch (DllNotFoundException) { windowArrangedUnavailable = true; return -1; }
        }

        // Inverse of RestoreWindowNoActivate's workspace-to-screen conversion.
        // All three rectangles must use the same caller DPI context.
        public static RECT ScreenBoundsToNormalPlacement(RECT bounds, RECT monitor, RECT work, bool toolWindow)
        {
            if (!toolWindow)
            {
                int dx = work.Left - monitor.Left;
                int dy = work.Top - monitor.Top;
                bounds.Left -= dx; bounds.Right -= dx;
                bounds.Top -= dy; bounds.Bottom -= dy;
            }
            return bounds;
        }

        private static bool SamePlacementRect(RECT a, RECT b)
        {
            return a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
        }

        // A topmost member already precedes a normal anchor: leave it in place.
        // Null means successful no-op; zero remains an explicit HWND_TOP request.
        public static IntPtr? LayerPreservingInsertAfter(IntPtr hwnd, IntPtr anchor)
        {
            if (anchor == IntPtr.Zero) return anchor; // HWND_TOP preserves the current layer.
            bool topmost = (WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_EXSTYLE)) &
                            WindowsExtendedStyles.WS_EX_TOPMOST) != 0;
            bool anchorTopmost = (WindowLongAsInt(WinUserApi.GetWindowLong(anchor, WindowLongFieldOffset.GWL_EXSTYLE)) &
                                  WindowsExtendedStyles.WS_EX_TOPMOST) != 0;
            if (topmost == anchorTopmost) return anchor;
            return topmost ? (IntPtr?)null : IntPtr.Zero;
        }

        // Only the external-snap path calls this. Preserve the accepted outer
        // rectangle, not a DWM-visible or WindowMargin-adjusted group rectangle.
        public static bool ReleaseWindowArrangement(IntPtr hwnd)
        {
            if (!WinUserApi.IsWindow(hwnd) || !WinUserApi.IsWindowVisible(hwnd) ||
                WinUserApi.IsIconic(hwnd) || WinUserApi.IsZoomed(hwnd) || WindowArrangedState(hwnd) != 1) return false;
            RECT bounds;
            if (!WinUserApi.GetWindowRect(hwnd, out bounds) || bounds.Width <= 0 || bounds.Height <= 0) return false;
            WINDOWPLACEMENT placement = WINDOWPLACEMENT.NewWindowPlacement();
            if (WinUserApi.GetWindowPlacement(hwnd, ref placement) == 0) return false;
            MONITORINFO info = GetMonitorInfo(WinUserApi.MonitorFromWindow(hwnd, MonitorFlags.MONITOR_DEFAULTTONEAREST));
            if (info.rcMonitor.Width <= 0 || info.rcMonitor.Height <= 0 ||
                bounds.Right <= info.rcMonitor.Left || bounds.Left >= info.rcMonitor.Right ||
                bounds.Bottom <= info.rcMonitor.Top || bounds.Top >= info.rcMonitor.Bottom) return false;
            bool toolWindow = (WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_EXSTYLE)) &
                               WindowsExtendedStyles.WS_EX_TOOLWINDOW) != 0;
            RECT normal = ScreenBoundsToNormalPlacement(bounds, info.rcMonitor, info.rcWork, toolWindow);
            placement.rcNormalPosition = normal;
            placement.showCmd = ShowWindowCommands.SW_SHOWNOACTIVATE;
            placement.flags = 0;
            // SHOWNOACTIVATE preserves focus but can raise a background member.
            // Retain its predecessor without activating any window.
            IntPtr predecessor = WinUserApi.GetWindow(hwnd, 3); // GW_HWNDPREV
            if (WinUserApi.IsIconic(hwnd) || WinUserApi.IsZoomed(hwnd) || !WinUserApi.IsWindowVisible(hwnd)) return false;
            RECT latest;
            if (!WinUserApi.GetWindowRect(hwnd, out latest) || !SamePlacementRect(bounds, latest)) return false;
            bool placed = WinUserApi.SetWindowPlacement(hwnd, ref placement);
            if (WinUserApi.IsWindow(hwnd) && (predecessor == IntPtr.Zero || WinUserApi.IsWindow(predecessor)) &&
                WinUserApi.GetWindow(hwnd, 3) != predecessor)
            {
                IntPtr? anchor = LayerPreservingInsertAfter(hwnd, predecessor);
                if (anchor.HasValue)
                    WinUserApi.SetWindowPos(hwnd, anchor.Value, 0, 0, 0, 0,
                        SetWindowPosFlags.SWP_NOMOVE | SetWindowPosFlags.SWP_NOSIZE |
                        SetWindowPosFlags.SWP_NOACTIVATE | SetWindowPosFlags.SWP_NOOWNERZORDER);
            }
            RECT actual;
            WINDOWPLACEMENT saved = WINDOWPLACEMENT.NewWindowPlacement();
            return placed && WindowArrangedState(hwnd) == 0 &&
                !WinUserApi.IsIconic(hwnd) && !WinUserApi.IsZoomed(hwnd) &&
                WinUserApi.GetWindowRect(hwnd, out actual) && SamePlacementRect(bounds, actual) &&
                WinUserApi.GetWindowPlacement(hwnd, ref saved) != 0 && SamePlacementRect(normal, saved.rcNormalPosition);
        }

        // Restore a maximized follower before parking it. Use its saved normal
        // bounds so this path also avoids a restored frame at maximized size.
        public static bool RestoreWindowNoActivate(IntPtr hwnd)
        {
            WINDOWPLACEMENT placement = WINDOWPLACEMENT.NewWindowPlacement();
            if (WinUserApi.GetWindowPlacement(hwnd, ref placement) == 0) return false;
            RECT bounds = placement.rcNormalPosition;
            // Normal placement uses workspace coordinates except for tool windows;
            // SetWindowPos always takes screen coordinates for top-level windows.
            if ((WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_EXSTYLE)) &
                 WindowsExtendedStyles.WS_EX_TOOLWINDOW) == 0)
            {
                IntPtr monitor = WinUserApi.MonitorFromWindow(hwnd, MonitorFlags.MONITOR_DEFAULTTONEAREST);
                MONITORINFO info = GetMonitorInfo(monitor);
                int dx = info.rcWork.Left - info.rcMonitor.Left;
                int dy = info.rcWork.Top - info.rcMonitor.Top;
                bounds.Left += dx; bounds.Right += dx;
                bounds.Top += dy; bounds.Bottom += dy;
            }
            return SetWindowMaximizedNoActivate(hwnd, false, bounds);
        }

        // Establish restore bookkeeping without ShowWindow/SetWindowPlacement:
        // those APIs can raise a background member even without activation.
        // The intermediate normal size must not be painted. On failure, restore
        // only the original style; do not publish a new maximized rectangle.
        public static bool SetMaximizedPlacementNoActivate(IntPtr hwnd, RECT normal, RECT maximized)
        {
            if (!WinUserApi.IsWindow(hwnd) || WinUserApi.IsIconic(hwnd)) return false;
            int style = WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE));
            int restored = style & ~(WindowsStyles.WS_MINIMIZE | WindowsStyles.WS_MAXIMIZE);
            var flags = SetWindowPosFlags.SWP_NOACTIVATE | SetWindowPosFlags.SWP_NOZORDER |
                        SetWindowPosFlags.SWP_NOOWNERZORDER | SetWindowPosFlags.SWP_FRAMECHANGED;
            bool normalWritten = false;
            bool maximizedWritten = false;
            try
            {
                WinUserApi.SetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE, new IntPtr(restored));
                if (WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE)) == restored)
                    normalWritten = WinUserApi.SetWindowPos(hwnd, IntPtr.Zero, normal.Left, normal.Top,
                        normal.Width, normal.Height, flags | SetWindowPosFlags.SWP_NOREDRAW);
            }
            finally
            {
                int finalStyle = normalWritten ? restored | WindowsStyles.WS_MAXIMIZE : style;
                WinUserApi.SetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE, new IntPtr(finalStyle));
                if (normalWritten &&
                    WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE)) == finalStyle)
                    maximizedWritten = WinUserApi.SetWindowPos(hwnd, IntPtr.Zero, maximized.Left, maximized.Top,
                        maximized.Width, maximized.Height, flags);
            }
            return normalWritten && maximizedWritten && WinUserApi.IsZoomed(hwnd);
        }

        // Workspace rectangles use the caller's DPI-unaware workspace coordinates.
        // Change styles and bounds without showing, activating or raising the window.
        public static bool PlaceWorkspaceWindowNoActivate(IntPtr hwnd, RECT normal, bool maximized)
        {
            if (!WinUserApi.IsWindow(hwnd)) return false;
            IntPtr monitor = WinUserApi.MonitorFromRect(ref normal, MonitorFlags.MONITOR_DEFAULTTONEAREST);
            MONITORINFO info = GetMonitorInfo(monitor);
            int extended = WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_EXSTYLE));
            if ((extended & WindowsExtendedStyles.WS_EX_TOOLWINDOW) == 0)
            {
                int dx = info.rcWork.Left - info.rcMonitor.Left;
                int dy = info.rcWork.Top - info.rcMonitor.Top;
                normal.Left += dx; normal.Right += dx;
                normal.Top += dy; normal.Bottom += dy;
            }
            int style = WindowLongAsInt(WinUserApi.GetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE));
            int restored = style & ~(WindowsStyles.WS_MINIMIZE | WindowsStyles.WS_MAXIMIZE);
            if (restored != style)
                WinUserApi.SetWindowLong(hwnd, WindowLongFieldOffset.GWL_STYLE, new IntPtr(restored));
            var flags = SetWindowPosFlags.SWP_NOACTIVATE | SetWindowPosFlags.SWP_NOZORDER |
                        SetWindowPosFlags.SWP_NOOWNERZORDER | SetWindowPosFlags.SWP_FRAMECHANGED;
            // Establish the normal rectangle before maximizing, so a later manual
            // restore has the saved bounds as well as the saved maximized state.
            bool result = WinUserApi.SetWindowPos(hwnd, IntPtr.Zero, normal.Left, normal.Top,
                normal.Width, normal.Height, flags);
            if (!maximized || !result) return result;
            RECT bounds = info.rcWork;
            if ((style & WindowsStyles.WS_THICKFRAME) != 0)
            {
                int x = WinUserApi.GetSystemMetrics(SystemMetrics.SM_CXFRAME) + WinUserApi.GetSystemMetrics(SystemMetrics.SM_CXPADDEDBORDER);
                int y = WinUserApi.GetSystemMetrics(SystemMetrics.SM_CYFRAME) + WinUserApi.GetSystemMetrics(SystemMetrics.SM_CXPADDEDBORDER);
                bounds.Left -= x; bounds.Right += x;
                bounds.Top -= y; bounds.Bottom += y;
            }
            if (!SetWindowMaximizedNoActivate(hwnd, true, bounds)) return false;
            return WinUserApi.SetWindowPos(hwnd, IntPtr.Zero, bounds.Left, bounds.Top,
                bounds.Width, bounds.Height, flags);
        }

        public static Rectangle GetWindowRectangle(IntPtr hwnd)
        {
            RECT rect;
            WinUserApi.GetWindowRect(hwnd, out rect);
            return rect.ToRectangle();
        }
        public static Rectangle GetRgnBox(IntPtr hRegion)
        {
            RECT rect;
            WinGdiApi.GetRgnBox(hRegion, out rect);
            return rect.ToRectangle();
        }
        public static unsafe RECT[] RectsFromRegion(IntPtr hRgn)
        {
            RECT[] rects = new RECT[0];

            // First we call GetRegionData() with a null buffer.
            // The return from this call should be the size of buffer
            // we need to allocate in order to receive the data. 
            int dataSize = WinGdiApi.GetRegionData(hRgn, 0, IntPtr.Zero);

            if(dataSize != 0)
            {
                IntPtr bytes = IntPtr.Zero;

                // Allocate as much space as the GetRegionData call 
                // said was needed
                bytes = Marshal.AllocCoTaskMem(dataSize);

                // Now, make the call again to actually get the data
                int retValue = WinGdiApi.GetRegionData(hRgn, dataSize, bytes);

                // From here on out, we have the data in a buffer, and we 
                // just need to convert it into a form that is more useful
                // Since pointers are used, this whole routine is 'unsafe'
                // It's a small sacrifice to make in order to get this to work.
                // [RBS] Added missing second pointer identifier
                RGNDATAHEADER* header = (RGNDATAHEADER*)bytes;

                if (header->iType == 1)
                {
                    rects = new RECT[header->nCount];

                    // The rectangle data follows the header, so we offset the specified
                    // header size and start reading rectangles.
                    int rectOffset = header->dwSize;
                    for (int i = 0; i < header->nCount; i++)
                    {
                        // simple assignment from the buffer to our array of rectangles
                        // will give us what we want.
                        rects[i] = *((RECT*)((byte*)bytes + rectOffset + (Marshal.SizeOf(typeof(RECT)) * i)));
                    }
                }

            }

            // Return the rectangles
            return rects;
        }
        public static void SetWindowRectangle(IntPtr hwnd, Rectangle rect)
        {
            WinUserApi.MoveWindow(hwnd, rect.X, rect.Y, rect.Width, rect.Height, true);
        }
        public static void SetOwner(IntPtr hwnd, IntPtr hwndOwner)
        {
            WinUserApi.SetWindowLong(hwnd, WindowLongFieldOffset.GWL_HWNDPARENT, hwndOwner);
        }
        public static bool IsKeyPressed(int vkCode)
        {
            if (WinUserApi.GetSystemMetrics(SystemMetrics.SM_SWAPBUTTON) != 0)
            {
                if (vkCode == VirtualKeyCodes.VK_LBUTTON)
                {
                    vkCode = VirtualKeyCodes.VK_RBUTTON;
                }
                else if (vkCode == VirtualKeyCodes.VK_RBUTTON)
                {
                    vkCode = VirtualKeyCodes.VK_LBUTTON;
                }
            }
            return (WinUserApi.GetAsyncKeyState(vkCode) & 0x8000) != 0;
        }
        public static POINT ClientToScreen(IntPtr hwnd, POINT pt)
        {
            WinUserApi.ClientToScreen(hwnd, ref pt);
            return pt;
        }
        public static POINT ScreenToClient(IntPtr hwnd, POINT pt)
        {
            WinUserApi.ScreenToClient(hwnd, ref pt);
            return pt;
        }
        public static Point WorkspaceToScreen(Point pt)
        {
            Screen screen = Screen.FromPoint(pt);
            Point workspaceOffset = new Point();
            workspaceOffset.X = screen.WorkingArea.X - screen.Bounds.X;
            workspaceOffset.Y = screen.WorkingArea.Y - screen.Bounds.Y;
            pt.X += workspaceOffset.X;
            pt.Y += workspaceOffset.Y;
            return pt;
        }
        public static Point ScreenToWorkspace(Point pt)
        {
            Screen screen = Screen.FromPoint(pt);
            Point workspaceOffset = new Point();
            workspaceOffset.X = screen.WorkingArea.X - screen.Bounds.X;
            workspaceOffset.Y = screen.WorkingArea.Y - screen.Bounds.Y;
            pt.X -= workspaceOffset.X;
            pt.Y -= workspaceOffset.Y;
            return pt;
        }
        public static bool IsClass(IntPtr hwnd, String className)
        {
            StringBuilder sb = new StringBuilder(256);
            WinUserApi.GetClassName(hwnd, sb, sb.Capacity);
            return sb.ToString() == className;
        }
        public static Bitmap ScaleImage(Bitmap bmp, double xScale, double yScale)
        {
            Bitmap bmpScaled = new Bitmap((int)((double)bmp.Width / xScale), (int)((double)bmp.Height / yScale), PixelFormat.Format32bppArgb);
            Graphics graphics = Graphics.FromImage(bmpScaled);
            graphics.SmoothingMode = SmoothingMode.HighQuality;
            graphics.CompositingQuality = CompositingQuality.HighQuality;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(bmp, new Rectangle(Point.Empty, bmpScaled.Size));
            graphics.Dispose();
            return bmpScaled;
        }
        public static POINT GetCursorLocation()
        {
            POINT pt;
            WinUserApi.GetCursorPos(out pt);
            return pt;
        }
        public static POINT GetCursorLocation2()
        {
            POINT pt;
            WinUserApi.GetCursorPos(out pt);
            return pt;
        }

        delegate bool IsWow64ProcessDelegate(IntPtr hProcess, out bool isWow64Process);
        public static bool IsWow64()
        {
            bool isWow64 = false;
            IntPtr functionPtr = WinBaseApi.GetProcAddress(WinBaseApi.GetModuleHandle("kernel32"), "IsWow64Process");
            if (functionPtr != IntPtr.Zero)
            {
                IsWow64ProcessDelegate del = (IsWow64ProcessDelegate)Marshal.GetDelegateForFunctionPointer(functionPtr, typeof(IsWow64ProcessDelegate));
                del(WinBaseApi.GetCurrentProcess(), out isWow64);
            }
            return isWow64;
        }
        public static GUITHREADINFO GetGUIThreadInfo(int tid)
        {
            GUITHREADINFO info = new GUITHREADINFO();
            info.cbSize = Marshal.SizeOf(info);
            WinUserApi.GetGUIThreadInfo(tid, out info);
            return info;
        }
        public static IntPtr[] GetWindowsInZOrder()
        {
            GetWindowsInZOrderCommand cmd = new GetWindowsInZOrderCommand();
            return cmd.Execute();
        }
        private class GetWindowsInZOrderCommand
        {
            public IntPtr[] Execute()
            {
                WinUserApi.EnumWindows(new WNDENUMPROC(GetWindowsInZOrderProc), IntPtr.Zero);
                return Hwnds.ToArray();
            }
            bool GetWindowsInZOrderProc(IntPtr hwnd, IntPtr lParam)
            {
                Hwnds.Add(hwnd);
                return true;
            }
            List<IntPtr> Hwnds = new List<IntPtr>();
        }
        public static MONITORINFO GetMonitorInfo(IntPtr hMonitor)
        {
            MONITORINFO info = new MONITORINFO();
            info.cbSize = Marshal.SizeOf(info);
            WinUserApi.GetMonitorInfo(hMonitor, ref info);
            return info;
        }
        private class GetMonitorHandlesHelper
        {
            public IntPtr[] Execute()
            {
                WinUserApi.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, new MONITORENUMPROC(MonitorEnumProc), IntPtr.Zero);
                return Monitors.ToArray();
            }
            bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData)
            {
                Monitors.Add(hMonitor);
                return true;
            }
            List<IntPtr> Monitors = new List<IntPtr>();
        }
        public static IntPtr[] GetMonitorHandles()
        {
            GetMonitorHandlesHelper cmd = new GetMonitorHandlesHelper();
            return cmd.Execute();
        }
        public static string GetWindowAppId(IntPtr hwnd)
        {
            IPropertyStore propStore = InternalGetWindowPropertyStore(hwnd);

            PropVariant pv;
            propStore.GetValue(ref PropertyKey.PKEY_AppUserModel_ID, out pv);

            var appId = pv.GetValue();
            
            Marshal.ReleaseComObject(propStore);

            return appId;
        }
        public static void SetWindowAppId(IntPtr hwnd, string appId)
        {
            IPropertyStore propStore = InternalGetWindowPropertyStore(hwnd);

            PropVariant pv = new PropVariant();
            pv.SetValue(appId);
            propStore.SetValue(ref PropertyKey.PKEY_AppUserModel_ID, ref pv);

            Marshal.ReleaseComObject(propStore);
        }
        public static void ClearWindowAppId(IntPtr hwnd)
        {
            IPropertyStore propStore = InternalGetWindowPropertyStore(hwnd);

            PropVariant pv = new PropVariant();
            pv.Clear();
            propStore.SetValue(ref PropertyKey.PKEY_AppUserModel_ID, ref pv);

            Marshal.ReleaseComObject(propStore);
        }
        private static IPropertyStore InternalGetWindowPropertyStore(IntPtr hwnd)
        {
            Guid guid = new Guid(ShellApi.IID_IPropertyStore);
            IPropertyStore propStore;
            int rc = ShellApi.SHGetPropertyStoreForWindow(
                hwnd,
                ref guid,
                out propStore);
            if (rc != 0)
                throw Marshal.GetExceptionForHR(rc);
            return propStore;
        }
        public static IntPtr GetFileIcon(string fName)
        {
            IntPtr hImgSmall; //the handle to the system image list
            SHFILEINFO shinfo = new SHFILEINFO();
            hImgSmall = ShellApi.SHGetFileInfo(fName, 0, ref shinfo, (uint)Marshal.SizeOf(shinfo), ShellApi.SHGFI_ICON | ShellApi.SHGFI_SMALLICON);
            return shinfo.hIcon;
        }
        public static void FlashWindow(IntPtr hwnd, uint flags, int count)
        {
            FLASHWINFO fInfo = new FLASHWINFO();

            fInfo.cbSize = Convert.ToUInt32(Marshal.SizeOf(fInfo));
            fInfo.hwnd = hwnd;
            fInfo.dwFlags = flags;
            fInfo.uCount = (uint) count;
            fInfo.dwTimeout = 0;
            WinUserApi.FlashWindowEx(ref fInfo);
        }
    }
    public static class ResourceExtractor
    {
        public static void ExtractResourceToFile(string resourceName, string filename)
        {
            if (!System.IO.File.Exists(filename))
                using (System.IO.Stream s = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                using (System.IO.FileStream fs = new System.IO.FileStream(filename, System.IO.FileMode.Create))
                {
                    byte[] b = new byte[s.Length];
                    s.Read(b, 0, b.Length);
                    fs.Write(b, 0, b.Length);
                }
        }
    }
    /// <summary>
    /// This class adds on to the functionality provided in System.Windows.Forms.ToolStrip.
    /// </summary>
    public class ToolStripEx
        : ToolStrip
    {
        private bool clickThrough = false;

        /// <summary>
        /// Gets or sets whether the ToolStripEx honors item clicks when its containing form does
        /// not have input focus.
        /// </summary>
        /// <remarks>
        /// Default value is false, which is the same behavior provided by the base ToolStrip class.
        /// </remarks>
        public bool ClickThrough
        {
            get
            {
                return this.clickThrough;
            }

            set
            {
                this.clickThrough = value;
            }
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);

            if (this.clickThrough &&
                m.Msg == NativeConstants.WM_MOUSEACTIVATE &&
                m.Result == (IntPtr)NativeConstants.MA_ACTIVATEANDEAT)
            {
                m.Result = (IntPtr)NativeConstants.MA_ACTIVATE;
            }
        }
    }

    internal sealed class NativeConstants
    {
        private NativeConstants()
        {
        }

        internal const uint WM_MOUSEACTIVATE = 0x21;
        internal const uint MA_ACTIVATE = 1;
        internal const uint MA_ACTIVATEANDEAT = 2;
        internal const uint MA_NOACTIVATE = 3;
        internal const uint MA_NOACTIVATEANDEAT = 4;
    }
}

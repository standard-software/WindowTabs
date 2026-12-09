using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Bemo
{
    // Only the common prefix through GetViewForHwnd is used. Keep every slot,
    // including unused methods. The returned view stays an opaque COM pointer:
    // passing it to PinView does not require a version-specific IApplicationView IID.
    // Sources: MScholtes/VirtualDesktop (VirtualDesktop11-24H2.cs) and
    // MScholtes/PSVirtualDesktop (VirtualDesktop.ps1).
    [ComImport, Guid("1841C6D7-4F9D-42C0-AF41-8747538F10E5")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISettingsViewsModern
    {
        [PreserveSig] int GetViews(out IntPtr views);
        [PreserveSig] int GetViewsByZOrder(out IntPtr views);
        [PreserveSig] int GetViewsByAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr views);
        [PreserveSig] int GetViewForHwnd(IntPtr hwnd, out IntPtr view);
    }

    // Windows 10 1607/1803 and Server 2016 use this older collection IID.
    [ComImport, Guid("2C08ADF0-A386-4B35-9250-0FE183476FCC")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISettingsViewsLegacy
    {
        [PreserveSig] int GetViews(out IntPtr views);
        [PreserveSig] int GetViewsByZOrder(out IntPtr views);
        [PreserveSig] int GetViewsByAppUserModelId([MarshalAs(UnmanagedType.LPWStr)] string id, out IntPtr views);
        [PreserveSig] int GetViewForHwnd(IntPtr hwnd, out IntPtr view);
    }

    [ComImport, Guid("4CE81583-1E4C-4632-A621-07A53543148F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISettingsPinnedApps
    {
        [PreserveSig] int IsAppIdPinned([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.Bool)] out bool pinned);
        [PreserveSig] int PinAppId([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int UnpinAppId([MarshalAs(UnmanagedType.LPWStr)] string id);
        [PreserveSig] int IsViewPinned(IntPtr view, [MarshalAs(UnmanagedType.Bool)] out bool pinned);
        [PreserveSig] int PinView(IntPtr view);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISettingsShellServices
    {
        [PreserveSig] int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object value);
    }

    // Pins this form and its owned dialogs, never the application as a whole.
    // No desktop-switch observation, window movement, or unpinning is involved.
    public sealed class SettingsDesktopPin : IDisposable
    {
        private readonly Form form;
        private readonly Action<string> trace;
        private readonly WINEVENTPROC callback;
        private IntPtr hook;
        private GCHandle callbackRoot;
        private volatile bool disposed;
        private bool queued;
        private volatile int generation;

        // Shared across form lifetimes: even a stuck, disposed form cannot
        // cause more shell workers to accumulate when settings is reopened.
        private static readonly object workerGate = new object();
        private static bool workerRunning;
        private static PinRequest pending;

        private sealed class PinRequest
        {
            internal SettingsDesktopPin Owner;
            internal IntPtr Root;
            internal IntPtr[] Windows;
            internal int Generation;

            internal bool IsCurrent
            {
                get { return !Owner.disposed && Generation == Owner.generation; }
            }
        }

        public SettingsDesktopPin(Form form, Action<string> trace)
        {
            this.form = form;
            this.trace = trace;
            callback = OnWindowShown;
            form.VisibleChanged += OnVisibleChanged;
            form.HandleDestroyed += OnHandleDestroyed;
            form.Disposed += OnDisposed;
        }

        private void Log(string message)
        {
#if DEBUG
            trace("settings desktop pin " + message);
#endif
        }

        private void StartHook()
        {
            if (hook != IntPtr.Zero) return;
            int pid;
            int tid = WinUserApi.GetWindowThreadProcessId(form.Handle, out pid);
            callbackRoot = GCHandle.Alloc(callback);
            // EVENT_OBJECT_SHOW, own process/thread, WINEVENT_OUTOFCONTEXT.
            // Native modal loops dispatch these events as well.
            hook = WinUserApi.SetWinEventHook(0x8002, 0x8002, IntPtr.Zero, callback, pid, tid, 0);
            if (hook == IntPtr.Zero)
            {
                callbackRoot.Free();
                Log("show hook unavailable");
            }
        }

        private void StopHook()
        {
            generation++;
            lock (workerGate)
            {
                if (pending != null && pending.Owner == this) pending = null;
            }
            queued = false;
            if (hook == IntPtr.Zero) return;
            if (WinUserApi.UnhookWinEvent(hook))
            {
                hook = IntPtr.Zero;
                callbackRoot.Free();
            }
            else
            {
                // Keep the callback rooted if native code still owns it. A later
                // hide/dispose retries cleanup; never install a duplicate hook.
                Log("show hook cleanup failed");
            }
        }

        private void OnVisibleChanged(object sender, EventArgs args)
        {
            if (disposed) return;
            if (!form.Visible) { StopHook(); return; }
            try
            {
                StartHook();
                PinWindows();
                // The shell may not have registered a just-shown view yet.
                // One queued retry only; there is no polling or movement fallback.
                QueuePin();
            }
            catch (Exception ex) { LogFailure("show", ex); }
        }

        private void OnWindowShown(IntPtr eventHook, int number, IntPtr hwnd,
            IntPtr objectId, IntPtr childId, int threadId, int eventTime)
        {
            try
            {
                if (disposed || !form.Visible || objectId != IntPtr.Zero || childId != IntPtr.Zero) return;
                foreach (IntPtr owned in VirtualDesktopHelper.GetOwnedDialogWindows(form.Handle))
                    if (hwnd == owned) { QueuePin(); break; }
            }
            catch (Exception ex) { LogFailure("show event", ex); }
        }

        private void QueuePin()
        {
            if (queued || disposed || !form.IsHandleCreated || !form.Visible) return;
            queued = true;
            int stamp = generation;
            try
            {
                form.BeginInvoke((MethodInvoker)delegate
                {
                    if (stamp != generation) return;
                    queued = false;
                    try { if (!disposed && form.Visible) PinWindows(); }
                    catch (Exception ex) { LogFailure("queue", ex); }
                });
            }
            catch (Exception ex) { queued = false; LogFailure("queue", ex); }
        }

        private static object Query(ISettingsShellServices shell, Guid service, Guid iid)
        {
            object result;
            int hr = shell.QueryService(ref service, ref iid, out result);
            if (hr < 0)
            {
                Release(result);
                Marshal.ThrowExceptionForHR(hr);
            }
            if (result == null) throw new COMException("Shell service unavailable.");
            return result;
        }

        private static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
        }

        // UI thread only. The worker uses handles, never Control members.
        private void PinWindows()
        {
            if (disposed || !form.Visible || !form.IsHandleCreated) return;
            IntPtr root = form.Handle;
            PinRequest request = new PinRequest {
                Owner = this, Root = root,
                Windows = VirtualDesktopHelper.GetOwnedDialogWindows(root),
                Generation = generation
            };
            lock (workerGate)
            {
                if (workerRunning) { pending = request; return; }
                StartWorker(request);
            }
        }

        // Called only under workerGate; retain pending if starting fails.
        private static void StartWorker(PinRequest request)
        {
            Thread worker = new Thread(delegate() { Work(request); });
            worker.IsBackground = true;
            worker.Name = "WindowTabs settings desktop pin";
            worker.SetApartmentState(ApartmentState.STA);
            workerRunning = true;
            try { worker.Start(); }
            catch
            {
                workerRunning = false;
                throw;
            }
            pending = null;
        }

        private static void Work(PinRequest request)
        {
            bool released = false;
            try
            {
                while (true)
                {
                    // Never hold the gate across COM, logging, or the debug delay.
                    try
                    {
                        if (request.IsCurrent) request.Owner.PinWindows(request);
                    }
                    catch (Exception ex) { request.Owner.LogFailure("worker", ex); }
                    lock (workerGate)
                    {
                        if (pending == null)
                        {
                            workerRunning = false;
                            released = true;
                            return;
                        }
                        request = pending;
                        pending = null;
                    }
                }
            }
            // A failing trace callback must not become an unhandled worker exception.
            catch (Exception) { }
            finally
            {
                try
                {
                    lock (workerGate)
                    {
                        // Normal exit already released ownership atomically; a new
                        // worker may have started since then and must not be cleared.
                        if (!released)
                        {
                            workerRunning = false;
                            if (pending != null) StartWorker(pending);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Start failure leaves pending available for the next UI request.
                    try { request.Owner.LogFailure("worker", ex); }
                    catch (Exception) { }
                }
            }
        }

        // Handles may have closed or been reused while the shell was blocked.
        // Recheck native ownership without touching the Form on this thread.
        private static bool IsTarget(PinRequest request, IntPtr hwnd)
        {
            if (hwnd == request.Root) return true;
            if (!WinUserApi.IsWindowVisible(hwnd)) return false;
            System.Collections.Generic.List<IntPtr> seen = new System.Collections.Generic.List<IntPtr>();
            IntPtr owner = WinUserApi.GetWindow(hwnd, 4); // GW_OWNER
            while (owner != IntPtr.Zero && !seen.Contains(owner))
            {
                if (owner == request.Root) return true;
                seen.Add(owner);
                owner = WinUserApi.GetWindow(owner, 4);
            }
            return false;
        }

        // Worker STA only, including interface conversion and all releases.
        private void PinWindows(PinRequest request)
        {
            object shellObject = null;
            object views = null;
            object pinsObject = null;
            try
            {
#if DEBUG
                int blockMs;
                if (Int32.TryParse(Environment.GetEnvironmentVariable("WINDOWTABS_DEBUG_SETTINGS_PIN_BLOCK_MS"), out blockMs) && blockMs > 0)
                    Thread.Sleep(blockMs);
#endif
                if (!request.IsCurrent) return;
                shellObject = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("C2F03A33-21F5-47FA-B4BB-156362A2F239")));
                ISettingsShellServices shell = (ISettingsShellServices)shellObject;
                // Modern first: Windows 10 1809+, Windows 11 including 26200.
                // QueryService negotiates support rather than trusting a build label.
                Guid collectionId = typeof(ISettingsViewsModern).GUID;
                try { views = Query(shell, collectionId, collectionId); }
                catch (COMException)
                {
                    collectionId = typeof(ISettingsViewsLegacy).GUID;
                    views = Query(shell, collectionId, collectionId);
                }
                pinsObject = Query(shell, new Guid("B5A399E7-1C87-46B8-88E9-FC5747B171BD"), typeof(ISettingsPinnedApps).GUID);
                ISettingsPinnedApps pins = (ISettingsPinnedApps)pinsObject;
                Log("interfaces ready collection=" + collectionId.ToString());
                foreach (IntPtr hwnd in request.Windows)
                {
                    if (!request.IsCurrent) break;
                    int pid;
                    WinUserApi.GetWindowThreadProcessId(hwnd, out pid);
                    using (System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess())
                        if (pid != process.Id) continue;
                    if (!IsTarget(request, hwnd)) continue;
                    IntPtr view = IntPtr.Zero;
                    string kind = hwnd == request.Root ? "root" : "owned";
                    try
                    {
                        int hr = views is ISettingsViewsModern
                            ? ((ISettingsViewsModern)views).GetViewForHwnd(hwnd, out view)
                            : ((ISettingsViewsLegacy)views).GetViewForHwnd(hwnd, out view);
                        Marshal.ThrowExceptionForHR(hr);
                        if (view == IntPtr.Zero) throw new COMException("Window view unavailable.");
                        bool pinned;
                        Marshal.ThrowExceptionForHR(pins.IsViewPinned(view, out pinned));
                        if (pinned) { Log(kind + " already pinned"); continue; }
                        WinUserApi.GetWindowThreadProcessId(hwnd, out pid);
                        using (System.Diagnostics.Process process = System.Diagnostics.Process.GetCurrentProcess())
                            if (pid != process.Id) continue;
                        if (!IsTarget(request, hwnd) || !request.IsCurrent) continue;
                        // The window can still change between these checks and the COM call.
                        Marshal.ThrowExceptionForHR(pins.PinView(view));
                        Marshal.ThrowExceptionForHR(pins.IsViewPinned(view, out pinned));
                        Log(kind + (pinned ? " pinned" : " pin not confirmed"));
                    }
                    catch (Exception ex) { LogFailure(kind, ex); }
                    finally { if (view != IntPtr.Zero) Marshal.Release(view); }
                }
            }
            catch (Exception ex) { LogFailure("interfaces", ex); }
            finally
            {
                try { Release(pinsObject); }
                finally
                {
                    try { Release(views); }
                    finally { Release(shellObject); }
                }
            }
        }

        private void LogFailure(string stage, Exception ex)
        {
            Log(stage + " failed hr=0x" + Marshal.GetHRForException(ex).ToString("X8"));
        }

        private void OnHandleDestroyed(object sender, EventArgs args) { StopHook(); }
        private void OnDisposed(object sender, EventArgs args) { Dispose(); }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            StopHook();
            form.VisibleChanged -= OnVisibleChanged;
            form.HandleDestroyed -= OnHandleDestroyed;
            form.Disposed -= OnDisposed;
            // Hiding a cached window must not unpin it. PinWindows checks it
            // again on every Show, including after Explorer has restarted.
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace TVKKApp
{
    internal sealed class TrayAppInfo
    {
        public string id { get; set; }
        public string hWnd { get; set; }
        public uint uId { get; set; }
        public uint pid { get; set; }
        public string title { get; set; }
        public string processName { get; set; }
        public string icon { get; set; }
    }

    /// <summary>
    /// Minimal invisible Win32 Shell_TrayWnd host active only in Windows Shell / Console Mode
    /// (when explorer.exe is not running). Responds to Shell_NotifyIcon (WM_COPYDATA dwData=1)
    /// so background apps can minimize/close to the system tray cleanly and be inspected/restored
    /// from the WindowsTV Tray UI.
    /// </summary>
    internal sealed class ShellTrayHost : IDisposable
    {
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WS_EX_NOACTIVATE = 0x08000000;
        private const int WM_DESTROY = 0x0002;
        private const int WM_CLOSE = 0x0010;
        private const int WM_COPYDATA = 0x004A;
        private const int WM_CONTEXTMENU = 0x007B;
        private const int WM_LBUTTONDOWN = 0x0201;
        private const int WM_LBUTTONUP = 0x0202;
        private const int WM_LBUTTONDBLCLK = 0x0203;
        private const int WM_RBUTTONDOWN = 0x0204;
        private const int WM_RBUTTONUP = 0x0205;
        private const int NIN_SELECT = 0x0400;
        private const int SW_RESTORE = 9;
        private const int SW_SHOW = 5;

        private const uint NIM_ADD = 0;
        private const uint NIM_MODIFY = 1;
        private const uint NIM_DELETE = 2;
        private const uint NIM_SETVERSION = 4;

        private const uint NIF_MESSAGE = 0x01;
        private const uint NIF_ICON = 0x02;
        private const uint NIF_TIP = 0x04;

        private const int MaxTrayEntries = 64;
        private static readonly IntPtr HWND_BROADCAST = (IntPtr)0xffff;

        private sealed class TrayEntry
        {
            public string Key;
            public IntPtr HWnd;
            public uint UId;
            public uint CallbackMessage;
            public uint Version;
            public string Title;
            public string ProcessName;
            public string IconDataUrl;
        }

        private readonly string _className;
        private readonly string _childClassName;
        private readonly bool _broadcastTaskbarCreated;
        private readonly ManualResetEventSlim _readyEvent = new ManualResetEventSlim(false);
        private readonly object _lock = new object();
        private readonly Dictionary<string, TrayEntry> _entries = new Dictionary<string, TrayEntry>(StringComparer.Ordinal);
        private Thread _thread;
        private IntPtr _hwnd;
        private IntPtr _trayNotifyHwnd;
        private WndProcDelegate _wndProcDelegate;
        private WndProcDelegate _childWndProcDelegate;
        private volatile bool _disposed;

        private static readonly string[] IgnoredPreLaunchNames =
        {
            "tvkkv4.1", "tvkk", "wqc", "ShellSwapper", "ShellAppRuntime", "UpdateSplash",
            "Everything", "msedgewebview2", "crashpad_handler"
        };

        public event Action OnTrayChanged;
        public IntPtr Handle => _hwnd;

        public ShellTrayHost(string className = "Shell_TrayWnd", string childClassName = "TrayNotifyWnd", bool broadcastTaskbarCreated = true)
        {
            _className = className;
            _childClassName = childClassName;
            _broadcastTaskbarCreated = broadcastTaskbarCreated;
        }

        /// <summary>
        /// Starts the hidden tray host if no Shell_TrayWnd currently exists.
        /// </summary>
        public bool Start()
        {
            if (_disposed || _thread != null) return false;
            if (FindWindow(_className, null) != IntPtr.Zero)
                return false;

            _thread = new Thread(MessageLoop)
            {
                IsBackground = true,
                Name = "ShellTrayHost"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            _readyEvent.Wait(2000);
            return _hwnd != IntPtr.Zero;
        }

        public void BroadcastTaskbarCreated()
        {
            if (_hwnd == IntPtr.Zero || _disposed) return;
            try
            {
                uint msg = RegisterWindowMessage("TaskbarCreated");
                if (msg != 0)
                {
                    SendNotifyMessage(HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
                }
            }
            catch { }
        }

        public List<TrayAppInfo> GetTrayAppsSnapshot(bool includePreLaunchApps = false)
        {
            var result = new List<TrayAppInfo>();
            var trackedPids = new HashSet<uint>();
            var trackedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool pruned = false;

            lock (_lock)
            {
                var deadKeys = new List<string>();
                foreach (var kv in _entries)
                {
                    if (!IsWindow(kv.Value.HWnd))
                    {
                        deadKeys.Add(kv.Key);
                        continue;
                    }

                    uint pid = 0;
                    try
                    {
                        GetWindowThreadProcessId(kv.Value.HWnd, out pid);
                        if (pid != 0) trackedPids.Add(pid);
                    }
                    catch { }
                    if (!string.IsNullOrEmpty(kv.Value.ProcessName))
                        trackedNames.Add(kv.Value.ProcessName);

                    string iconData = kv.Value.IconDataUrl ?? "";
                    if (string.IsNullOrEmpty(iconData) && pid != 0)
                    {
                        try
                        {
                            using (var p = Process.GetProcessById((int)pid))
                            {
                                string exe = p.MainModule?.FileName;
                                if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
                                    iconData = FileIconToBase64(exe);
                            }
                        }
                        catch { }
                    }

                    result.Add(new TrayAppInfo
                    {
                        id = kv.Value.Key,
                        hWnd = kv.Value.HWnd.ToInt64().ToString(),
                        uId = kv.Value.UId,
                        pid = pid,
                        title = kv.Value.Title,
                        processName = kv.Value.ProcessName,
                        icon = iconData
                    });
                }

                foreach (string k in deadKeys)
                {
                    _entries.Remove(k);
                    pruned = true;
                }
            }

            if (pruned)
            {
                try { OnTrayChanged?.Invoke(); } catch { }
            }

            if (includePreLaunchApps)
            {
                AppendPreLaunchBackgroundApps(result, trackedPids, trackedNames);
            }

            return result;
        }

        private static void AppendPreLaunchBackgroundApps(
            List<TrayAppInfo> result,
            HashSet<uint> trackedPids,
            HashSet<string> trackedNames)
        {
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\') + "\\";
            int currentSession;
            try { currentSession = Process.GetCurrentProcess().SessionId; }
            catch { return; }

            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Process[] procs = null;
            try
            {
                procs = Process.GetProcesses();
                foreach (var proc in procs)
                {
                    try
                    {
                        if (result.Count >= MaxTrayEntries) break;
                        if (proc.SessionId != currentSession) continue;
                        if (trackedPids.Contains((uint)proc.Id)) continue;

                        string name = proc.ProcessName ?? "";
                        if (string.IsNullOrEmpty(name) || trackedNames.Contains(name)) continue;

                        bool ignored = false;
                        foreach (string ig in IgnoredPreLaunchNames)
                        {
                            if (string.Equals(name, ig, StringComparison.OrdinalIgnoreCase))
                            {
                                ignored = true;
                                break;
                            }
                        }
                        if (ignored) continue;

                        // Skip common helper/service/daemon background processes
                        if (name.IndexOf("helper", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("crash", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("updater", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("service", StringComparison.OrdinalIgnoreCase) >= 0)
                            continue;

                        string exePath = "";
                        try { exePath = proc.MainModule?.FileName ?? ""; } catch { }
                        if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) continue;
                        if (exePath.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!seenPaths.Add(exePath)) continue;

                        // Check if this process owns a hidden (minimized-to-tray) window and no visible main window
                        IntPtr bestHiddenHwnd = IntPtr.Zero;
                        bool hasVisibleAppWindow = false;
                        uint targetPid = (uint)proc.Id;
                        EnumWindows((w, _) =>
                        {
                            GetWindowThreadProcessId(w, out uint wPid);
                            if (wPid != targetPid) return true;
                            if (IsWindowVisible(w))
                            {
                                int len = GetWindowTextLength(w);
                                if (len > 0)
                                {
                                    hasVisibleAppWindow = true;
                                    return false;
                                }
                            }
                            else if (bestHiddenHwnd == IntPtr.Zero)
                            {
                                if (GetWindowTextLength(w) > 0)
                                    bestHiddenHwnd = w;
                            }
                            return true;
                        }, IntPtr.Zero);

                        if (hasVisibleAppWindow || bestHiddenHwnd == IntPtr.Zero)
                            continue;

                        string title = name;
                        try
                        {
                            var fvi = FileVersionInfo.GetVersionInfo(exePath);
                            if (!string.IsNullOrWhiteSpace(fvi.FileDescription))
                                title = fvi.FileDescription.Trim();
                        }
                        catch { }

                        trackedNames.Add(name);
                        result.Add(new TrayAppInfo
                        {
                            id = $"pre:{bestHiddenHwnd.ToInt64()}:0",
                            hWnd = bestHiddenHwnd.ToInt64().ToString(),
                            uId = 0,
                            pid = targetPid,
                            title = title,
                            processName = name,
                            icon = FileIconToBase64(exePath)
                        });
                    }
                    catch { }
                }
            }
            catch { }
            finally
            {
                if (procs != null)
                {
                    foreach (var p in procs)
                        try { p.Dispose(); } catch { }
                }
            }
        }

        public bool ActivateTrayApp(long hWndVal, uint uId, bool rightClick = false)
        {
            IntPtr targetHwnd = (IntPtr)hWndVal;
            if (targetHwnd == IntPtr.Zero || !IsWindow(targetHwnd))
                return false;

            TrayEntry entry = null;
            string key = $"{hWndVal}:{uId}";
            lock (_lock)
            {
                _entries.TryGetValue(key, out entry);
            }

            uint callbackMsg = entry?.CallbackMessage ?? 0;
            uint version = entry?.Version ?? 0;

            if (callbackMsg != 0)
            {
                try { AllowSetForegroundWindow(0xFFFFFFFF); } catch { }

                if (version >= 4)
                {
                    int pt = (16 << 16) | 16;
                    if (rightClick)
                    {
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)pt, (IntPtr)((WM_RBUTTONUP & 0xFFFF) | ((uId & 0xFFFF) << 16)));
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)pt, (IntPtr)((WM_CONTEXTMENU & 0xFFFF) | ((uId & 0xFFFF) << 16)));
                    }
                    else
                    {
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)pt, (IntPtr)((WM_LBUTTONUP & 0xFFFF) | ((uId & 0xFFFF) << 16)));
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)pt, (IntPtr)((NIN_SELECT & 0xFFFF) | ((uId & 0xFFFF) << 16)));
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)pt, (IntPtr)((WM_LBUTTONDBLCLK & 0xFFFF) | ((uId & 0xFFFF) << 16)));
                    }
                }
                else
                {
                    if (rightClick)
                    {
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)uId, (IntPtr)WM_RBUTTONDOWN);
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)uId, (IntPtr)WM_RBUTTONUP);
                    }
                    else
                    {
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)uId, (IntPtr)WM_LBUTTONDOWN);
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)uId, (IntPtr)WM_LBUTTONUP);
                        PostMessage(targetHwnd, callbackMsg, (IntPtr)uId, (IntPtr)WM_LBUTTONDBLCLK);
                    }
                }
                return true;
            }

            if (!rightClick)
            {
                ShowWindow(targetHwnd, IsIconic(targetHwnd) ? SW_RESTORE : SW_SHOW);
                SetForegroundWindow(targetHwnd);
                return true;
            }

            return false;
        }

        public bool ExitTrayApp(long hWndVal, uint uId, uint pidVal)
        {
            IntPtr targetHwnd = (IntPtr)hWndVal;
            uint pid = pidVal;
            if (pid == 0 && targetHwnd != IntPtr.Zero && IsWindow(targetHwnd))
            {
                try { GetWindowThreadProcessId(targetHwnd, out pid); } catch { }
            }
            if (pid == 0) return false;

            int selfPid = 0;
            int currentSession = 0;
            try
            {
                using (var cur = Process.GetCurrentProcess())
                {
                    selfPid = cur.Id;
                    currentSession = cur.SessionId;
                }
                if (pid == (uint)selfPid)
                    return false;
            }
            catch { }

            string procName = "";
            string exePath = "";
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                {
                    procName = p.ProcessName ?? "";
                    try { exePath = p.MainModule?.FileName ?? ""; } catch { }
                }
            }
            catch
            {
                // Process already exited; prune stale entries and notify
                PruneDeadEntriesFor(hWndVal, pid);
                try { OnTrayChanged?.Invoke(); } catch { }
                return true;
            }

            string[] protectedNames = { "explorer", "csrss", "winlogon", "lsass", "dwm", "services", "smss", "svchost", "System" };
            foreach (string pn in protectedNames)
            {
                if (string.Equals(procName, pn, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (targetHwnd != IntPtr.Zero && IsWindow(targetHwnd))
                    {
                        try { PostMessage(targetHwnd, (uint)WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
                    }

                    // Step 1: Close & wait briefly on target PID; if it shows a confirmation dialog or stays open, force kill
                    try
                    {
                        using (var proc = Process.GetProcessById((int)pid))
                        {
                            try { proc.CloseMainWindow(); } catch { }
                            if (!proc.WaitForExit(350))
                            {
                                try { proc.Kill(true); }
                                catch
                                {
                                    try { proc.Kill(); } catch { }
                                }
                                try { proc.WaitForExit(600); } catch { }
                            }
                        }
                    }
                    catch { }

                    // Step 2: Terminate any sibling processes of the same app (multi-process Electron/launcher apps)
                    bool isGenericHost =
                        string.Equals(procName, "rundll32", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(procName, "cmd", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(procName, "powershell", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(procName, "pwsh", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(procName, "conhost", StringComparison.OrdinalIgnoreCase);

                    if (!isGenericHost && (!string.IsNullOrEmpty(exePath) || !string.IsNullOrEmpty(procName)))
                    {
                        Process[] all = null;
                        try
                        {
                            all = Process.GetProcesses();
                            foreach (var sibling in all)
                            {
                                try
                                {
                                    if (sibling.Id == selfPid || sibling.Id == (int)pid) continue;
                                    if (sibling.SessionId != currentSession) continue;

                                    bool sameApp = false;
                                    if (!string.IsNullOrEmpty(exePath))
                                    {
                                        string sibPath = "";
                                        try { sibPath = sibling.MainModule?.FileName ?? ""; } catch { }
                                        sameApp = !string.IsNullOrEmpty(sibPath) &&
                                                  string.Equals(sibPath, exePath, StringComparison.OrdinalIgnoreCase);
                                    }
                                    else if (!string.IsNullOrEmpty(procName))
                                    {
                                        sameApp = string.Equals(sibling.ProcessName, procName, StringComparison.OrdinalIgnoreCase);
                                    }

                                    if (!sameApp) continue;

                                    try { sibling.CloseMainWindow(); } catch { }
                                    if (!sibling.WaitForExit(150))
                                    {
                                        try { sibling.Kill(true); }
                                        catch
                                        {
                                            try { sibling.Kill(); } catch { }
                                        }
                                        try { sibling.WaitForExit(400); } catch { }
                                    }
                                }
                                catch { }
                            }
                        }
                        catch { }
                        finally
                        {
                            if (all != null)
                            {
                                foreach (var s in all)
                                    try { s.Dispose(); } catch { }
                            }
                        }
                    }

                    // Step 3: Only prune _entries whose window is actually gone or process has exited
                    PruneDeadEntriesFor(hWndVal, pid);
                }
                catch { }
                try { OnTrayChanged?.Invoke(); } catch { }
            });

            return true;
        }

        private void PruneDeadEntriesFor(long hWndVal, uint pid)
        {
            bool targetPidAlive = false;
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                    targetPidAlive = !p.HasExited;
            }
            catch { targetPidAlive = false; }

            lock (_lock)
            {
                var toRemove = new List<string>();
                foreach (var kv in _entries)
                {
                    if (!IsWindow(kv.Value.HWnd))
                    {
                        toRemove.Add(kv.Key);
                        continue;
                    }
                    if (!targetPidAlive)
                    {
                        if (kv.Value.HWnd.ToInt64() == hWndVal)
                        {
                            toRemove.Add(kv.Key);
                            continue;
                        }
                        try
                        {
                            GetWindowThreadProcessId(kv.Value.HWnd, out uint entryPid);
                            if (entryPid == pid) toRemove.Add(kv.Key);
                        }
                        catch { }
                    }
                }
                foreach (string k in toRemove)
                    _entries.Remove(k);
            }
        }

        private void MessageLoop()
        {
            IntPtr hInstance = GetModuleHandle(null);
            ushort mainAtom = 0;
            ushort childAtom = 0;

            try
            {
                _wndProcDelegate = WndProc;
                var wc = new WNDCLASSEX
                {
                    cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX)),
                    lpfnWndProc = _wndProcDelegate,
                    hInstance = hInstance,
                    lpszClassName = _className
                };
                mainAtom = RegisterClassEx(ref wc);

                _hwnd = CreateWindowEx(
                    WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                    _className,
                    "",
                    WS_POPUP,
                    0, 0, 0, 0,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    hInstance,
                    IntPtr.Zero);

                if (_hwnd != IntPtr.Zero && !string.IsNullOrEmpty(_childClassName))
                {
                    _childWndProcDelegate = DefWindowProc;
                    var childWc = new WNDCLASSEX
                    {
                        cbSize = (uint)Marshal.SizeOf(typeof(WNDCLASSEX)),
                        lpfnWndProc = _childWndProcDelegate,
                        hInstance = hInstance,
                        lpszClassName = _childClassName
                    };
                    childAtom = RegisterClassEx(ref childWc);
                    _trayNotifyHwnd = CreateWindowEx(
                        0,
                        _childClassName,
                        "",
                        WS_CHILD,
                        0, 0, 0, 0,
                        _hwnd,
                        IntPtr.Zero,
                        hInstance,
                        IntPtr.Zero);
                }

                if (_hwnd != IntPtr.Zero && _broadcastTaskbarCreated)
                {
                    uint msg = RegisterWindowMessage("TaskbarCreated");
                    if (msg != 0)
                    {
                        SendNotifyMessage(HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
                    }
                }
            }
            catch
            {
                _hwnd = IntPtr.Zero;
            }
            finally
            {
                _readyEvent.Set();
            }

            if (_hwnd == IntPtr.Zero)
                return;

            try
            {
                while (GetMessage(out MSG m, IntPtr.Zero, 0, 0) > 0)
                {
                    TranslateMessage(ref m);
                    DispatchMessage(ref m);
                }
            }
            catch { }
            finally
            {
                if (_trayNotifyHwnd != IntPtr.Zero)
                {
                    try { DestroyWindow(_trayNotifyHwnd); } catch { }
                    _trayNotifyHwnd = IntPtr.Zero;
                }
                if (_hwnd != IntPtr.Zero)
                {
                    try { DestroyWindow(_hwnd); } catch { }
                    _hwnd = IntPtr.Zero;
                }
                if (childAtom != 0)
                {
                    try { UnregisterClass(_childClassName, hInstance); } catch { }
                }
                if (mainAtom != 0)
                {
                    try { UnregisterClass(_className, hInstance); } catch { }
                }
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (msg == WM_COPYDATA && lParam != IntPtr.Zero)
            {
                try
                {
                    var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
                    // dwData == 1 is SHELLTRAY_NOTIFYICON (Shell_NotifyIconA/W)
                    if (cds.dwData == (IntPtr)1)
                    {
                        ProcessNotifyIconCopyData(cds);
                        return (IntPtr)1;
                    }
                }
                catch { }
                return IntPtr.Zero;
            }

            if (msg == WM_CLOSE)
            {
                DestroyWindow(hWnd);
                return IntPtr.Zero;
            }

            if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return IntPtr.Zero;
            }

            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private void ProcessNotifyIconCopyData(COPYDATASTRUCT cds)
        {
            if (cds.lpData == IntPtr.Zero || cds.cbData < 32)
                return;

            byte[] buf = new byte[Math.Min(cds.cbData, 2048)];
            Marshal.Copy(cds.lpData, buf, 0, buf.Length);

            // SH_TRAY_DATA header: [0..3] dwSignature (0x34753423), [4..7] dwMessage, [8..end] NOTIFYICONDATA
            uint dwMessage = BitConverter.ToUInt32(buf, 4);
            int cbSize = BitConverter.ToInt32(buf, 8);
            if (cbSize <= 0) return;

            IntPtr nidHwnd;
            uint uId;
            uint uFlags;
            uint uCallback;
            IntPtr hIcon;
            int tipOffset;
            bool isUnicode;

            // Detect 64-bit vs 32-bit serialized NOTIFYICONDATA layout inside SH_TRAY_DATA
            if (cbSize >= 960 || cbSize == 528 || cbSize == 168)
            {
                if (buf.Length < 48) return;
                nidHwnd = (IntPtr)BitConverter.ToInt64(buf, 16);
                uId = BitConverter.ToUInt32(buf, 24);
                uFlags = BitConverter.ToUInt32(buf, 28);
                uCallback = BitConverter.ToUInt32(buf, 32);
                hIcon = (IntPtr)BitConverter.ToInt64(buf, 40);
                tipOffset = 48;
                isUnicode = cbSize != 528 && cbSize != 168;
            }
            else
            {
                if (buf.Length < 32) return;
                nidHwnd = (IntPtr)BitConverter.ToUInt32(buf, 12);
                uId = BitConverter.ToUInt32(buf, 16);
                uFlags = BitConverter.ToUInt32(buf, 20);
                uCallback = BitConverter.ToUInt32(buf, 24);
                hIcon = (IntPtr)BitConverter.ToUInt32(buf, 28);
                tipOffset = 32;
                isUnicode = cbSize >= 900 || cbSize == 488 || cbSize == 152;
            }

            if (nidHwnd == IntPtr.Zero) return;
            string key = $"{nidHwnd.ToInt64()}:{uId}";

            if (dwMessage == NIM_DELETE)
            {
                bool removed;
                lock (_lock)
                {
                    removed = _entries.Remove(key);
                }
                if (removed)
                {
                    try { OnTrayChanged?.Invoke(); } catch { }
                }
                return;
            }

            if (dwMessage == NIM_SETVERSION)
            {
                int verOffset = isUnicode
                    ? (tipOffset + 256 + 4 + 4 + 512 + 128 + 8)
                    : (tipOffset + 128 + 4 + 4 + 256 + 64 + 4);
                if (buf.Length >= verOffset + 4)
                {
                    uint ver = BitConverter.ToUInt32(buf, verOffset);
                    lock (_lock)
                    {
                        if (_entries.TryGetValue(key, out var existing))
                        {
                            existing.Version = ver;
                        }
                    }
                }
                return;
            }

            if (dwMessage != NIM_ADD && dwMessage != NIM_MODIFY)
                return;

            string tip = "";
            if ((uFlags & NIF_TIP) != 0 && buf.Length > tipOffset)
            {
                tip = ReadNullTerminatedString(buf, tipOffset, isUnicode ? 256 : 128, isUnicode);
            }

            string procName = "";
            string procPath = "";
            try
            {
                GetWindowThreadProcessId(nidHwnd, out uint pid);
                if (pid != 0)
                {
                    using (var proc = Process.GetProcessById((int)pid))
                    {
                        procName = proc.ProcessName ?? "";
                        try { procPath = proc.MainModule?.FileName ?? ""; } catch { }
                    }
                }
            }
            catch { }

            string iconData = "";
            if ((uFlags & NIF_ICON) != 0 && hIcon != IntPtr.Zero)
            {
                iconData = IconHandleToBase64(hIcon);
            }
            if (string.IsNullOrEmpty(iconData) && !string.IsNullOrEmpty(procPath) && File.Exists(procPath))
            {
                iconData = FileIconToBase64(procPath);
            }

            bool changed = false;
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out var entry))
                {
                    if (_entries.Count >= MaxTrayEntries)
                        return;
                    entry = new TrayEntry { Key = key, HWnd = nidHwnd, UId = uId };
                    _entries[key] = entry;
                    changed = true;
                }

                if ((uFlags & NIF_MESSAGE) != 0 && uCallback != 0 && entry.CallbackMessage != uCallback)
                {
                    entry.CallbackMessage = uCallback;
                }
                if (!string.IsNullOrEmpty(procName) && entry.ProcessName != procName)
                {
                    entry.ProcessName = procName;
                    changed = true;
                }
                string resolvedTitle = !string.IsNullOrWhiteSpace(tip)
                    ? tip.Trim()
                    : (!string.IsNullOrWhiteSpace(entry.Title) ? entry.Title : (!string.IsNullOrWhiteSpace(procName) ? procName : "Background App"));
                if (entry.Title != resolvedTitle)
                {
                    entry.Title = resolvedTitle;
                    changed = true;
                }
                if (!string.IsNullOrEmpty(iconData) && entry.IconDataUrl != iconData)
                {
                    entry.IconDataUrl = iconData;
                    changed = true;
                }
            }

            if (changed)
            {
                try { OnTrayChanged?.Invoke(); } catch { }
            }
        }

        private static string ReadNullTerminatedString(byte[] buf, int offset, int maxBytes, bool unicode)
        {
            int len = Math.Min(maxBytes, buf.Length - offset);
            if (len <= 0) return "";
            string raw = unicode
                ? Encoding.Unicode.GetString(buf, offset, len & ~1)
                : Encoding.Default.GetString(buf, offset, len);
            int nullIdx = raw.IndexOf('\0');
            return (nullIdx >= 0 ? raw.Substring(0, nullIdx) : raw).Trim();
        }

        private static string IconHandleToBase64(IntPtr hIcon)
        {
            try
            {
                using (var icon = Icon.FromHandle(hIcon))
                using (var bmp = icon.ToBitmap())
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                }
            }
            catch
            {
                return "";
            }
        }

        private static string FileIconToBase64(string exePath)
        {
            try
            {
                using (var icon = Icon.ExtractAssociatedIcon(exePath))
                {
                    if (icon == null) return "";
                    using (var bmp = icon.ToBitmap())
                    using (var ms = new MemoryStream())
                    {
                        bmp.Save(ms, ImageFormat.Png);
                        return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                    }
                }
            }
            catch
            {
                return "";
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            IntPtr hwnd = _hwnd;
            if (hwnd != IntPtr.Zero)
            {
                try { PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
            }

            try { _thread?.Join(600); } catch { }
            _readyEvent.Dispose();
        }

        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public WndProcDelegate lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(
            uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
            int x, int y, int nWidth, int nHeight,
            IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(uint dwProcessId);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll")]
        private static extern bool SendNotifyMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
    }
}

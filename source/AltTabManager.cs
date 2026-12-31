using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace TVKKApp
{
    public class AltTabWindowItem
    {
        public string hWnd { get; set; }
        public string title { get; set; }
        public string processName { get; set; }
        public string icon { get; set; }
        public string thumbnail { get; set; }
    }

    public class AltTabManager : IDisposable
    {
        private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern void SwitchToThisWindow(IntPtr hWnd, bool fAltTab);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")]
        private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam, uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern IntPtr GetClassLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint processAccess, bool bInheritHandle, uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_TOP = new IntPtr(0);
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private const uint GW_OWNER = 4;
        private const int WS_EX_APPWINDOW = 0x00040000;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        private const int WH_KEYBOARD_LL = 13;
        private const uint WM_KEYDOWN    = 0x0100;
        private const uint WM_KEYUP      = 0x0101;
        private const uint WM_SYSKEYDOWN = 0x0104;
        private const uint WM_SYSKEYUP   = 0x0105;
        private const uint WM_CLOSE      = 0x0010;

        private const int VK_TAB    = 0x09;
        private const int VK_MENU   = 0x12;
        private const int VK_PRIOR  = 0x21; // Page Up
        private const int VK_NEXT   = 0x22; // Page Down
        private const int VK_END    = 0x23; // End
        private const int VK_ESCAPE = 0x1B;
        private const int VK_RETURN = 0x0D;
        private const int VK_SPACE  = 0x20;
        private const int VK_LEFT   = 0x25;
        private const int VK_UP     = 0x26;
        private const int VK_RIGHT  = 0x27;

        private const int GWL_STYLE    = -16;
        private const int GWL_EXSTYLE  = -20;
        private const int WS_VISIBLE   = 0x10000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int DWMWA_CLOAKED    = 14;

        private const int SW_RESTORE = 9;
        private const int SW_SHOW    = 5;

        private const uint WM_GETICON  = 0x007F;
        private const int GCLP_HICON   = -14;
        private const int GCLP_HICONSM = -34;

        private IntPtr _hookId = IntPtr.Zero;
        private readonly LowLevelKeyboardProc _hookProc; // Prevents GC
        private readonly IntPtr _mainFormHwnd;

        private const int MaxIconCacheSize = 128;
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _iconCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private static void StoreIconInCache(string cacheKey, string base64Icon)
        {
            if (string.IsNullOrEmpty(cacheKey) || string.IsNullOrEmpty(base64Icon)) return;
            if (_iconCache.Count >= MaxIconCacheSize && !_iconCache.ContainsKey(cacheKey))
            {
                // Bounded eviction to keep memory flat on low-RAM systems
                int toRemove = Math.Max(1, MaxIconCacheSize / 4);
                int removed = 0;
                foreach (var k in _iconCache.Keys)
                {
                    if (_iconCache.TryRemove(k, out _))
                    {
                        removed++;
                        if (removed >= toRemove) break;
                    }
                }
            }
            _iconCache[cacheKey] = base64Icon;
        }

        private static readonly ImageCodecInfo _jpegCodec = GetEncoderInfo("image/jpeg") ?? ImageCodecInfo.GetImageEncoders()[0];
        private static readonly EncoderParameters _jpegParams = new EncoderParameters(1)
        {
            Param = new EncoderParameter[] { new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 55L) }
        };

        private readonly object _stateLock = new object();
        private volatile bool _isOpening = false;
        private volatile bool _isSwitcherActive = false;
        private volatile bool _disposed = false;
        private int _pendingDirectionDelta = 0;

        public bool IsSwitcherActive
        {
            get => _isSwitcherActive;
            private set => _isSwitcherActive = value;
        }
        public int CurrentIndex { get; set; } = 0;
        public List<AltTabWindowItem> CachedWindows { get; private set; } = new List<AltTabWindowItem>();

        public event Action<string, int> OnShowSwitcher;
        public event Action<string> OnUpdateThumbnails;   // fires per-window as thumbnails load
        public event Action<int> OnCycleSwitcher;
        public event Action OnConfirmSwitcher;
        public event Action OnCancelSwitcher;
        public event Action OnCloseActiveWindow;
        public event Action OnTabFocusRunningApps;

        public AltTabManager(IntPtr mainFormHwnd)
        {
            _mainFormHwnd = mainFormHwnd;
            _hookProc = HookCallback;
            InstallHook();
        }

        private void InstallHook()
        {
            try
            {
                using (var curProcess = Process.GetCurrentProcess())
                using (var curModule = curProcess.MainModule)
                {
                    _hookId = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(curModule.ModuleName), 0);
                }
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"Failed to install Alt+Tab keyboard hook: {ex.Message}");
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0)
            {
                var kbd = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                uint msg = (uint)wParam;

                // ── 0. Global Tab Capture (Only when shell overlay is active) ─
                if (!IsSwitcherActive && msg == WM_KEYDOWN && kbd.vkCode == VK_TAB)
                {
                    bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                    if (!altDown && _mainFormHwnd != IntPtr.Zero && GetForegroundWindow() == _mainFormHwnd)
                    {
                        OnTabFocusRunningApps?.Invoke();
                        return (IntPtr)1;
                    }
                    // Shell overlay is not the active window — pass Tab through to the running app
                    return CallNextHookEx(_hookId, nCode, wParam, lParam);
                }

                bool isForwardKey = (kbd.vkCode == VK_NEXT || kbd.vkCode == VK_END);
                bool isBackwardKey = (kbd.vkCode == VK_PRIOR);

                // ── 1. Page Down / Page End / Page Up Pressed ────────────────
                if ((msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN) && (isForwardKey || isBackwardKey))
                {
                    bool isPriorDown = (GetAsyncKeyState(VK_PRIOR) & 0x8000) != 0;
                    bool isNextOrEndDown = ((GetAsyncKeyState(VK_NEXT) & 0x8000) != 0) || ((GetAsyncKeyState(VK_END) & 0x8000) != 0);

                    int dir = isBackwardKey ? -1 : 1;
                    if (isPriorDown && isNextOrEndDown)
                    {
                        dir = 1;
                    }

                    lock (_stateLock)
                    {
                        if (!IsSwitcherActive)
                        {
                            IsSwitcherActive = true;
                            _isOpening = true;
                            _pendingDirectionDelta = 0;
                            Task.Run(() => OpenSwitcherInternal(dir));
                        }
                        else if (_isOpening)
                        {
                            _pendingDirectionDelta += dir;
                        }
                        else
                        {
                            if (CachedWindows != null && CachedWindows.Count > 0)
                            {
                                CurrentIndex = (CurrentIndex + dir + CachedWindows.Count) % CachedWindows.Count;
                                OnCycleSwitcher?.Invoke(dir);
                            }
                        }
                    }
                    return (IntPtr)1; // Swallow key instantly without blocking the hook
                }

                // ── 2. Switcher Active: Key Navigation & Controls ─────────────
                if (IsSwitcherActive)
                {
                    if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                    {
                        if (kbd.vkCode == VK_ESCAPE)
                        {
                            CancelSelection();
                            return (IntPtr)1;
                        }
                        else if (kbd.vkCode == VK_RIGHT)
                        {
                            lock (_stateLock)
                            {
                                if (_isOpening)
                                {
                                    _pendingDirectionDelta += 1;
                                }
                                else if (CachedWindows != null && CachedWindows.Count > 0)
                                {
                                    CurrentIndex = (CurrentIndex + 1) % CachedWindows.Count;
                                    OnCycleSwitcher?.Invoke(1);
                                }
                            }
                            return (IntPtr)1;
                        }
                        else if (kbd.vkCode == VK_LEFT)
                        {
                            lock (_stateLock)
                            {
                                if (_isOpening)
                                {
                                    _pendingDirectionDelta -= 1;
                                }
                                else if (CachedWindows != null && CachedWindows.Count > 0)
                                {
                                    CurrentIndex = (CurrentIndex - 1 + CachedWindows.Count) % CachedWindows.Count;
                                    OnCycleSwitcher?.Invoke(-1);
                                }
                            }
                            return (IntPtr)1;
                        }
                        else if (kbd.vkCode == VK_UP)
                        {
                            OnCloseActiveWindow?.Invoke();
                            return (IntPtr)1;
                        }
                        else if (kbd.vkCode == VK_RETURN || kbd.vkCode == VK_SPACE)
                        {
                            ConfirmSelection();
                            return (IntPtr)1;
                        }
                    }
                }
            }

            return CallNextHookEx(_hookId, nCode, wParam, lParam);
        }

        public void TriggerOpenSwitcher(int initialDirection = 1)
        {
            lock (_stateLock)
            {
                if (IsSwitcherActive && !_isOpening && CachedWindows != null && CachedWindows.Count > 0)
                {
                    int dir = initialDirection;
                    CurrentIndex = (CurrentIndex + dir + CachedWindows.Count) % CachedWindows.Count;
                    OnCycleSwitcher?.Invoke(dir);
                    return;
                }

                if (_isOpening)
                {
                    _pendingDirectionDelta += initialDirection;
                    return;
                }

                IsSwitcherActive = true;
                _isOpening = true;
                _pendingDirectionDelta = 0;
            }

            Task.Run(() => OpenSwitcherInternal(initialDirection));
        }

        private void OpenSwitcherInternal(int initialDirection)
        {
            try
            {
                var windows = GetOpenWindowsFast(_mainFormHwnd);
                string json;
                int targetIndex = 0;
                List<AltTabWindowItem> captureList;

                lock (_stateLock)
                {
                    if (!IsSwitcherActive)
                    {
                        _isOpening = false;
                        return;
                    }

                    CachedWindows = windows ?? new List<AltTabWindowItem>();
                    if (CachedWindows.Count == 0)
                    {
                        IsSwitcherActive = false;
                        _isOpening = false;
                        return;
                    }

                    if (CachedWindows.Count > 0)
                    {
                        targetIndex = initialDirection >= 0 ? 0 : CachedWindows.Count - 1;
                    }

                    // Apply any rapid key presses accumulated while enumeration was running
                    targetIndex = (targetIndex + _pendingDirectionDelta + CachedWindows.Count * 10) % CachedWindows.Count;
                    CurrentIndex = targetIndex;
                    _pendingDirectionDelta = 0;
                    _isOpening = false;
                    json = JsonSerializer.Serialize(CachedWindows);
                    captureList = new List<AltTabWindowItem>(CachedWindows); // snapshot for bg capture
                }

                // Step 1: Show switcher immediately with icons (instant)
                OnShowSwitcher?.Invoke(json, targetIndex);

                // Step 2: Capture thumbnails lazily in background, one per window
                // Each captured thumbnail is sent individually to avoid one large payload
                Task.Run(() =>
                {
                    for (int i = 0; i < captureList.Count; i++)
                    {
                        // Stop if switcher was closed/cancelled
                        if (!IsSwitcherActive) break;

                        var win = captureList[i];
                        if (!long.TryParse(win.hWnd, out long rawHwnd)) continue;
                        IntPtr hWnd = (IntPtr)rawHwnd;

                        string thumb = CaptureWindowThumbnailBase64(hWnd);
                        if (string.IsNullOrEmpty(thumb)) continue;

                        // Stop again before sending
                        if (!IsSwitcherActive) break;

                        // Send a tiny JSON update for just this one window's index + thumbnail
                        string update = $"{{\"idx\":{i},\"thumb\":\"{thumb}\"}}";
                        OnUpdateThumbnails?.Invoke(update);
                    }
                });
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    _isOpening = false;
                    IsSwitcherActive = false;
                }
                MainForm.LogLaunch($"Error querying open windows for Alt+Tab: {ex.Message}");
            }
        }

        public void ConfirmSelection(string explicitHwnd = null)
        {
            lock (_stateLock)
            {
                IsSwitcherActive = false;
                _isOpening = false;
                _pendingDirectionDelta = 0;
            }

            // Strip TopMost so the launcher no longer floats above everything.
            // Do NOT push to HWND_BOTTOM — that would prevent back-navigation from bringing the launcher back.
            if (_mainFormHwnd != IntPtr.Zero)
            {
                SetWindowPos(_mainFormHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            }

            OnConfirmSwitcher?.Invoke();

            IntPtr targetHwnd = IntPtr.Zero;
            lock (_stateLock)
            {
                if (!string.IsNullOrEmpty(explicitHwnd) && long.TryParse(explicitHwnd, out long rawHwnd))
                {
                    targetHwnd = (IntPtr)rawHwnd;
                }
                else if (CachedWindows != null && CachedWindows.Count > 0 && CurrentIndex >= 0 && CurrentIndex < CachedWindows.Count)
                {
                    if (long.TryParse(CachedWindows[CurrentIndex].hWnd, out long cHwnd))
                        targetHwnd = (IntPtr)cHwnd;
                }
                CachedWindows = null;
            }

            if (targetHwnd != IntPtr.Zero)
            {
                ActivateWindow(targetHwnd);
            }
        }

        public void CancelSelection()
        {
            lock (_stateLock)
            {
                IsSwitcherActive = false;
                _isOpening = false;
                _pendingDirectionDelta = 0;
                CachedWindows = null;
            }

            if (_mainFormHwnd != IntPtr.Zero)
            {
                SetWindowPos(_mainFormHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
            }

            OnCancelSwitcher?.Invoke();
        }

        public void CloseTargetWindow(string hWndStr)
        {
            if (long.TryParse(hWndStr, out long rawHwnd))
            {
                IntPtr hWnd = (IntPtr)rawHwnd;
                if (IsWindow(hWnd))
                {
                    PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                }
                lock (_stateLock)
                {
                    CachedWindows?.RemoveAll(w => w.hWnd == hWndStr);
                    if (CachedWindows != null && CurrentIndex >= CachedWindows.Count)
                    {
                        CurrentIndex = Math.Max(0, CachedWindows.Count - 1);
                    }
                }
            }
        }

        public static List<AltTabWindowItem> GetOpenWindowsFast(IntPtr shellHwnd)
        {
            var list = new List<AltTabWindowItem>();

            EnumWindows((hWnd, lParam) =>
            {
                try
                {
                    if (hWnd == shellHwnd) return true;
                    if (!IsWindow(hWnd)) return true;
                    if (!IsWindowVisible(hWnd)) return true;

                    // Windows 10/11 Cloaked Window Check
                    if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                        return true;

                    int style = GetWindowLong(hWnd, GWL_STYLE);
                    int exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
                    if ((style & WS_VISIBLE) == 0) return true;
                    if ((exStyle & WS_EX_NOACTIVATE) != 0) return true;

                    bool isAppWindow = (exStyle & WS_EX_APPWINDOW) != 0;
                    bool isToolWindow = (exStyle & WS_EX_TOOLWINDOW) != 0;
                    if (isToolWindow && !isAppWindow) return true;

                    IntPtr owner = GetWindow(hWnd, GW_OWNER);
                    if (owner != IntPtr.Zero && !isAppWindow) return true;

                    // Check title
                    int length = GetWindowTextLength(hWnd);
                    if (length == 0) return true;

                    var sb = new StringBuilder(length + 1);
                    GetWindowText(hWnd, sb, sb.Capacity);
                    string title = sb.ToString().Trim();
                    if (string.IsNullOrEmpty(title)) return true;

                    // Filter out desktop / background worker shells
                    if (title == "Program Manager" || title == "Windows Input Experience" || title == "Default IME" || title == "MSCTFIME UI")
                        return true;

                    // Check size only if window is not minimized
                    if (!IsIconic(hWnd))
                    {
                        if (GetWindowRect(hWnd, out RECT rect))
                        {
                            int width = rect.Right - rect.Left;
                            int height = rect.Bottom - rect.Top;
                            if (width <= 0 || height <= 0) return true;
                        }
                    }

                    // Process Info (Fast Win32 API without .NET Process allocation or Win32Exception)
                    GetWindowThreadProcessId(hWnd, out uint processId);
                    string processPath = GetProcessPathFast(processId);
                    string processName = !string.IsNullOrEmpty(processPath)
                        ? Path.GetFileNameWithoutExtension(processPath)
                        : "";

                    // Skip internal utility processes & system shells
                    if (processName.Equals("Volume2", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("Volume2PM", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("ShellSwapper", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("tvkkv4.1", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("SearchHost", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    // Extract or retrieve cached app icon
                    string iconBase64 = ExtractWindowIconBase64Fast(hWnd, processName, processPath);

                    list.Add(new AltTabWindowItem
                    {
                        hWnd = hWnd.ToInt64().ToString(),
                        title = title,
                        processName = processName,
                        icon = iconBase64,
                        thumbnail = ""
                    });
                }
                catch { }

                return true;
            }, IntPtr.Zero);

            return list;
        }

        /// <summary>
        /// Returns true if the window handle exists, is visible, and is not DWM-cloaked.
        /// </summary>
        public static bool IsWindowOpenAndVisible(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd) || !IsWindowVisible(hWnd))
                return false;

            if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return false;

            return true;
        }

        /// <summary>
        /// Locates a visible, uncloaked Windows Settings window (ApplicationFrameWindow hosting SystemSettings.exe).
        /// Works regardless of OS display language and without Explorer.exe running.
        /// </summary>
        public static IntPtr FindSettingsWindow()
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows((hWnd, lParam) =>
            {
                try
                {
                    if (!IsWindowOpenAndVisible(hWnd)) return true;

                    if (GetProcessNameFast(hWnd).Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))
                    {
                        found = hWnd;
                        return false;
                    }

                    var cls = new StringBuilder(128);
                    if (GetClassName(hWnd, cls, cls.Capacity) > 0 &&
                        cls.ToString().Equals("ApplicationFrameWindow", StringComparison.Ordinal))
                    {
                        IntPtr coreHwnd = FindWindowEx(hWnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                        if (coreHwnd != IntPtr.Zero &&
                            GetProcessNameFast(coreHwnd).Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))
                        {
                            found = hWnd;
                            return false;
                        }
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);

            return found;
        }

        private static string GetProcessNameFast(IntPtr hWnd)
        {
            GetWindowThreadProcessId(hWnd, out uint processId);
            string processPath = GetProcessPathFast(processId);
            return !string.IsNullOrEmpty(processPath)
                ? Path.GetFileNameWithoutExtension(processPath)
                : "";
        }

        private static string GetProcessPathFast(uint processId)
        {
            if (processId == 0) return "";
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (hProc == IntPtr.Zero) return "";
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageName(hProc, 0, sb, ref size))
                {
                    return sb.ToString();
                }
            }
            catch { }
            finally
            {
                CloseHandle(hProc);
            }
            return "";
        }

        private static string CaptureWindowThumbnailBase64(IntPtr hWnd)
        {
            try
            {
                if (!GetWindowRect(hWnd, out RECT rect)) return "";
                int width  = rect.Right  - rect.Left;
                int height = rect.Bottom - rect.Top;
                        if (width <= 0 || height <= 0 || width > 8192 || height > 8192) return "";

                        // Scale to 320-wide thumbnail, max 210 tall
                        int targetWidth  = 320;
                        int targetHeight = (int)((float)height / width * targetWidth);
                        if (targetHeight <= 0)  targetHeight = 180;
                        if (targetHeight > 210) targetHeight = 210;

                        using (var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                        {
                            using (var g = Graphics.FromImage(bmp))
                            {
                                IntPtr hdc = g.GetHdc();
                                try
                                {
                                    // PW_RENDERFULLCONTENT (2) gets DX/GPU content on Win8.1+
                                    bool ok = PrintWindow(hWnd, hdc, 2);
                                    if (!ok) PrintWindow(hWnd, hdc, 0);
                                }
                                finally { g.ReleaseHdc(hdc); }
                            }

                            using (var thumb = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppPArgb))
                            using (var tg = Graphics.FromImage(thumb))
                            {
                                tg.InterpolationMode  = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                                tg.PixelOffsetMode    = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                                tg.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighSpeed;
                                tg.SmoothingMode      = System.Drawing.Drawing2D.SmoothingMode.None;
                                tg.DrawImage(bmp, 0, 0, targetWidth, targetHeight);

                                // Reject solid black/white/blank captures from GPU-accelerated windows
                                // so the rich icon preview fallback remains visible instead of a blank box.
                                if (IsMostlyBlankFrame(thumb))
                                    return "";

                                using (var ms = new MemoryStream(16384))
                                {
                                    thumb.Save(ms, _jpegCodec, _jpegParams);
                                    return "data:image/jpeg;base64," + Convert.ToBase64String(ms.ToArray());
                                }
                            }
                        }
                    }
                    catch { return ""; }
                }

                private static bool IsMostlyBlankFrame(Bitmap bmp)
                {
                    if (bmp == null || bmp.Width < 16 || bmp.Height < 16) return true;
                    try
                    {
                        int stepX = Math.Max(1, bmp.Width / 24);
                        int stepY = Math.Max(1, bmp.Height / 18);
                        int total = 0;
                        int darkCount = 0;
                        int whiteCount = 0;
                        int firstR = -1, firstG = -1, firstB = -1;
                        int sameAsFirst = 0;

                        for (int y = stepY / 2; y < bmp.Height; y += stepY)
                        {
                            for (int x = stepX / 2; x < bmp.Width; x += stepX)
                            {
                                Color c = bmp.GetPixel(x, y);
                                total++;
                                if (firstR < 0) { firstR = c.R; firstG = c.G; firstB = c.B; }
                                if (Math.Abs(c.R - firstR) <= 4 && Math.Abs(c.G - firstG) <= 4 && Math.Abs(c.B - firstB) <= 4)
                                    sameAsFirst++;
                                if (c.R <= 8 && c.G <= 8 && c.B <= 8) darkCount++;
                                else if (c.R >= 247 && c.G >= 247 && c.B >= 247) whiteCount++;
                            }
                        }

                        if (total == 0) return true;
                        double blankThreshold = 0.94;
                        return (darkCount / (double)total) >= blankThreshold
                            || (whiteCount / (double)total) >= blankThreshold
                            || (sameAsFirst / (double)total) >= 0.97;
                    }
                    catch
                    {
                        return false;
                    }
                }

        private static ImageCodecInfo GetEncoderInfo(string mimeType)
        {
            foreach (var enc in ImageCodecInfo.GetImageEncoders())
                if (enc.MimeType == mimeType) return enc;
            return null;
        }

        private static string ExtractWindowIconBase64Fast(IntPtr hWnd, string processName, string processPath)
        {
            string cacheKey = !string.IsNullOrEmpty(processPath) ? processPath : processName;
            if (!string.IsNullOrEmpty(cacheKey) && _iconCache.TryGetValue(cacheKey, out string cachedIcon))
            {
                return cachedIcon;
            }

            try
            {
                // Use SendMessageTimeout to guarantee we NEVER hang if the foreign window is unresponsive
                if (SendMessageTimeout(hWnd, WM_GETICON, (IntPtr)1, IntPtr.Zero, SMTO_ABORTIFHUNG, 25, out IntPtr hIcon) != IntPtr.Zero && hIcon != IntPtr.Zero)
                {
                    return CacheAndConvertIcon(cacheKey, hIcon, ownsHandle: false);
                }
                if (SendMessageTimeout(hWnd, WM_GETICON, (IntPtr)0, IntPtr.Zero, SMTO_ABORTIFHUNG, 25, out hIcon) != IntPtr.Zero && hIcon != IntPtr.Zero)
                {
                    return CacheAndConvertIcon(cacheKey, hIcon, ownsHandle: false);
                }

                hIcon = GetClassLongPtr(hWnd, GCLP_HICON);
                if (hIcon != IntPtr.Zero) return CacheAndConvertIcon(cacheKey, hIcon, ownsHandle: false);

                hIcon = GetClassLongPtr(hWnd, GCLP_HICONSM);
                if (hIcon != IntPtr.Zero) return CacheAndConvertIcon(cacheKey, hIcon, ownsHandle: false);

                if (!string.IsNullOrEmpty(processPath) && File.Exists(processPath))
                {
                    using (var icon = Icon.ExtractAssociatedIcon(processPath))
                    {
                        if (icon != null)
                        {
                            using (var bmp = icon.ToBitmap())
                            using (var ms = new MemoryStream())
                            {
                                bmp.Save(ms, ImageFormat.Png);
                                string res = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                                StoreIconInCache(cacheKey, res);
                                return res;
                            }
                        }
                    }
                }
            }
            catch { }
            return "";
        }

        private static string CacheAndConvertIcon(string cacheKey, IntPtr hIcon, bool ownsHandle)
        {
            if (hIcon == IntPtr.Zero) return "";
            try
            {
                // Icon.FromHandle does NOT take ownership of hIcon; only destroy when caller owns the handle.
                // Handles from WM_GETICON / GetClassLongPtr belong to the target window/class.
                using (var icon = Icon.FromHandle(hIcon))
                using (var bmp = icon.ToBitmap())
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    string res = "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                    StoreIconInCache(cacheKey, res);
                    return res;
                }
            }
            catch
            {
                return "";
            }
            finally
            {
                if (ownsHandle)
                {
                    try { DestroyIcon(hIcon); } catch { }
                }
            }
        }



        public static void ActivateWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return;

            try
            {
                if (IsIconic(hWnd))
                {
                    ShowWindow(hWnd, SW_RESTORE);
                }
                else
                {
                    ShowWindow(hWnd, SW_SHOW);
                }

                SetWindowPos(hWnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);

                uint foreThread = GetWindowThreadProcessId(GetForegroundWindow(), out _);
                uint appThread = GetCurrentThreadId();
                uint targetThread = GetWindowThreadProcessId(hWnd, out _);

                if (foreThread != targetThread && targetThread != 0)
                {
                    AttachThreadInput(foreThread, targetThread, true);
                    AttachThreadInput(appThread, targetThread, true);
                }

                BringWindowToTop(hWnd);
                SetForegroundWindow(hWnd);
                SwitchToThisWindow(hWnd, true);

                if (foreThread != targetThread && targetThread != 0)
                {
                    AttachThreadInput(appThread, targetThread, false);
                    AttachThreadInput(foreThread, targetThread, false);
                }
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"ActivateWindow error: {ex.Message}");
            }
        }

        public void Dispose()
        {
            lock (_stateLock)
            {
                if (_disposed) return;
                _disposed = true;
                IsSwitcherActive = false;
                _isOpening = false;
                _pendingDirectionDelta = 0;
                CachedWindows = null;
            }
            if (_hookId != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookId);
                _hookId = IntPtr.Zero;
            }
        }
    }
}

using System;
using System.Threading;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Windows.Forms;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using System.Drawing;
using System.Text.Json;
using System.Diagnostics;
using System.Threading.Tasks;
using Microsoft.Win32;


namespace TVKKApp
{
    public partial class MainForm : Form
    {
        private string zoomSettingsFileDark;
        private string zoomSettingsFileLight;
        private string currentTheme = "light";
        private double savedZoomFactor = 1.0;
        private RemoteControlServer remoteServer;
        private AltTabManager _altTabManager;
        private LiveThumbnailOverlay _liveThumbOverlay;
        private ShellTrayHost _shellTrayHost;
        private UpdateService _updateService;
        private FirebaseAuthService _firebaseAuth;
        private System.Windows.Forms.Timer _runningAppsTimer;
        private string _lastRunningAppsSignature = "";
        private int _runningAppsRefreshPending = 0;
        private volatile System.Diagnostics.Process currentRunningProcess;
        private IntPtr _taskbarIconHandle = IntPtr.Zero; // Tracks the GDI HICON we own to prevent handle leak
        private readonly CancellationTokenSource _appCts = new CancellationTokenSource();
        private int _settingsMonitorActive = 0;
        private int _webViewRecoveryAttempts = 0;
        private int _webViewNavRetryAttempts = 0;
        private int _webViewRecoveryInProgress = 0;
        private volatile bool _isModalDialogOpen = false;
        private const int MaxWebViewRecoveryAttempts = 3;

        private static bool HasRunningProcess(string processName)
        {
            Process[] procs = null;
            try
            {
                procs = System.Diagnostics.Process.GetProcessesByName(processName);
                return procs.Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (procs != null)
                {
                    foreach (var p in procs)
                        try { p?.Dispose(); } catch { }
                }
            }
        }

        // --- Resource Monitor ---
        private System.Windows.Forms.Timer _statsTimer;
        private System.Windows.Forms.Timer _zoomSaveTimer; // Debounce zoom save to avoid rapid disk writes
        private System.Windows.Forms.Timer _warmupTimer;   // Tracked for cleanup on early form close
        private PerformanceCounter _cpuCounter;
        private PerformanceCounter _ramCounter;  // reports Available MBytes
        private float              _totalRamMB;  // physical RAM total — read once
        private PerformanceCounter[] _gpuCounters = Array.Empty<PerformanceCounter>();
        private bool _statsReady = false;
        private bool _pageReady  = false; // true after NavigationCompleted
        private bool _isStatsUpdating = false; // Re-entrancy guard for async stats query
        private string _lastStatsJson = null;

        public class RecentAppItem
        {
            public string url { get; set; }
            public string name { get; set; }
            public string icon { get; set; }
        }

        private List<RecentAppItem> recentAppsList = new List<RecentAppItem>();
        private readonly object recentAppsLock = new object();
        private const int MAX_RECENT_APPS = 10;
        private string recentAppsFile;

        // Cursor hiding fields (only for youtube-folder apps)
        private System.Windows.Forms.Timer cursorIdleTimer;
        private Point lastCursorPosition;
        private DateTime lastCursorMoveTime;
        private bool isCursorHidden = false;
        private bool isYouTubeAppRunning = false;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

        private const byte VK_MENU = 0x12;
        private const uint KEYEVENTF_KEYUP = 0x0002;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [DllImport("user32.dll")]
        private static extern bool SetSystemCursor(IntPtr hcur, uint id);

        [DllImport("user32.dll")]
        private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

        [DllImport("user32.dll")]
        private static extern IntPtr CreateCursor(IntPtr hInst, int xHotSpot, int yHotSpot, int nWidth, int nHeight, byte[] pvANDPlane, byte[] pvXORPlane);

        [DllImport("user32.dll")]
        private static extern IntPtr CopyIcon(IntPtr hIcon);

        [DllImport("user32.dll")]
        private static extern bool DestroyCursor(IntPtr hCursor);

        [DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr hIcon);

        // --- Global Power Command APIs ---
        [DllImport("PowrProf.dll", SetLastError = true)]
        private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        [DllImport("user32.dll")]
        private static extern bool LockWorkStation();

        // Debounce guard: minimum 2 seconds between power actions
        private DateTime _lastPowerActionTime = DateTime.MinValue;
        private readonly object _powerLock = new object();

        private bool TryAcquirePowerAction(string actionName)
        {
            lock (_powerLock)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastPowerActionTime).TotalMilliseconds < 2000)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] {actionName} blocked — duplicate within 2s");
                    return false;
                }
                _lastPowerActionTime = now;
                System.Diagnostics.Debug.WriteLine($"[Power] {actionName} executing at {now:O}");
                return true;
            }
        }

        // For physical RAM total (same source as Task Manager)
        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint  dwLength;
            public uint  dwMemoryLoad;     // same % Task Manager shows
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetFocus(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string lpszWindow);

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        private const uint WM_KEYDOWN = 0x0100;
        private const uint WM_KEYUP   = 0x0101;
        private const ushort VK_F3    = 0x72;

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        private const int GWL_STYLE   = -16;
        private const int GWL_EXSTYLE = -20;
        private const int WS_CAPTION     = 0x00C00000;
        private const int WS_THICKFRAME  = 0x00040000;
        private const int WS_MINIMIZEBOX = 0x00020000;
        private const int WS_MAXIMIZEBOX = 0x00010000;
        private const int WS_SYSMENU     = 0x00080000;
        private const int WS_EX_DLGMODALFRAME = 0x00000001;
        private const int WS_EX_WINDOWEDGE    = 0x00000100;
        private const int WS_EX_CLIENTEDGE    = 0x00000200;
        private const int WS_EX_STATICEDGE    = 0x00020000;
        private static readonly IntPtr HWND_TOP = IntPtr.Zero;
        private static readonly IntPtr HWND_BOTTOM = new IntPtr(1);
        private const uint SWP_FRAMECHANGED = 0x0020;
        private const uint SWP_SHOWWINDOW   = 0x0040;
        private const uint SWP_NOSIZE       = 0x0001;
        private const uint SWP_NOMOVE       = 0x0002;
        private const uint SWP_NOACTIVATE   = 0x0010;

        private const int SW_RESTORE = 9;
        private const int SW_MINIMIZE = 6;
        private const int CURSOR_IDLE_TIMEOUT_MS = 1000;
        private const int CURSOR_CHECK_INTERVAL_MS = 500;
        private const uint SPI_SETCURSORS = 0x0057;

        // All system cursor IDs to replace with blank
        private static readonly uint[] ALL_CURSOR_IDS = {
            32512, // OCR_NORMAL
            32513, // OCR_IBEAM
            32514, // OCR_WAIT
            32515, // OCR_CROSS
            32516, // OCR_UP
            32642, // OCR_SIZENWSE
            32643, // OCR_SIZENESW
            32644, // OCR_SIZEWE
            32645, // OCR_SIZENS
            32646, // OCR_SIZEALL
            32648, // OCR_NO
            32649, // OCR_HAND
            32650  // OCR_APPSTARTING
        };

        // ── COM interfaces for .lnk shortcut resolution ───────────────────────
        // IShellLinkW + IPersistFile are provided by shell32.dll which is always
        // loaded — Explorer.exe does NOT need to be running for these to work.
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellLinkW
        {
            void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszFile,
                         int cchMaxPath, IntPtr pfd, uint fFlags);
            void GetIDList(out IntPtr ppidl);
            void SetIDList(IntPtr pidl);
            void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszName, int cchMaxName);
            void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
            void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszDir, int cchMaxPath);
            void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
            void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszArgs, int cchMaxPath);
            void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
            void GetHotkey(out short pwHotkey);
            void SetHotkey(short wHotkey);
            void GetShowCmd(out int piShowCmd);
            void SetShowCmd(int iShowCmd);
            void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pszIconPath,
                                 int cchIconPath, out int piIcon);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
            void Resolve(IntPtr hwnd, uint fFlags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
        }

        [ComImport, Guid("0000010B-0000-0000-C000-000000000046"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid pClassID);
            int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
        }

        // ShellLink CLSID — new ShellLinkCoClass() → cast to IShellLinkW + IPersistFile
        [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
        private class ShellLinkCoClass { }

        // ── COM interfaces for Windows Settings (ms-settings:) activation ─────
        [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"),
         InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            [PreserveSig]
            int ActivateApplication([In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                                    [In, MarshalAs(UnmanagedType.LPWStr)] string arguments,
                                    [In] uint options,
                                    [Out] out uint processId);

            [PreserveSig]
            int ActivateForFile([In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                                [In] IntPtr itemArray,
                                [In, MarshalAs(UnmanagedType.LPWStr)] string verb,
                                [Out] out uint processId);

            [PreserveSig]
            int ActivateForProtocol([In, MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                                    [In] IntPtr itemArray,
                                    [Out] out uint processId);
        }

        [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
        private class ApplicationActivationManager { }

        [DllImport("ole32.dll")]
        private static extern int CoAllowSetForegroundWindow([MarshalAs(UnmanagedType.IUnknown)] object pUnk, IntPtr lpvReserved);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            [In] ref Guid riid,
            out IntPtr ppv);

        [DllImport("shell32.dll", PreserveSig = true)]
        private static extern int SHCreateShellItemArrayFromShellItem(
            IntPtr psi,
            [In] ref Guid riid,
            out IntPtr ppv);

        private static string DetectAllowedWallpaperExtension(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 12) return null;
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return ".jpg";
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return ".png";
            if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
                bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
                return ".webp";
            return null;
        }

        private static string GetPowerShellExePath()
        {
            string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            return File.Exists(ps) ? ps : "powershell.exe";
        }

        private static string GetSystemToolExePath(string fileName)
        {
            string full = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), fileName);
            return File.Exists(full) ? full : fileName;
        }

        private string GetWebView2BrowserFolder()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string[] portableCandidates =
                {
                    Path.Combine(baseDir, "WebView2Runtime"),
                    Path.Combine(baseDir, "EdgeWebView")
                };
                foreach (string portable in portableCandidates)
                {
                    if (File.Exists(Path.Combine(portable, "msedgewebview2.exe")))
                    {
                        LogLaunch($"Found portable WebView2 Runtime folder: {portable}");
                        return portable;
                    }
                }

                string[] roots =
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
                };

                string[] subPaths =
                {
                    Path.Combine("Microsoft", "EdgeWebView", "Application"),
                    Path.Combine("Microsoft", "Edge", "Application")
                };

                foreach (string subPath in subPaths)
                {
                    string exeName = subPath.Contains("EdgeWebView") ? "msedgewebview2.exe" : "msedge.exe";
                    foreach (string root in roots)
                    {
                        if (string.IsNullOrEmpty(root)) continue;
                        string appDir = Path.Combine(root, subPath);
                        if (!Directory.Exists(appDir)) continue;

                        var versionDirs = Directory.GetDirectories(appDir)
                            .Select(d => Path.GetFileName(d))
                            .Where(name => Version.TryParse(name, out _))
                            .OrderByDescending(name => Version.Parse(name))
                            .ToList();

                        foreach (var ver in versionDirs)
                        {
                            string path = Path.Combine(appDir, ver);
                            if (File.Exists(Path.Combine(path, exeName)))
                            {
                                LogLaunch($"Found WebView2/Edge folder via disk scan: {path}");
                                return path;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogLaunch($"Error scanning disk for browser folder: {ex.Message}");
            }

            LogLaunch("No browser folder found on disk; relying on default registry lookup.");
            return null;
        }

        public MainForm()
        {
            LogLaunch("MainForm constructor started.");

            // ── Prevent white/black flash before WebView2 renders ─────────────
            // The form is visible immediately when set as the Windows shell.
            // Setting a matching dark background here prevents the jarring colour
            // change once the HTML page finishes loading.
            this.BackColor = System.Drawing.Color.FromArgb(12, 13, 18);
            this.DoubleBuffered = true;
            this.ResizeRedraw = false;

            // ── Bootstrap Environment from registry ──────────────────────────
            // When set as the shell, the process environment can be incomplete.
            // Rebuild environment variables (PATH, TEMP, APPDATA, etc.) before anything runs.
            EnsureEnvironmentVariables();

            InitializeComponent();

            // ── WebView2 CreationProperties ───────────────────────────────────
            // Set BEFORE the control is shown so WebView2 uses these when it
            // initializes.  Using CreationProperties (instead of manually calling
            // CoreWebView2Environment.CreateAsync + EnsureCoreWebView2Async(env))
            // avoids the 0x80070490 "Element not found" crash that occurs when the
            // host HWND isn't fully ready for an explicit environment attach.
            string userDataFolder = AppPaths.WebView2DataDir;
            try
            {
                Directory.CreateDirectory(userDataFolder);
            }
            catch { }
            string browserFolder = GetWebView2BrowserFolder();

            // Clear any stale/corrupted shader caches from previous GPU flags
            try
            {
                string grCache = Path.Combine(userDataFolder, "EBWebView", "GrShaderCache");
                if (Directory.Exists(grCache)) Directory.Delete(grCache, true);
                string gpuCache = Path.Combine(userDataFolder, "EBWebView", "GPUPersistentCache");
                if (Directory.Exists(gpuCache)) Directory.Delete(gpuCache, true);
            }
            catch { }

            webView.CreationProperties = new Microsoft.Web.WebView2.WinForms.CoreWebView2CreationProperties
            {
                BrowserExecutableFolder = browserFolder,
                UserDataFolder = userDataFolder,
                AdditionalBrowserArguments = "--disable-smooth-scrolling"
            };
            LogLaunch($"WebView2 CreationProperties set. UDF={userDataFolder}, BrowserFolder={browserFolder ?? "Default"}");

            SetTaskbarIcon();
            recentAppsFile = AppPaths.RecentAppsFile;
            LoadRecentApps();

            try
            {
                _shellTrayHost = new ShellTrayHost();
                _shellTrayHost.OnTrayChanged += PushTrayAppsToWebView;
                if (IsRunningAsWindowsShell() && _shellTrayHost.Start())
                {
                    LogLaunch($"ShellTrayHost started (HWND=0x{_shellTrayHost.Handle.ToInt64():X}) — background tray minimize enabled.");
                }
            }
            catch (Exception ex)
            {
                LogLaunch($"ShellTrayHost init failed (non-critical): {ex.Message}");
            }

            // Prepare cursor idle timer (but don't start — only runs for youtube-folder apps)
            lastCursorPosition = Cursor.Position;
            lastCursorMoveTime = DateTime.Now;

            cursorIdleTimer = new System.Windows.Forms.Timer();
            cursorIdleTimer.Interval = CURSOR_CHECK_INTERVAL_MS;
            cursorIdleTimer.Tick += CursorIdleTimer_Tick;

            LogLaunch("MainForm constructor completed.");
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            // ── Deferred WebView2 initialization ──────────────────────────────
            // MUST be posted via BeginInvoke rather than called directly.
            // When running as the Windows shell, the HWND exists in OnLoad but the
            // Win32 message pump hasn't processed WM_SHOWWINDOW yet — WebView2's
            // CreateCoreWebView2ControllerAsync will fail with 0x80070490
            // ("Element not found") because the host window isn't fully parented.
            // BeginInvoke posts the call onto the message queue so it executes
            // after the first paint cycle, when the HWND is fully live.
            LogLaunch("OnLoad fired — posting InitializeWebView via BeginInvoke.");
            BeginInvoke(new Action(() => InitializeWebView()));
        }

        private async void InitializeWebView()
        {
            LogLaunch("InitializeWebView started.");
            try
            {
                // Auto-launch Volume2.exe if it exists in the startup path and is not disabled in Task Manager Startup
                try
                {
                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    string volume2Path = Path.Combine(baseDir, "Volume2.exe");
                    if (File.Exists(volume2Path))
                    {
                        if (!IsStartupEntryEnabled("Volume2", volume2Path))
                        {
                            LogLaunch("Volume2.exe is disabled in Task Manager Startup (StartupApproved) — skipping auto-launch.");
                        }
                        else
                        {
                            EnsureVolume2Config(baseDir);
                            if (!HasRunningProcess("Volume2"))
                            {
                                LogLaunch("Auto-launching Volume2.exe...");
                                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                                {
                                    FileName = volume2Path,
                                    WorkingDirectory = baseDir,
                                    UseShellExecute = false
                                })?.Dispose();
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    LogLaunch($"Failed to auto-launch Volume2.exe: {ex.Message}");
                }

                // ── Enforce Task Manager StartupApproved in Shell Mode ────────
                // When Windows boots with a custom Shell (explorer.exe not running),
                // userinit.exe executes Run/Startup entries without checking Explorer's
                // StartupApproved disabled flags. Terminate disabled startup apps that
                // userinit launched during shell boot so behavior matches normal Windows.
                if (IsRunningAsWindowsShell())
                {
                    StartStartupApprovedEnforcement();
                }

                // ── Auto-enable Bluetooth when running as the Windows Shell ───
                // When TVKK is set as shell (Explorer not running), Bluetooth may be
                // off at boot. Enable it silently on a background thread so startup
                // is never blocked. Works without any third-party drivers or tools.
                if (IsRunningAsWindowsShell())
                {
                    _ = Task.Run(() =>
                    {
                        EnsureShellAppRuntimeRunning();
                        try
                        {
                            LogLaunch("Shell mode detected — attempting to enable Bluetooth...");
                            // Use PowerShell to enable the Bluetooth radio via WMI
                            // This works on Windows 10/11 without needing devcon or admin tools
                            var psi = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = GetPowerShellExePath(),
                                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -Command " +
                                    "\"$btAdapter = Get-PnpDevice -Class Bluetooth -ErrorAction SilentlyContinue | " +
                                    "Where-Object { $_.Status -eq 'Error' -or $_.Status -eq 'Degraded' -or $_.Status -eq 'Unknown' }; " +
                                    "if ($btAdapter) { $btAdapter | Enable-PnpDevice -Confirm:$false -ErrorAction SilentlyContinue }; " +
                                    "$radio = [Windows.Devices.Radios.Radio]::GetRadiosAsync().GetAwaiter().GetResult() | " +
                                    "Where-Object { $_.Kind -eq [Windows.Devices.Radios.RadioKind]::Bluetooth }; " +
                                    "if ($radio) { $radio | ForEach-Object { $_.SetStateAsync([Windows.Devices.Radios.RadioState]::On).GetAwaiter().GetResult() } }\"",
                                UseShellExecute = false,
                                CreateNoWindow = true,
                                RedirectStandardOutput = false,
                                RedirectStandardError = false
                            };
                            using (var proc = System.Diagnostics.Process.Start(psi))
                            {
                                if (proc == null)
                                {
                                    LogLaunch("Bluetooth enable attempt failed to start PowerShell process.");
                                }
                                else if (proc.WaitForExit(8000))
                                {
                                    LogLaunch($"Bluetooth enable attempt finished (exit code: {proc.ExitCode}).");
                                }
                                else
                                {
                                    LogLaunch("Bluetooth enable attempt timed out after 8s; continuing startup.");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            LogLaunch($"Bluetooth auto-enable failed (non-critical): {ex.Message}");
                        }
                    });
                }

                // ── Auto-enable Mobile Hotspot when the launcher boots ────────
                // Uses portable relative path to wifi\wqc.exe --ensure-hotspot (with a
                // PowerShell WinRT fallback if wqc.exe is missing), with no hardcoded paths.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string wqcBootPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "wifi", "wqc.exe");
                        if (File.Exists(wqcBootPath))
                        {
                            LogLaunch("Launcher boot — ensuring Mobile Hotspot is turned on via wqc.exe...");
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = wqcBootPath,
                                Arguments = "--ensure-hotspot",
                                WorkingDirectory = Path.GetDirectoryName(wqcBootPath),
                                UseShellExecute = false,
                                CreateNoWindow = true
                            })?.Dispose();
                            return;
                        }

                        // Portable fallback if wifi\wqc.exe is absent: retry up to 120s for a tetherable profile
                        LogLaunch("Launcher boot — wqc.exe not found; ensuring Mobile Hotspot via WinRT...");
                        for (int attempt = 0; attempt < 40 && !_appCts.IsCancellationRequested; attempt++)
                        {
                            var hsPsi = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = GetPowerShellExePath(),
                                Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -Command " +
                                    "\"$null=[Windows.Networking.Connectivity.NetworkInformation,Windows.Networking,ContentType=WindowsRuntime];" +
                                    "$null=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager,Windows.Networking,ContentType=WindowsRuntime];" +
                                    "$m=$null;$mcap='';$cands=@();$inet=[Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile();" +
                                    "if($inet){$cands+=$inet};$cands+=[Windows.Networking.Connectivity.NetworkInformation]::GetConnectionProfiles();" +
                                    "foreach($p in $cands){if(-not $p){continue};try{$cap=[string][Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($p);$tm=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($p);if($tm){if(-not $m){$m=$tm;$mcap=$cap};if($cap -eq 'Enabled'){$m=$tm;$mcap=$cap;break}}}catch{}};" +
                                    "if(-not $m){exit 2};" +
                                    "if($mcap -ne 'Enabled'){exit 3};" +
                                    "if($m.TetheringOperationalState -eq 'On'){exit 0};" +
                                    "Add-Type -AssemblyName System.Runtime.WindowsRuntime;" +
                                    "$asTaskGeneric=([System.WindowsRuntimeSystemExtensions].GetMethods()|Where-Object{$_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'})[0];" +
                                    "$t=$asTaskGeneric.MakeGenericMethod([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult]).Invoke($null,@($m.StartTetheringAsync()));" +
                                    "$null=$t.Wait(12000);" +
                                    "if($t.IsCompleted -and -not $t.IsFaulted -and ($t.Result.Status -eq 'Success' -or $t.Result.Status -eq 'OperationInProgress')){Start-Sleep -Milliseconds 1500;if($m.TetheringOperationalState -eq 'On'){exit 0}};exit 1\"",
                                UseShellExecute = false,
                                CreateNoWindow = true
                            };
                            using (var proc = System.Diagnostics.Process.Start(hsPsi))
                            {
                                bool exited = proc != null && proc.WaitForExit(15000);
                                if (exited && proc.ExitCode == 0)
                                {
                                    LogLaunch("Launcher boot — Mobile Hotspot verified active.");
                                    return;
                                }
                                if (exited && proc.ExitCode == 3)
                                {
                                    LogLaunch("Launcher boot — Host lacks Mobile Hotspot capability; sticking with Wi-Fi.");
                                    return;
                                }
                            }
                            await Task.Delay(3000, _appCts.Token);
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch (Exception ex)
                    {
                        LogLaunch($"Hotspot auto-enable failed (non-critical): {ex.Message}");
                    }
                });

                // Set zoom settings file paths for both themes (persisted in AppPaths.DataRoot)
                zoomSettingsFileDark = AppPaths.ZoomSettingsDarkFile;
                zoomSettingsFileLight = AppPaths.ZoomSettingsLightFile;

                // Initialize Velopack auto-updater
                _updateService = new UpdateService(
                    payload =>
                    {
                        try
                        {
                            string json = JsonSerializer.Serialize(payload);
                            if (!this.IsDisposed && this.IsHandleCreated)
                            {
                                this.BeginInvoke(new Action(() =>
                                {
                                    try
                                    {
                                        webView?.CoreWebView2?.ExecuteScriptAsync(
                                            $"if (window.onUpdateStatus) window.onUpdateStatus({json});");
                                    }
                                    catch { }
                                }));
                            }
                        }
                        catch { }
                    },
                    PrepareForUpdateExit);

                // Initialize Firebase Gmail Account service
                _firebaseAuth = new FirebaseAuthService(
                    payload =>
                    {
                        try
                        {
                            string json = JsonSerializer.Serialize(payload);
                            if (!this.IsDisposed && this.IsHandleCreated)
                            {
                                this.BeginInvoke(new Action(() =>
                                {
                                    try
                                    {
                                        webView?.CoreWebView2?.ExecuteScriptAsync(
                                            $"if (window.onFirebaseAuthStatus) window.onFirebaseAuthStatus({json});");
                                    }
                                    catch { }
                                }));
                            }
                        }
                        catch { }
                    },
                    () =>
                    {
                        try
                        {
                            if (!this.IsDisposed && this.IsHandleCreated)
                                this.BeginInvoke(new Action(() => RegainFocus()));
                        }
                        catch { }
                    });

                // Load saved zoom level
                LoadZoomSettings();
                LogLaunch($"Zoom settings loaded: dark={zoomSettingsFileDark}, light={zoomSettingsFileLight}, factor={savedZoomFactor}");

                // Force handle creation on the webView control itself
                _ = webView.Handle;

                // ── Initialize WebView2 via EnsureCoreWebView2Async() with NO args (with early-boot retry) ──
                // CreationProperties (UDF + browser flags) were already set in the constructor.
                // During early Windows shell boot, DWM / window handle compositing may take a moment to settle,
                // so we retry up to 10 times with 500ms backoff if 0x80070490 (Element not found) occurs.
                LogLaunch("Running EnsureCoreWebView2Async (using CreationProperties)...");
                int retryCount = 0;
                const int maxRetries = 10;
                while (true)
                {
                    try
                    {
                        await webView.EnsureCoreWebView2Async();
                        LogLaunch("EnsureCoreWebView2Async completed.");
                        break;
                    }
                    catch (Exception ex) when (retryCount < maxRetries)
                    {
                        retryCount++;
                        LogLaunch($"EnsureCoreWebView2Async attempt {retryCount} failed ({ex.Message}). Retrying in 500ms...");
                        await Task.Delay(500);
                    }
                }

                // Register ProcessFailed event on CoreWebView2 with controlled auto-recovery
                webView.CoreWebView2.ProcessFailed += (s, e) =>
                {
                    string err = $"WebView2 Process Event: {e.ProcessFailedKind}";
                    LogLaunch(err);
                    if (_appCts.IsCancellationRequested || this.IsDisposed) return;

                    if (e.ProcessFailedKind == Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.BrowserProcessExited)
                    {
                        LogCrash("WebViewBrowserProcessFailed", err);
                        ScheduleWebViewRecovery(recreateControl: true, reason: err);
                    }
                    else if (e.ProcessFailedKind == Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.RenderProcessExited ||
                             e.ProcessFailedKind == Microsoft.Web.WebView2.Core.CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                    {
                        LogCrash("WebViewRenderProcessFailed", err);
                        ScheduleWebViewRecovery(recreateControl: false, reason: err);
                    }
                };

                // Keep the WebView background dark — eliminates white blink between
                // navigation events (important both at startup and on page reloads).
                webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(12, 13, 18);

                // Optimize memory usage for background/launcher apps
                webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
                webView.CoreWebView2.Settings.IsStatusBarEnabled = false;

                // Subscribe to zoom change event
                webView.ZoomFactorChanged += WebView_ZoomFactorChanged;

                // Init zoom-save debounce timer — commits to disk 300 ms after the last zoom change
                _zoomSaveTimer = new System.Windows.Forms.Timer { Interval = 300 };
                _zoomSaveTimer.Tick += (s, e) =>
                {
                    _zoomSaveTimer.Stop();
                    if (webView?.CoreWebView2 != null)
                    {
                        SaveZoomSettings(webView.ZoomFactor);
                        UpdateJavaScriptZoom(webView.ZoomFactor);
                    }
                };

                // Subscribe to web messages from JavaScript
                webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;

                // Initialize and start remote control server
                try
                {
                    LogLaunch("Starting remote control server...");
                    remoteServer = new RemoteControlServer();
                    remoteServer.OnCommandReceived += RemoteServer_OnCommandReceived;
                    remoteServer.OnLaunchReceived += RemoteServer_OnLaunchReceived;
                    remoteServer.OnGetApps += RemoteServer_OnGetApps;
                    // When remote trackpad moves, show the cursor in both OS and WebView2.
                    remoteServer.OnTrackpadMoved += () =>
                    {
                        this.BeginInvoke(new Action(() =>
                        {
                            // If YouTube cursor-hiding swapped system cursors out, restore them.
                            if (isCursorHidden) RestoreSystemCursor();
                            // Tell the WebView2 frontend to remove its hide-cursor CSS class.
                            webView?.CoreWebView2?.ExecuteScriptAsync(
                                "if (window.activateMouseCursor) window.activateMouseCursor();");
                        }));
                    };
                    remoteServer.OnIpAddressChanged += (ipUrl, hostUrl) =>
                    {
                        void Act()
                        {
                            LogLaunch($"Remote server IP address changed -> {ipUrl} ({hostUrl})");
                            string ipJson = JsonSerializer.Serialize(ipUrl ?? "");
                            string hostJson = JsonSerializer.Serialize(hostUrl ?? "");
                            webView?.CoreWebView2?.ExecuteScriptAsync(
                                $"if (window.setRemoteControlInfo) window.setRemoteControlInfo({ipJson}, {hostJson});");
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };
                    remoteServer.Start();
                    LogLaunch($"Remote control server started at: {remoteServer.ServerUrl} ({remoteServer.HostnameUrl})");
                }
                catch (Exception ex)
                {
                    LogLaunch($"Failed to start remote server: {ex.Message}");
                }

                // Know when the page is fully loaded (so stats script is ready and URL can be set)
                var capturedServer = remoteServer;
                webView.CoreWebView2.NavigationCompleted += async (s, e) => 
                { 
                    if (!e.IsSuccess)
                    {
                        if (_appCts.IsCancellationRequested || this.IsDisposed) return;
                        string err = $"WebView2 Navigation Failed!\nError Status: {e.WebErrorStatus}\nSource: {webView.Source}";
                        LogLaunch($"CRITICAL: {err}");
                        LogCrash("WebViewNavigationFailed", err);

                        if (e.WebErrorStatus == CoreWebView2WebErrorStatus.ConnectionAborted &&
                            _webViewNavRetryAttempts < MaxWebViewRecoveryAttempts)
                        {
                            _webViewNavRetryAttempts++;
                            int delayMs = 400 * _webViewNavRetryAttempts;
                            LogLaunch($"Retrying WebView2 navigation ({_webViewNavRetryAttempts}/{MaxWebViewRecoveryAttempts}) in {delayMs}ms...");
                            await Task.Delay(delayMs);
                            if (!_appCts.IsCancellationRequested && !this.IsDisposed && webView?.CoreWebView2 != null)
                            {
                                try
                                {
                                    string retryHtml = Path.Combine(Application.StartupPath, "tvkk.html");
                                    if (File.Exists(retryHtml))
                                        webView.Source = new Uri(retryHtml);
                                }
                                catch { }
                            }
                            return;
                        }

                        MessageBox.Show(err, "WebView2 Navigation Failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    else
                    {
                        LogLaunch($"WebView2 Navigation Completed successfully. Source: {webView.Source}");
                        _pageReady = true;
                        _webViewRecoveryAttempts = 0;
                        _webViewNavRetryAttempts = 0;
                        string defaultUserJson = JsonSerializer.Serialize(Environment.UserName);
                        await webView.CoreWebView2.ExecuteScriptAsync(
                            $"if (window.setDefaultUser) window.setDefaultUser({defaultUserJson});");
                        if (capturedServer != null)
                        {
                            capturedServer.RefreshIpAddress();
                            string ipJson = JsonSerializer.Serialize(capturedServer.ServerUrl ?? "");
                            string hostJson = JsonSerializer.Serialize(capturedServer.HostnameUrl ?? "");
                            string pairJson = JsonSerializer.Serialize(capturedServer.GetPairPayload() ?? "");
                            await webView.CoreWebView2.ExecuteScriptAsync(
                                $"if (window.setRemoteControlInfo) window.setRemoteControlInfo({ipJson}, {hostJson}, {pairJson});");
                        }
                        AutoDetectAndPinDefaultApps();
                        SendRunningAppsToWebView(force: true);
                        StartRunningAppsMonitor();

                        // Close any temporary %TEMP% update splash screen now that the updated shell is live
                        UpdateService.SignalSplashClose();

                        // Push updater, wallpapers, battery, and Firebase account state immediately
                        _updateService?.PushInitialStatus();
                        _firebaseAuth?.PushStatus();
                        PushWallpapersToWebView();
                        PushBatteryStatusNow();
                        _shellTrayHost?.BroadcastTaskbarCreated();
                        PushTrayAppsToWebView();
                        _ = Task.Delay(8000).ContinueWith(_ =>
                        {
                            try { _updateService?.CheckForUpdatesAsync(silentIfUpToDate: true); } catch { }
                        });

                        // Ensure WebView2 receives keyboard/D-pad focus immediately on startup
                        // without requiring an initial mouse click (especially in Shell/Console mode
                        // where Winlogon / Volume2 / startup apps may hold foreground lock).
                        RegainFocus();
                        foreach (int delayMs in new[] { 350, 900, 1800, 3000, 5000, 8000 })
                        {
                            _ = Task.Delay(delayMs).ContinueWith(_ =>
                            {
                                try
                                {
                                    if (!this.IsDisposed && this.IsHandleCreated)
                                    {
                                        this.BeginInvoke(new Action(() =>
                                        {
                                            bool switcherActive = _altTabManager?.IsSwitcherActive == true;
                                            if (_pageReady && this.Visible && !switcherActive &&
                                                (currentRunningProcess == null || currentRunningProcess.HasExited))
                                            {
                                                if (GetForegroundWindow() != this.Handle)
                                                {
                                                    RegainFocus();
                                                }
                                                else
                                                {
                                                    FocusWebViewForKeyboard();
                                                }
                                            }
                                        }));
                                    }
                                }
                                catch { }
                            });
                        }
                    }
                };

                // Initialize Alt+Tab Manager for global switcher
                try
                {
                    _altTabManager = new AltTabManager(this.Handle);
                    _liveThumbOverlay = new LiveThumbnailOverlay();
                    _altTabManager.OnShowSwitcher += (json, idx) =>
                    {
                        void Act()
                        {
                            this.TopMost = true;
                            this.BringToFront();
                            SetForegroundWindow(this.Handle);
                            webView?.CoreWebView2?.ExecuteScriptAsync($"if(window.showAltTab) window.showAltTab({json}, {idx});");
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };

                    _altTabManager.OnCycleSwitcher += (dir) =>
                    {
                        void Act()
                        {
                            webView?.CoreWebView2?.ExecuteScriptAsync($"if(window.cycleAltTab) window.cycleAltTab({dir});");
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };

                    _altTabManager.OnConfirmSwitcher += () =>
                    {
                        void Act()
                        {
                            _liveThumbOverlay?.HideOverlay();
                            this.TopMost = false;
                            webView?.CoreWebView2?.ExecuteScriptAsync("if(window.confirmAltTab) window.confirmAltTab();");
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };

                    _altTabManager.OnCancelSwitcher += () =>
                    {
                        void Act()
                        {
                            _liveThumbOverlay?.HideOverlay();
                            this.TopMost = false;
                            webView?.CoreWebView2?.ExecuteScriptAsync("if(window.hideAltTab) window.hideAltTab();");
                            RegainFocus();
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };

                    _altTabManager.OnCloseActiveWindow += () =>
                    {
                        void Act()
                        {
                            webView?.CoreWebView2?.ExecuteScriptAsync("if(window.closeActiveAltTabWindow) window.closeActiveAltTabWindow();");
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };

                    _altTabManager.OnUpdateThumbnails += (updateJson) =>
                    {
                        void Act()
                        {
                            // updateJson is {idx:N, thumb:"data:image/jpeg;base64,..."}
                            // Escape for JS string literal — thumb is already base64 (no quotes/backslashes)
                            webView?.CoreWebView2?.ExecuteScriptAsync($"if(window.applyAltTabThumbnail) window.applyAltTabThumbnail({updateJson});");
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };

                    _altTabManager.OnTabFocusRunningApps += () =>
                    {
                        void Act()
                        {
                            webView?.CoreWebView2?.ExecuteScriptAsync("if(window.focusRunningAppsFromTab) window.focusRunningAppsFromTab();");
                        }
                        if (this.InvokeRequired) this.BeginInvoke(new Action(Act)); else Act();
                    };

                    LogLaunch("AltTabManager initialized successfully.");
                }
                catch (Exception ex)
                {
                    LogLaunch($"Failed to initialize AltTabManager: {ex.Message}");
                }

                // Apply saved zoom factor
                webView.ZoomFactor = savedZoomFactor;

                // Navigate to the HTML file
                string htmlPath = Path.Combine(Application.StartupPath, "tvkk.html");
                LogLaunch($"Checking HTML file path: {htmlPath}");
                if (File.Exists(htmlPath))
                {
                    LogLaunch("HTML file found. Starting navigation...");
                    webView.Source = new Uri(htmlPath);
                }
                else
                {
                    throw new FileNotFoundException($"HTML file not found: {htmlPath}");
                }

                // Start real system resource monitoring
                LogLaunch("Initializing stats monitor...");
                InitStatsMonitor();
                LogLaunch("Stats monitor initialized.");
            }
            catch (Exception ex)
            {
                LogLaunch($"CRITICAL: InitializeWebView threw exception: {ex.Message}\n{ex.StackTrace}");
                LogCrash("InitializeWebViewException", ex.ToString());

                bool isShell = IsRunningAsWindowsShell();
                string errorMsg = $"Failed to initialize TVKK launcher.\n\nError: {ex.Message}\n\n";
                if (isShell)
                {
                    errorMsg += "This application is running as the Windows Shell. Would you like to launch Windows Explorer (explorer.exe) to restore your desktop?";
                    DialogResult res = MessageBox.Show(errorMsg, "Initialization Failure", MessageBoxButtons.YesNo, MessageBoxIcon.Error);
                    if (res == DialogResult.Yes)
                    {
                        try
                        {
                            LogLaunch("Launching Explorer.exe due to critical initialization error in shell mode...");
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                                UseShellExecute = true
                            });
                        }
                        catch (Exception exExpl)
                        {
                            LogLaunch($"Failed to launch explorer: {exExpl.Message}");
                        }
                        Environment.Exit(1);
                    }
                }
                else
                {
                    MessageBox.Show(errorMsg, "Initialization Failure", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void RemoteServer_OnCommandReceived(string command)
        {
            // Power commands must execute regardless of WebView state.
            // They use direct Windows APIs and do not need the UI thread or WebView.
            if (command == "shutdown")  { HandleShutdown();  return; }
            if (command == "restart")   { HandleRestart();   return; }
            if (command == "sleep")     { HandleSleep();     return; }
            if (command == "hibernate") { HandleHibernate(); return; }
            if (command == "lock")      { HandleLock();      return; }
            if (command == "alttab" || command == "task_switcher" || command == "switch")
            {
                _altTabManager?.TriggerOpenSwitcher(1);
                return;
            }

            // All other commands need the WebView to be ready
            if (webView?.CoreWebView2 == null) return;
            this.BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (command == "zoom_in")
                    {
                        ApplyZoomDelta(ZoomStep);
                    }
                    else if (command == "zoom_out")
                    {
                        ApplyZoomDelta(-ZoomStep);
                    }
                    else if (command == "zoom_reset")
                    {
                        ResetZoom();
                    }
                    else if (command == "home")
                    {
                        try
                        {
                            if (currentRunningProcess != null && !currentRunningProcess.HasExited)
                            {
                                if (!currentRunningProcess.CloseMainWindow())
                                {
                                    currentRunningProcess.Kill();
                                }
                                currentRunningProcess = null;
                            }
                        }
                        catch { }

                        RegainFocus();
                        await webView.CoreWebView2.ExecuteScriptAsync("if (window.handleRemoteCommand) window.handleRemoteCommand('home');");
                    }
                    else if (command.StartsWith("type:"))
                    {
                        string textToType = command.Substring(5);
                        RemoteControlServer.InjectUnicodeText(textToType);
                    }
                    else
                    {
                        string cmdJson = JsonSerializer.Serialize(command ?? "");
                        await webView.CoreWebView2.ExecuteScriptAsync($"if (window.handleRemoteCommand) window.handleRemoteCommand({cmdJson});");
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error executing remote command '{command}': {ex.Message}");
                }
            }));
        }

        private void RemoteServer_OnLaunchReceived(string path)
        {
            this.BeginInvoke(new Action(() =>
            {
                try
                {
                    HandleLaunch(path);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Error launching app from remote: {ex.Message}");
                }
            }));
        }

        private async Task<string> RemoteServer_OnGetApps()
        {
            string BuildFallbackJson()
            {
                lock (recentAppsLock)
                {
                    return $"{{\"customApps\":[],\"recentApps\":{System.Text.Json.JsonSerializer.Serialize(recentAppsList)}}}";
                }
            }

            if (this.IsDisposed || !this.IsHandleCreated || webView == null)
            {
                return BuildFallbackJson();
            }

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            this.BeginInvoke(new Action(async () =>
            {
                try
                {
                    if (webView?.CoreWebView2 == null)
                    {
                        tcs.TrySetResult(BuildFallbackJson());
                        return;
                    }

                    string escapedJson = await webView.CoreWebView2.ExecuteScriptAsync("if (window.getAppsForRemote) window.getAppsForRemote(); else null;");
                    string customAppsRaw = "[]";
                    if (!string.IsNullOrEmpty(escapedJson) && escapedJson != "null" && escapedJson != "\"null\"")
                    {
                        string fullJson = escapedJson.TrimStart().StartsWith("\"")
                            ? System.Text.Json.JsonSerializer.Deserialize<string>(escapedJson)
                            : escapedJson;

                        if (!string.IsNullOrEmpty(fullJson) && fullJson != "null")
                        {
                            using (var doc = System.Text.Json.JsonDocument.Parse(fullJson))
                            {
                                if (doc.RootElement.TryGetProperty("customApps", out var customAppsEl))
                                {
                                    customAppsRaw = customAppsEl.GetRawText();
                                }
                            }
                        }
                    }

                    string freshRecentApps = "[]";
                    lock (recentAppsLock)
                    {
                        freshRecentApps = System.Text.Json.JsonSerializer.Serialize(recentAppsList);
                    }

                    string combinedJson = $"{{\"customApps\":{customAppsRaw},\"recentApps\":{freshRecentApps}}}";
                    tcs.TrySetResult(combinedJson);
                }
                catch (Exception ex)
                {
                    LogLaunch($"Error getting apps for remote: {ex.Message}");
                    tcs.TrySetResult(BuildFallbackJson());
                }
            }));

            try
            {
                return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return BuildFallbackJson();
            }
        }

        private void CoreWebView2_WebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string message = e.TryGetWebMessageAsString();

            if (message == "select_file")
            {
                HandleFileSelection();
            }
            else if (message == "shutdown")
            {
                HandleShutdown();
            }
            else if (message == "restart")
            {
                HandleRestart();
            }
            else if (message == "sleep")
            {
                HandleSleep();
            }
            else if (message == "hibernate")
            {
                HandleHibernate();
            }
            else if (message == "lock")
            {
                HandleLock();
            }
            else if (message == "switch_desktop_mode")
            {
                HandleSwitchToDesktopMode();
            }
            else if (message == "switch_console_mode")
            {
                HandleSwitchToConsoleMode();
            }
            else if (message == "reset_settings")
            {
                HandleResetSettings();
            }
            else if (message == "zoom_in")
            {
                ApplyZoomDelta(ZoomStep);
            }
            else if (message == "zoom_out")
            {
                ApplyZoomDelta(-ZoomStep);
            }
            else if (message == "zoom_reset")
            {
                ResetZoom();
            }
            else if (message.StartsWith("theme:"))
            {
                string theme = message.Substring("theme:".Length).Trim().ToLower();
                if (theme == "light" || theme == "dark")
                {
                    currentTheme = theme;
                    LoadZoomSettings();
                    webView.ZoomFactor = savedZoomFactor;
                    UpdateJavaScriptZoom(savedZoomFactor);
                }
            }
            else if (message.StartsWith("launch:"))
            {
                string path = message.Substring(7);
                HandleLaunch(path);
            }
            else if (message == "regain_focus")
            {
                RegainFocus();
            }
            else if (message == "launch_bqc" || message == "bqc" || message == "bluetooth")
            {
                LaunchBQC();
            }
            else if (message == "launch_wifi" || message == "wifi")
            {
                LaunchWifi();
            }
            else if (message.StartsWith("activate_window:"))
            {
                string hWndStr = message.Substring("activate_window:".Length);
                _altTabManager?.ConfirmSelection(hWndStr);
            }
            else if (message.StartsWith("close_window:"))
            {
                string hWndStr = message.Substring("close_window:".Length);
                _altTabManager?.CloseTargetWindow(hWndStr);
                _ = Task.Delay(300).ContinueWith(_ => SendRunningAppsToWebView(force: true));
            }
            else if (message == "get_running_apps")
            {
                SendRunningAppsToWebView(force: true);
            }
            else if (message == "cancel_alttab")
            {
                _liveThumbOverlay?.HideOverlay();
                _altTabManager?.CancelSelection();
            }
            else if (message == "alttab_hide")
            {
                _liveThumbOverlay?.HideOverlay();
            }
            else if (message.StartsWith("alttab_rects:", StringComparison.Ordinal))
            {
                string raw = message.Substring("alttab_rects:".Length);
                UpdateLiveAltTabOverlay(raw);
            }
            else if (message == "alttab")
            {
                _altTabManager?.TriggerOpenSwitcher(1);
            }
            else if (message == "get_tray_apps")
            {
                PushTrayAppsToWebView();
            }
            else if (message.StartsWith("exit_tray_app:", StringComparison.Ordinal))
            {
                string payload = message.Substring("exit_tray_app:".Length);
                string[] parts = payload.Split('|');
                if (parts.Length >= 2 && long.TryParse(parts[0], out long hwndVal) && uint.TryParse(parts[1], out uint uidVal))
                {
                    uint pidVal = (parts.Length >= 3 && uint.TryParse(parts[2], out uint p)) ? p : 0;
                    _shellTrayHost?.ExitTrayApp(hwndVal, uidVal, pidVal);
                }
            }
            else if (message.StartsWith("activate_tray_app:", StringComparison.Ordinal) ||
                     message.StartsWith("menu_tray_app:", StringComparison.Ordinal))
            {
                bool rightClick = message.StartsWith("menu_tray_app:", StringComparison.Ordinal);
                string payload = message.Substring(rightClick ? "menu_tray_app:".Length : "activate_tray_app:".Length);
                string[] parts = payload.Split('|');
                if (parts.Length == 2 && long.TryParse(parts[0], out long hwndVal) && uint.TryParse(parts[1], out uint uidVal))
                {
                    _shellTrayHost?.ActivateTrayApp(hwndVal, uidVal, rightClick);
                }
            }
            else if (message == "get_remote_url")
            {
                remoteServer?.RefreshIpAddress();
                string ipUrl = remoteServer?.ServerUrl ?? "";
                string hostUrl = remoteServer?.HostnameUrl ?? "";
                string pairPayload = remoteServer?.GetPairPayload() ?? ipUrl;
                string ipJson = JsonSerializer.Serialize(ipUrl);
                string hostJson = JsonSerializer.Serialize(hostUrl);
                string pairJson = JsonSerializer.Serialize(pairPayload);
                webView?.CoreWebView2?.ExecuteScriptAsync(
                    $"if (window.setRemoteControlInfo) window.setRemoteControlInfo({ipJson}, {hostJson}, {pairJson});");
            }
            else if (message == "scan_programs")
            {
                HandleScanPrograms();
            }
            else if (message == "get_pinned_apps")
            {
                AutoDetectAndPinDefaultApps();
            }
            else if (message == "get_update_status")
            {
                _updateService?.PushInitialStatus();
            }
            else if (message == "check_updates")
            {
                _ = _updateService?.CheckForUpdatesAsync(silentIfUpToDate: false);
            }
            else if (message == "download_update")
            {
                _ = _updateService?.DownloadPendingUpdateAsync();
            }
            else if (message == "apply_update")
            {
                _updateService?.ApplyPendingUpdateAndRestart();
            }
            else if (message == "launch_game_mode")
            {
                _ = LaunchOrInstallPlayniteAsync();
            }
            else if (message == "get_firebase_account")
            {
                _firebaseAuth?.PushStatus();
            }
            else if (message == "firebase_google_signin")
            {
                _ = _firebaseAuth?.StartGoogleSignInAsync("signin");
            }
            else if (message.StartsWith("firebase_get_reset_quota:", StringComparison.Ordinal))
            {
                string raw = message.Substring("firebase_get_reset_quota:".Length).Trim();
                string profileId = "";
                string email = "";
                string uid = "";
                if (raw.StartsWith("{"))
                {
                    try
                    {
                        using (var doc = JsonDocument.Parse(raw))
                        {
                            profileId = doc.RootElement.TryGetProperty("profileId", out var pProp) ? (pProp.GetString() ?? "").Trim() : "";
                            email = doc.RootElement.TryGetProperty("email", out var eProp) ? (eProp.GetString() ?? "").Trim() : "";
                            uid = doc.RootElement.TryGetProperty("uid", out var uProp) ? (uProp.GetString() ?? "").Trim() : "";
                        }
                    }
                    catch { }
                }
                _firebaseAuth?.PushResetQuota(profileId, email, uid);
            }
            else if (message.StartsWith("firebase_google_reset_verify:", StringComparison.Ordinal))
            {
                string raw = message.Substring("firebase_google_reset_verify:".Length).Trim();
                string hint = raw;
                string expectedUid = null;
                string profileId = null;
                if (raw.StartsWith("{"))
                {
                    try
                    {
                        using (var doc = JsonDocument.Parse(raw))
                        {
                            hint = doc.RootElement.TryGetProperty("email", out var eProp) ? (eProp.GetString() ?? "").Trim() : "";
                            expectedUid = doc.RootElement.TryGetProperty("uid", out var uProp) ? (uProp.GetString() ?? "").Trim() : null;
                            profileId = doc.RootElement.TryGetProperty("profileId", out var pProp) ? (pProp.GetString() ?? "").Trim() : null;
                        }
                    }
                    catch { }
                }
                _ = _firebaseAuth?.StartGoogleSignInAsync("reset_verify", hint, expectedUid, profileId);
            }
            else if (message == "firebase_cancel_auth")
            {
                _firebaseAuth?.CancelPendingAuth();
            }
            else if (message == "firebase_signout")
            {
                _firebaseAuth?.SignOut();
            }
            else if (message.StartsWith("firebase_save_config:", StringComparison.Ordinal))
            {
                string cfgJson = message.Substring("firebase_save_config:".Length);
                bool saved = _firebaseAuth != null && _firebaseAuth.SaveConfig(cfgJson);
                if (!saved)
                {
                    _firebaseAuth?.PushStatus("error", "Invalid Firebase config. Include apiKey and clientId.");
                }
            }
            else if (message == "get_wallpapers")
            {
                PushWallpapersToWebView();
            }
            else if (message.StartsWith("save_wallpaper:"))
            {
                Task.Run(() =>
                {
                    try
                    {
                        string payload = message.Substring("save_wallpaper:".Length);
                        string themeSubfolder = "";
                        if (payload.StartsWith("dark:"))
                        {
                            themeSubfolder = "dark mode";
                            payload = payload.Substring(5);
                        }
                        else if (payload.StartsWith("light:"))
                        {
                            themeSubfolder = "light mode";
                            payload = payload.Substring(6);
                        }

                        int commaIndex = payload.IndexOf(',');
                        if (commaIndex >= 0)
                        {
                            payload = payload.Substring(commaIndex + 1);
                        }

                        // Guard against oversized payloads (~25 MB decoded max)
                        if (payload.Length > 34_000_000) return;
                        byte[] imageBytes = Convert.FromBase64String(payload);
                        if (imageBytes.Length > 25 * 1024 * 1024) return;

                        string ext = DetectAllowedWallpaperExtension(imageBytes);
                        if (ext == null)
                        {
                            LogLaunch("Blocked save_wallpaper with unrecognized image format.");
                            return;
                        }

                        string customDir = AppPaths.CustomWallpapersDir;
                        if (!string.IsNullOrEmpty(themeSubfolder))
                        {
                            customDir = Path.Combine(customDir, themeSubfolder);
                        }
                        if (!Directory.Exists(customDir)) Directory.CreateDirectory(customDir);
                        
                        string fileName = "custom_wall_" + Guid.NewGuid().ToString("N") + ext;
                        string filePath = Path.Combine(customDir, fileName);
                        File.WriteAllBytes(filePath, imageBytes);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Failed to save wallpaper: {ex.Message}");
                    }
                });
            }
            else if (message.StartsWith("delete_wallpaper:"))
            {
                Task.Run(() =>
                {
                    try
                    {
                        string raw = Uri.UnescapeDataString(message.Substring("delete_wallpaper:".Length));
                        if (string.IsNullOrWhiteSpace(raw)) return;

                        if (raw.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                        {
                            string filePath = Path.GetFullPath(new Uri(raw).LocalPath);
                            string customRoot = Path.GetFullPath(AppPaths.CustomWallpapersDir)
                                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                            if (filePath.StartsWith(customRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(filePath))
                            {
                                File.Delete(filePath);
                            }
                            return;
                        }

                        string relPath = raw.Replace('/', Path.DirectorySeparatorChar)
                            .TrimStart(Path.DirectorySeparatorChar);
                        string assetsRoot = Path.GetFullPath(Path.Combine(Application.StartupPath, "assets"))
                            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        string targetPath = Path.GetFullPath(Path.Combine(Application.StartupPath, relPath));

                        if (targetPath.StartsWith(assetsRoot, StringComparison.OrdinalIgnoreCase) && File.Exists(targetPath))
                        {
                            File.Delete(targetPath);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Failed to delete wallpaper: {ex.Message}");
                    }
                });
            }
        }

        // ── Real system stats: PerformanceCounter → WebView ──────────────────────
        private void InitStatsMonitor()
        {
            // CPU counter
            try
            {
                _cpuCounter = new PerformanceCounter("Processor Information", "% Processor Utility", "_Total", true);
                _cpuCounter.NextValue(); // first call always returns 0 — discard
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"CPU counter init failed: {ex.Message}");
                _cpuCounter = null;
            }

            // RAM: use lightweight GlobalMemoryStatusEx (no PDH counter overhead)
            try
            {
                var mem = new MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                if (GlobalMemoryStatusEx(ref mem))
                    _totalRamMB = mem.ullTotalPhys / (1024f * 1024f);
                else
                    _totalRamMB = 0;
            }
            catch { _totalRamMB = 0; }
            _ramCounter = null;

            // GPU counter (Windows 10 1803+ GPU Engine PDH category)
            try
            {
                var cat = new PerformanceCounterCategory("GPU Engine");
                var instances = cat.GetInstanceNames()
                    .Where(n => n.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) >= 0)
                    .ToArray();

                _gpuCounters = instances
                    .Select(n =>
                    {
                        try { return new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true); }
                        catch { return null; }
                    })
                    .Where(c => c != null)
                    .ToArray();

                // Warmup: discard first reading
                foreach (var c in _gpuCounters)
                    try { c.NextValue(); } catch { }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GPU counter init failed (not supported?): {ex.Message}");
                _gpuCounters = Array.Empty<PerformanceCounter>();
            }

            // Wait 1.5 s so the CPU counter produces a valid first reading, then start
            _warmupTimer = new System.Windows.Forms.Timer { Interval = 1500 };
            _warmupTimer.Tick += (s, e) =>
            {
                _warmupTimer?.Stop();
                _warmupTimer?.Dispose();
                _warmupTimer = null;
                _statsReady = true;
                StatsTimer_Tick(null, null); // push immediately
                _statsTimer = new System.Windows.Forms.Timer { Interval = 4000 };
                _statsTimer.Tick += StatsTimer_Tick;
                _statsTimer.Start();
            };
            _warmupTimer.Start();
        }

        private async void PushBatteryStatusNow()
        {
            if (!_pageReady || webView?.CoreWebView2 == null) return;
            try
            {
                var power = System.Windows.Forms.SystemInformation.PowerStatus;
                bool hasBattery = (power.BatteryChargeStatus & System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) == 0;
                int battery = -1;
                bool charging = false;
                if (hasBattery)
                {
                    battery = (int)Math.Round(Math.Min(100f, Math.Max(0f, power.BatteryLifePercent * 100f)));
                    charging = power.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online ||
                               (power.BatteryChargeStatus & System.Windows.Forms.BatteryChargeStatus.Charging) != 0;
                }
                string batteryJson = $"{{\"battery\":{battery},\"charging\":{(charging ? "true" : "false")}}}";
                await webView.CoreWebView2.ExecuteScriptAsync($"if (window.receiveSystemStats) receiveSystemStats({batteryJson});");
            }
            catch { }
        }

        private async void StatsTimer_Tick(object sender, EventArgs e)
        {
            if (!_statsReady || !_pageReady || webView?.CoreWebView2 == null) return;
            if (this.WindowState == FormWindowState.Minimized || !this.Visible) return;
            if (!string.IsNullOrEmpty(_lastStatsJson) && GetForegroundWindow() != this.Handle) return;
            if (_isStatsUpdating) return; // Prevent overlapping queries
            _isStatsUpdating = true;

            try
            {
                // Query hardware performance counters on a background thread so the UI thread
                // never hitches or stutters during WebView2 animations and scrolling.
                string statsJson = await Task.Run(() =>
                {
                    // CPU %
                    int cpu = _cpuCounter != null
                        ? (int)Math.Round(Math.Min(100f, _cpuCounter.NextValue()))
                        : -1;

                    // RAM % — lightweight GlobalMemoryStatusEx
                    int mem = -1;
                    try
                    {
                        var memStatus = new MEMORYSTATUSEX { dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MEMORYSTATUSEX)) };
                        if (GlobalMemoryStatusEx(ref memStatus))
                        {
                            mem = (int)memStatus.dwMemoryLoad;
                        }
                    }
                    catch { }

                    // GPU %: sum all 3D engine instances → capped at 100
                    int gpu = -1;
                    if (_gpuCounters != null && _gpuCounters.Length > 0)
                    {
                        float total = 0f;
                        foreach (var c in _gpuCounters)
                            try { total += c.NextValue(); } catch { }
                        gpu = (int)Math.Round(Math.Min(100f, total));
                    }

                    // Battery Info
                    var power = System.Windows.Forms.SystemInformation.PowerStatus;
                    bool hasBattery = (power.BatteryChargeStatus & System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) == 0;
                    int battery = -1;
                    bool charging = false;
                    if (hasBattery)
                    {
                        battery = (int)Math.Round(Math.Min(100f, Math.Max(0f, power.BatteryLifePercent * 100f)));
                        charging = power.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online || 
                                       (power.BatteryChargeStatus & System.Windows.Forms.BatteryChargeStatus.Charging) != 0;
                    }

                    var parts = new System.Collections.Generic.List<string>();
                    if (cpu >= 0) parts.Add($"\"cpu\":{cpu}");
                    if (mem >= 0) parts.Add($"\"memory\":{mem}");
                    if (gpu >= 0) parts.Add($"\"gpu\":{gpu}");
                    parts.Add($"\"battery\":{battery}");
                    parts.Add($"\"charging\":{(charging ? "true" : "false")}");

                    return $"{{{string.Join(",", parts)}}}";
                });

                if (statsJson != _lastStatsJson && webView?.CoreWebView2 != null)
                {
                    _lastStatsJson = statsJson;
                    await webView.CoreWebView2.ExecuteScriptAsync($"if (window.receiveSystemStats) receiveSystemStats({statsJson});");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"StatsTimer_Tick error: {ex.Message}");
            }
            finally
            {
                _isStatsUpdating = false;
            }
        }

        // ── Explorer-independent Microsoft Store / UWP App Activation ─────────
        private static void EnsureShellAppRuntimeRunning()
        {
            try
            {
                if (HasRunningProcess("ShellAppRuntime"))
                    return;

                string runtimePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "ShellAppRuntime.exe");
                if (File.Exists(runtimePath))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(runtimePath)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    LogLaunch("Started ShellAppRuntime.exe for UWP/Store app activation.");
                }
            }
            catch (Exception ex)
            {
                LogLaunch($"EnsureShellAppRuntimeRunning error: {ex.Message}");
            }
        }

        private bool TryActivateAumidOnce(string aumid, out uint pid, out int hr)
        {
            pid = 0;
            hr = -1;
            IApplicationActivationManager mgr = null;
            try
            {
                mgr = (IApplicationActivationManager)new ApplicationActivationManager();
                try { CoAllowSetForegroundWindow(mgr, IntPtr.Zero); } catch { }
                hr = mgr.ActivateApplication(aumid, null, 0, out pid);
                return hr == 0;
            }
            catch (Exception ex)
            {
                LogLaunch($"IApplicationActivationManager exception for {aumid}: {ex.Message}");
                return false;
            }
            finally
            {
                if (mgr != null) try { System.Runtime.InteropServices.Marshal.ReleaseComObject(mgr); } catch { }
            }
        }

        private bool LaunchStoreAppByAumid(string aumid, string originalPath)
        {
            if (string.IsNullOrWhiteSpace(aumid)) return false;

            if (TryActivateAumidOnce(aumid, out uint pid, out int hr))
            {
                if (pid > 0)
                {
                    try { currentRunningProcess = System.Diagnostics.Process.GetProcessById((int)pid); } catch { }
                }
                try { SetWindowPos(this.Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); } catch { }
                UpdateRecentApps(originalPath, originalPath);
                LogLaunch($"Activated Store app via IApplicationActivationManager: {aumid} (PID={pid})");
                return true;
            }

            LogLaunch($"ActivateApplication({aumid}) returned HRESULT 0x{hr:X8}");

            if (IsRunningAsWindowsShell())
            {
                EnsureShellAppRuntimeRunning();
                System.Threading.Thread.Sleep(900);
                if (TryActivateAumidOnce(aumid, out pid, out hr))
                {
                    if (pid > 0)
                    {
                        try { currentRunningProcess = System.Diagnostics.Process.GetProcessById((int)pid); } catch { }
                    }
                    try { SetWindowPos(this.Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); } catch { }
                    UpdateRecentApps(originalPath, originalPath);
                    LogLaunch($"Activated Store app after ShellAppRuntime init: {aumid} (PID={pid})");
                    return true;
                }
                LogLaunch($"Retry ActivateApplication({aumid}) returned HRESULT 0x{hr:X8}");
            }

            try
            {
                string explorerExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                var psi = new System.Diagnostics.ProcessStartInfo(explorerExe, $"shell:AppsFolder\\{aumid}")
                {
                    UseShellExecute = false
                };
                currentRunningProcess = System.Diagnostics.Process.Start(psi);
                try { SetWindowPos(this.Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE); } catch { }
                UpdateRecentApps(originalPath, originalPath);
                return true;
            }
            catch (Exception ex)
            {
                LogLaunch($"Fallback explorer activation failed for {aumid}: {ex.Message}");
                return false;
            }
        }

        private void HandleLaunch(string path)
        {
            try
            {
                path = path.Trim();
                if (string.IsNullOrEmpty(path)) return;

                string exe = path;
                string args = "";
                bool isUri = path.Contains("://") ||
                             path.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase) ||
                             path.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
                             path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);

                if (!isUri)
                {
                    // 1. Handle quoted executables, e.g. "C:\Program Files\App\app.exe" -arg1
                    if (exe.StartsWith("\""))
                    {
                        int closingQuoteIdx = exe.IndexOf("\"", 1);
                        if (closingQuoteIdx > 0)
                        {
                            args = exe.Substring(closingQuoteIdx + 1).Trim();
                            exe = exe.Substring(1, closingQuoteIdx - 1).Trim();
                        }
                    }
                    else
                    {
                        // 2. Handle unquoted executables with arguments, e.g. C:\Windows\system32\shutdown.exe /s /t 0
                        // Search backwards for spaces and find the longest prefix that exists as a file or directory
                        if (!File.Exists(exe) && !Directory.Exists(exe))
                        {
                            int lastSpace = exe.Length;
                            while ((lastSpace = exe.LastIndexOf(' ', lastSpace - 1)) > 0)
                            {
                                string potentialExe = exe.Substring(0, lastSpace).Trim();
                                string potentialArgs = exe.Substring(lastSpace + 1).Trim();

                                string resolvedPotential = potentialExe;
                                if (!Path.IsPathRooted(potentialExe))
                                {
                                    resolvedPotential = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, potentialExe);
                                }

                                if (File.Exists(resolvedPotential) || Directory.Exists(resolvedPotential))
                                {
                                    exe = potentialExe;
                                    args = potentialArgs;
                                    break;
                                }
                            }
                        }

                        // 3. Fallback for system command names with arguments (e.g. shutdown /s /t 0)
                        // If we still didn't split and there's a space, check if the first part has no slashes
                        if (args == "" && exe.Contains(' '))
                        {
                            int firstSpace = exe.IndexOf(' ');
                            string firstPart = exe.Substring(0, firstSpace).Trim();
                            if (!firstPart.Contains('\\') && !firstPart.Contains('/'))
                            {
                                args = exe.Substring(firstSpace + 1).Trim();
                                exe = firstPart;
                            }
                        }
                    }
                }

                // Resolve full path if it exists locally, otherwise keep it as-is for system PATH lookup
                string resolvedExe = exe;
                if (!isUri)
                {
                    if (!Path.IsPathRooted(exe))
                    {
                        string testPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, exe);
                        if (File.Exists(testPath) || Directory.Exists(testPath))
                        {
                            resolvedExe = testPath;
                        }
                        else if (exe.EndsWith("Everything.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            string sysEverything = FindPortableOrInstalledApp(
                                new[] { @"EverythingSearchPro\Everything.exe" },
                                null,
                                null,
                                new[] { @"Everything\Everything.exe", @"Voidtools\Everything\Everything.exe" });
                            if (!string.IsNullOrEmpty(sysEverything))
                            {
                                resolvedExe = sysEverything;
                            }
                        }
                    }
                }

                // Check if this app comes from a "youtube" folder
                bool isFromYouTubeFolder = IsYouTubePath(resolvedExe);

                bool isEverything = resolvedExe.EndsWith("Everything.exe", StringComparison.OrdinalIgnoreCase);
                bool isExplorerApp = resolvedExe.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase) ||
                                     resolvedExe.Equals("explorer", StringComparison.OrdinalIgnoreCase);

                // ── Explorer-independent process builder ──────────────────────
                // Resolve shortcuts and build the ProcessStartInfo without relying
                // on the Explorer shell service.  Each file type is handled directly:
                //   .lnk  → IShellLink COM   (shell32.dll, no Explorer needed)
                //   .url  → parse URL= line  → handle as URI
                //   .bat/.cmd → cmd.exe /c
                //   http(s):// → default browser exe from registry
                //   ms-settings: → SystemSettings.exe
                //   .exe / bare path → UseShellExecute=false direct launch

                string launchExe  = resolvedExe;
                string launchArgs = args ?? "";
                string launchDir  = null;

                if (!isUri)
                {
                    string extLower = Path.GetExtension(launchExe ?? "").ToLowerInvariant();

                    if (extLower == ".lnk" && File.Exists(launchExe))
                    {
                        // Resolve .lnk shortcut via IShellLink COM
                        if (ResolveLnkShortcut(launchExe, out string lnkTarget, out string lnkArgs, out string lnkDir))
                        {
                            launchExe  = lnkTarget;
                            if (string.IsNullOrEmpty(launchArgs)) launchArgs = lnkArgs ?? "";
                            launchDir  = lnkDir;
                        }
                        extLower = Path.GetExtension(launchExe ?? "").ToLowerInvariant();
                    }
                    else if (extLower == ".url" && File.Exists(launchExe))
                    {
                        // Parse Internet Shortcut (.url) file
                        foreach (var fileLine in File.ReadLines(launchExe))
                        {
                            if (fileLine.StartsWith("URL=", StringComparison.OrdinalIgnoreCase))
                            {
                                launchExe = fileLine.Substring(4).Trim();
                                isUri = true;
                                break;
                            }
                        }
                    }
                    else if (extLower == ".bat" || extLower == ".cmd")
                    {
                        // Batch / command scripts — run via cmd.exe /c
                        string quotedBat = launchExe.Contains(' ') ? $"\"{ launchExe}\"" : launchExe;
                        launchArgs = $"/c {quotedBat} {launchArgs}".Trim();
                        launchDir  = Path.GetDirectoryName(launchExe);
                        launchExe  = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                    }
                }

                // Stop boot-time StartupApproved enforcement as soon as the user launches any app
                try { _startupEnforcementCts?.Cancel(); } catch { }

                if (isUri && launchExe.StartsWith("shell:AppsFolder\\", StringComparison.OrdinalIgnoreCase))
                {
                    string aumid = launchExe.Substring("shell:AppsFolder\\".Length).Trim();
                    if (!LaunchStoreAppByAumid(aumid, path))
                    {
                        string pathJson = JsonSerializer.Serialize(path);
                        this.BeginInvoke(new Action(() =>
                        {
                            try { webView?.CoreWebView2?.ExecuteScriptAsync($"if (window.hideLaunchOverlay) window.hideLaunchOverlay(); if (window.removeBrokenApp) window.removeBrokenApp({pathJson});"); } catch { }
                            MessageBox.Show(this, $"Could not launch Store app:\n{aumid}\n\nIt has been removed from your launcher.", "Launch Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            RegainFocus();
                        }));
                    }
                    return;
                }

                System.Diagnostics.ProcessStartInfo psi;

                if (isUri)
                {
                    string uri = launchExe;

                    if (uri.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) ||
                        uri.StartsWith("vbscript:", StringComparison.OrdinalIgnoreCase))
                    {
                        LogLaunch($"Blocked unsafe URI scheme in HandleLaunch: {uri}");
                        return;
                    }

                    if (uri.StartsWith("http://",  StringComparison.OrdinalIgnoreCase) ||
                        uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                        uri.StartsWith("ftp://",   StringComparison.OrdinalIgnoreCase))
                    {
                        if (uri.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 || !Uri.TryCreate(uri, UriKind.Absolute, out _))
                        {
                            LogLaunch($"Blocked malformed URL in HandleLaunch: {uri}");
                            return;
                        }
                        // Look up default browser exe path from registry — no shell needed
                        string browser = GetDefaultBrowserExe();
                        if (!string.IsNullOrEmpty(browser))
                            psi = new System.Diagnostics.ProcessStartInfo(browser, $"\"{uri}\"")
                                  { UseShellExecute = false };
                        else
                            psi = new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true };
                    }
                    else if (uri.StartsWith("ms-settings:",     StringComparison.OrdinalIgnoreCase) ||
                             uri.StartsWith("windowsdefender:", StringComparison.OrdinalIgnoreCase) ||
                             uri.StartsWith("ms-",              StringComparison.OrdinalIgnoreCase))
                    {
                        // Ensure background Explorer is running if needed so the Windows Immersive Shell
                        // COM classes (IApplicationActivationManager / protocol handlers) are available.

                        // Windows Settings / Store URIs — invoke via ShellExecute so Windows routes it to the registered protocol handler
                        psi = new System.Diagnostics.ProcessStartInfo(uri)
                        {
                            UseShellExecute = true
                        };
                    }
                    else
                    {
                        // Other custom URIs (e.g. steam://) — ensure shell services are active
                        psi = new System.Diagnostics.ProcessStartInfo(uri) { UseShellExecute = true };
                    }
                }
                else
                {
                    string extLower = Path.GetExtension(launchExe ?? "").ToLowerInvariant();
                    bool isExecutable = extLower == ".exe" || extLower == ".bat" || extLower == ".cmd" || extLower == ".com" || extLower == ".msi";

                    // Direct executable / path. Use shell execution for documents/files.
                    psi = new System.Diagnostics.ProcessStartInfo(launchExe)
                    {
                        UseShellExecute = !isExecutable,
                        Arguments       = launchArgs
                    };

                    if (!string.IsNullOrEmpty(launchDir) && Directory.Exists(launchDir))
                    {
                        psi.WorkingDirectory = launchDir;
                    }
                    else if (File.Exists(launchExe))
                    {
                        try { psi.WorkingDirectory = Path.GetDirectoryName(launchExe); } catch { }
                    }
                    else if (isExplorerApp)
                    {
                        // File Explorer instance requested: ensure background Explorer is running,
                        // and launch an explorer window via shell invocation with a valid target (or default computer folder)
                        string folderArg = string.IsNullOrEmpty(launchArgs) ? "shell:MyComputerFolder" : launchArgs;
                        psi = new System.Diagnostics.ProcessStartInfo("explorer.exe", folderArg)
                        {
                            UseShellExecute = true
                        };
                    }
                    else if (Directory.Exists(launchExe))
                    {
                        string explorerExe = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                        psi = new System.Diagnostics.ProcessStartInfo(explorerExe, $"\"{ launchExe}\"")
                              { UseShellExecute = true };
                    }
                }

                // Everything: always add -fullscreen flag
                if (isEverything)
                {
                    if (string.IsNullOrEmpty(psi.Arguments))
                        psi.Arguments = "-fullscreen";
                    else if (!psi.Arguments.Contains("-fullscreen"))
                        psi.Arguments += " -fullscreen";
                }
                // ── end Explorer-independent builder ──────────────────────────

                // If from youtube folder, enable cursor hiding
                if (isFromYouTubeFolder)
                {
                    StartYouTubeCursorHiding();
                }

                System.Diagnostics.Process process = null;
                try
                {
                    process = System.Diagnostics.Process.Start(psi);
                    currentRunningProcess?.Dispose();
                    currentRunningProcess = process;

                    // If launching a desktop app or window while our fullscreen shell is in front,
                    // push TVKK to the bottom of the Z-order so the opened window is immediately visible.
                    try
                    {
                        SetWindowPos(this.Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                    }
                    catch { }
                }
                catch (System.ComponentModel.Win32Exception winEx) when (winEx.NativeErrorCode == 740 /* ERROR_ELEVATION_REQUIRED */ || winEx.NativeErrorCode == 5 /* ERROR_ACCESS_DENIED */)
                {
                    LogLaunch($"HandleLaunch: Elevation required for '{launchExe}' (Error {winEx.NativeErrorCode}). Retrying with ShellExecute and Verb=runas...");
                    try
                    {
                        var elevatedPsi = new System.Diagnostics.ProcessStartInfo(launchExe)
                        {
                            UseShellExecute = true,
                            Verb = "runas",
                            Arguments = psi.Arguments,
                            WorkingDirectory = psi.WorkingDirectory
                        };
                        process = System.Diagnostics.Process.Start(elevatedPsi);
                        currentRunningProcess?.Dispose();
                        currentRunningProcess = process;
                    }
                    catch (System.ComponentModel.Win32Exception uacCancelEx) when (uacCancelEx.NativeErrorCode == 1223 /* ERROR_CANCELLED */)
                    {
                        LogLaunch($"HandleLaunch: User canceled UAC prompt for '{launchExe}'.");
                        this.BeginInvoke(new Action(() => RegainFocus()));
                        return;
                    }
                    catch (Exception exElevate)
                    {
                        LogLaunch($"HandleLaunch: Elevated launch failed for '{launchExe}': {exElevate.Message}");
                        if (!isEverything) throw;
                    }
                }
                catch (Exception launchEx)
                {
                    System.Diagnostics.Debug.WriteLine($"HandleLaunch primary start failed for '{resolvedExe}': {launchEx.Message}");
                    // Fallback to ShellExecute (which handles elevated apps, special protocols, and UAC)
                    try
                    {
                        var shellPsi = new System.Diagnostics.ProcessStartInfo(launchExe)
                        {
                            UseShellExecute = true,
                            Arguments = psi.Arguments,
                            WorkingDirectory = psi.WorkingDirectory
                        };
                        process = System.Diagnostics.Process.Start(shellPsi);
                        currentRunningProcess?.Dispose();
                        currentRunningProcess = process;
                    }
                    catch (System.ComponentModel.Win32Exception winEx) when (winEx.NativeErrorCode == 740 || winEx.NativeErrorCode == 5)
                    {
                        try
                        {
                            var runasPsi = new System.Diagnostics.ProcessStartInfo(launchExe)
                            {
                                UseShellExecute = true,
                                Verb = "runas",
                                Arguments = psi.Arguments,
                                WorkingDirectory = psi.WorkingDirectory
                            };
                            process = System.Diagnostics.Process.Start(runasPsi);
                            currentRunningProcess?.Dispose();
                            currentRunningProcess = process;
                        }
                        catch (System.ComponentModel.Win32Exception uacCancelEx) when (uacCancelEx.NativeErrorCode == 1223)
                        {
                            LogLaunch($"HandleLaunch: User canceled UAC prompt for '{launchExe}'.");
                            this.BeginInvoke(new Action(() => RegainFocus()));
                            return;
                        }
                    }
                    catch (System.ComponentModel.Win32Exception uacCancelEx) when (uacCancelEx.NativeErrorCode == 1223)
                    {
                        LogLaunch($"HandleLaunch: User canceled UAC prompt for '{launchExe}'.");
                        this.BeginInvoke(new Action(() => RegainFocus()));
                        return;
                    }
                    catch
                    {
                        if (!isEverything) throw;
                    }
                }

                // Special handling for Everything.exe: make it borderless fullscreen.
                // Everything is a single-instance app — when re-launched the new process exits
                // almost immediately (shell activation hands off to the running instance).
                // Using process.Exited would trigger RegainFocus() right away, stealing focus
                // from Everything while the user is still inside it.
                // Fix: use HWND-based window monitoring — only regain focus when the
                // EVERYTHING window actually disappears.
                if (isEverything)
                {
                    System.Threading.Tasks.Task.Run(async () =>
                    {
                        // 1. Wait for the window to appear / come to foreground.
                        await System.Threading.Tasks.Task.Delay(1200);
                        System.Diagnostics.Process target = process;
                        if (target == null)
                        {
                            var procs = System.Diagnostics.Process.GetProcessesByName("Everything");
                            target = procs.FirstOrDefault();
                            for (int i = 1; i < procs.Length; i++) procs[i]?.Dispose();
                        }
                        else
                        {
                            try
                            {
                                if (target.HasExited)
                                {
                                    var procs = System.Diagnostics.Process.GetProcessesByName("Everything");
                                    target = procs.FirstOrDefault();
                                    for (int i = 1; i < procs.Length; i++) procs[i]?.Dispose();
                                }
                            }
                            catch
                            {
                                var procs = System.Diagnostics.Process.GetProcessesByName("Everything");
                                target = procs.FirstOrDefault();
                                for (int i = 1; i < procs.Length; i++) procs[i]?.Dispose();
                            }
                        }
                        if (target != null)
                        {
                            await MakeWindowFullscreenBorderless(target);
                        }

                        // 2. Locate the EVERYTHING window handle (retry up to 6 s).
                        IntPtr everythingHwnd = IntPtr.Zero;
                        for (int i = 0; i < 60; i++)
                        {
                            everythingHwnd = FindWindow("EVERYTHING", null);
                            if (everythingHwnd != IntPtr.Zero) break;
                            await System.Threading.Tasks.Task.Delay(100);
                        }

                        if (everythingHwnd == IntPtr.Zero)
                        {
                            // Window never appeared — fall back to regaining focus now.
                            this.BeginInvoke(new Action(() =>
                            {
                                if (isFromYouTubeFolder) StopYouTubeCursorHiding();
                                RegainFocus();
                            }));
                            return;
                        }

                        // 3. Poll until the EVERYTHING window is actually gone.
                        //    This fires only when the user genuinely closes Everything,
                        //    not when the short-lived launcher process exits.
                        while (IsWindow(everythingHwnd))
                        {
                            await System.Threading.Tasks.Task.Delay(300);
                        }

                        // 4. Everything is closed — return focus to the launcher.
                        this.BeginInvoke(new Action(() =>
                        {
                            if (isFromYouTubeFolder) StopYouTubeCursorHiding();
                            RegainFocus();
                        }));
                    });
                }

                // For non-Everything and non-Explorer apps, use the standard process-exit hook.
                // (Skipped for Everything and Explorer because short-lived launcher processes hand off
                // and exit immediately, which would immediately steal focus back to TVKK.)
                if (process != null && !isEverything && !isExplorerApp)
                {
                    // Monitor process exit to regain focus automatically
                    try
                    {
                        process.EnableRaisingEvents = true;
                        process.Exited += (s, ev) => {
                            var p = s as System.Diagnostics.Process;
                            this.BeginInvoke(new Action(() => {
                                if (isFromYouTubeFolder)
                                {
                                    StopYouTubeCursorHiding();
                                }
                                RegainFocus();
                                try { p?.Dispose(); } catch { }
                            }));
                        };
                    }
                    catch (Exception ex)
                    {
                        // Some processes (system tools, short-lived launchers) don't support exit events
                        System.Diagnostics.Debug.WriteLine($"Could not subscribe to process exit for '{resolvedExe}': {ex.Message}");
                    }
                }
                else if (!isEverything && isFromYouTubeFolder)
                {
                    // Process returned null (common with .lnk shortcuts and single-instance apps)
                    // Can't track exit, so cursor hiding will be stopped when launcher regains focus
                }
            }
            catch (Exception ex)
            {
                // Primary launch failed — log and try fallback
                System.Diagnostics.Debug.WriteLine($"HandleLaunch failed for '{path}': {ex.GetType().Name}: {ex.Message}");

                bool isFromYouTubeFolderFallback = IsYouTubePath(path);
                try
                {
                    if (isFromYouTubeFolderFallback)
                    {
                        StartYouTubeCursorHiding();
                    }

                    var fallbackPsi = new System.Diagnostics.ProcessStartInfo(path)
                    {
                        UseShellExecute = true
                    };

                    System.Diagnostics.Process process = null;
                    try
                    {
                        process = System.Diagnostics.Process.Start(fallbackPsi);
                    }
                    catch (System.ComponentModel.Win32Exception fbWinEx) when (fbWinEx.NativeErrorCode == 740 || fbWinEx.NativeErrorCode == 5)
                    {
                        fallbackPsi.Verb = "runas";
                        process = System.Diagnostics.Process.Start(fallbackPsi);
                    }
                    catch (System.ComponentModel.Win32Exception uacCancelEx) when (uacCancelEx.NativeErrorCode == 1223)
                    {
                        LogLaunch($"HandleLaunch fallback: User canceled UAC prompt for '{path}'.");
                        this.BeginInvoke(new Action(() => RegainFocus()));
                        return;
                    }

                    currentRunningProcess?.Dispose();
                    currentRunningProcess = process;
                    if (process != null)
                    {
                        // Monitor process exit to regain focus automatically
                        try
                        {
                            process.EnableRaisingEvents = true;
                            process.Exited += (s, ev) => {
                                var p = s as System.Diagnostics.Process;
                                this.BeginInvoke(new Action(() => {
                                    if (isFromYouTubeFolderFallback)
                                    {
                                        StopYouTubeCursorHiding();
                                    }
                                    RegainFocus();
                                    try { p?.Dispose(); } catch { }
                                }));
                            };
                        }
                        catch (Exception exx)
                        {
                            System.Diagnostics.Debug.WriteLine($"Could not subscribe to fallback process exit: {exx.Message}");
                        }
                    }
                }
                catch (Exception fallbackEx)
                {
                    System.Diagnostics.Debug.WriteLine($"Fallback HandleLaunch failed for '{path}': {fallbackEx.Message}");
                    LogLaunch($"HandleLaunch failed completely for '{path}': {fallbackEx.Message} — removing from launcher.");
                    string pathJson = JsonSerializer.Serialize(path);
                    this.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            webView?.CoreWebView2?.ExecuteScriptAsync(
                                $"if (window.hideLaunchOverlay) window.hideLaunchOverlay(); if (window.removeBrokenApp) window.removeBrokenApp({pathJson});");
                        }
                        catch { }
                        RegainFocus();
                    }));
                    return;
                }
            }

            // Fire-and-forget updating recent apps (skip built-in quick-connect utilities)
            if (!path.EndsWith("wqc.exe", StringComparison.OrdinalIgnoreCase) &&
                !path.EndsWith("bqc.exe", StringComparison.OrdinalIgnoreCase))
            {
                Task.Run(() => UpdateRecentApps(path, path));
            }
        }

        private static string ToPortableAppPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            try
            {
                string baseDir = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (Path.IsPathRooted(path))
                {
                    string full = Path.GetFullPath(path);
                    if (full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase))
                        return full.Substring(baseDir.Length);
                }
            }
            catch { }
            return path;
        }

        private static string RebaseOrValidateRecentPath(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            if (url.Contains("://") ||
                url.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("ms-", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                return url;

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!Path.IsPathRooted(url))
            {
                string rel = Path.Combine(baseDir, url);
                if (File.Exists(rel) || Directory.Exists(rel)) return url;
                // Bare system command names (e.g. "explorer.exe") remain valid
                return (!url.Contains('\\') && !url.Contains('/')) ? url : null;
            }

            if (File.Exists(url) || Directory.Exists(url))
                return ToPortableAppPath(url);

            // Attempt portable rebase for known bundled folders if folder moved across drives/PCs
            string[] bundledRoots = { "youtubeTV]", "EverythingSearchPro", "wifi", "bluetooth core" };
            foreach (string marker in bundledRoots)
            {
                int idx = url.IndexOf(marker + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) idx = url.IndexOf(marker + "/", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string suffix = url.Substring(idx);
                    string candidate = Path.Combine(baseDir, suffix);
                    if (File.Exists(candidate) || Directory.Exists(candidate))
                        return suffix;
                }
            }

            return null;
        }

        private void LoadRecentApps()
        {
            try
            {
                if (File.Exists(recentAppsFile))
                {
                    string json = File.ReadAllText(recentAppsFile);
                    var list = System.Text.Json.JsonSerializer.Deserialize<List<RecentAppItem>>(json);
                    if (list != null)
                    {
                        var cleaned = new List<RecentAppItem>();
                        foreach (var item in list)
                        {
                            string validUrl = RebaseOrValidateRecentPath(item?.url);
                            if (!string.IsNullOrEmpty(validUrl))
                            {
                                item.url = validUrl;
                                cleaned.Add(item);
                            }
                        }
                        lock (recentAppsLock)
                        {
                            recentAppsList = cleaned;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogLaunch($"Failed to load recent apps: {ex.Message}");
            }
        }

        private void UpdateRecentApps(string originalPath, string resolvedExe)
        {
            try
            {
                string portableUrl = ToPortableAppPath(originalPath);
                string name = Path.GetFileNameWithoutExtension(resolvedExe);
                if (string.IsNullOrEmpty(name)) name = portableUrl;

                string iconBase64 = null;
                
                // Try to get nice name and icon from programs cache
                try
                {
                    string cachePath = AppPaths.ProgramsCacheFile;
                    if (File.Exists(cachePath))
                    {
                        string cacheJson = File.ReadAllText(cachePath);
                        using (var doc = System.Text.Json.JsonDocument.Parse(cacheJson))
                        {
                            if (doc.RootElement.TryGetProperty("Programs", out var programs))
                            {
                                foreach (var prog in programs.EnumerateArray())
                                {
                                    if (prog.TryGetProperty("ExePath", out var exeEl))
                                    {
                                        string cachedExe = exeEl.GetString();
                                        if (string.Equals(cachedExe, resolvedExe, StringComparison.OrdinalIgnoreCase) || 
                                            string.Equals(cachedExe, originalPath, StringComparison.OrdinalIgnoreCase))
                                        {
                                            if (prog.TryGetProperty("Name", out var nameEl))
                                                name = nameEl.GetString();
                                            break;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch { }

                // Extract icon if possible
                try
                {
                    if (File.Exists(resolvedExe))
                    {
                        iconBase64 = ExtractIconAsBase64(resolvedExe);
                    }
                }
                catch { }

                var newItem = new RecentAppItem
                {
                    url = portableUrl,
                    name = name,
                    icon = iconBase64
                };

                string recentJson;
                lock (recentAppsLock)
                {
                    // Remove if exists
                    recentAppsList.RemoveAll(a => string.Equals(a.url, originalPath, StringComparison.OrdinalIgnoreCase) || 
                                                  string.Equals(a.url, portableUrl, StringComparison.OrdinalIgnoreCase) ||
                                                  string.Equals(a.url, resolvedExe, StringComparison.OrdinalIgnoreCase));
                    
                    recentAppsList.Insert(0, newItem);
                    
                    if (recentAppsList.Count > MAX_RECENT_APPS)
                    {
                        recentAppsList.RemoveAt(recentAppsList.Count - 1);
                    }
                    
                    recentJson = System.Text.Json.JsonSerializer.Serialize(recentAppsList);
                }
                // Disk write outside the lock — avoids blocking other threads during slow I/O
                File.WriteAllText(recentAppsFile, recentJson);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to update recent apps: {ex.Message}");
            }
        }

        private async System.Threading.Tasks.Task MakeWindowFullscreenBorderless(System.Diagnostics.Process process)
        {
            try
            {
                IntPtr hWnd = IntPtr.Zero;

                // 1. Search for Everything's window class "EVERYTHING" directly in a loop,
                // as process.MainWindowHandle is often a hidden or utility window rather than the search window.
                for (int i = 0; i < 50; i++)
                {
                    hWnd = FindWindow("EVERYTHING", null);
                    if (hWnd != IntPtr.Zero)
                        break;
                    await System.Threading.Tasks.Task.Delay(100);
                }

                // 2. If not found by class name, fallback to process.MainWindowHandle
                if (hWnd == IntPtr.Zero)
                {
                    for (int i = 0; i < 50; i++)
                    {
                        process.Refresh();
                        if (process.MainWindowHandle != IntPtr.Zero)
                        {
                            hWnd = process.MainWindowHandle;
                            break;
                        }
                        await System.Threading.Tasks.Task.Delay(100);
                    }
                }

                if (hWnd == IntPtr.Zero) return;

                var screen = Screen.PrimaryScreen.Bounds;

                // Apply 3 times — some apps (like Everything) re-apply their own styles
                // on WM_STYLECHANGED, so we need to win the race.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    // Strip window style (title bar, resize grip, system menu, min/max buttons)
                    int style = GetWindowLong(hWnd, GWL_STYLE);
                    style &= ~WS_CAPTION;
                    style &= ~WS_THICKFRAME;
                    style &= ~WS_MINIMIZEBOX;
                    style &= ~WS_MAXIMIZEBOX;
                    style &= ~WS_SYSMENU;
                    SetWindowLong(hWnd, GWL_STYLE, style);

                    // Strip extended style (DWM adds frame decorations based on these)
                    int exStyle = GetWindowLong(hWnd, GWL_EXSTYLE);
                    exStyle &= ~WS_EX_DLGMODALFRAME;
                    exStyle &= ~WS_EX_WINDOWEDGE;
                    exStyle &= ~WS_EX_CLIENTEDGE;
                    exStyle &= ~WS_EX_STATICEDGE;
                    SetWindowLong(hWnd, GWL_EXSTYLE, exStyle);

                    // Resize to fullscreen and force frame recalculation
                    SetWindowPos(hWnd, HWND_TOP, screen.X, screen.Y, screen.Width, screen.Height,
                        SWP_FRAMECHANGED | SWP_SHOWWINDOW);

                    if (attempt < 2)
                        await System.Threading.Tasks.Task.Delay(250);
                }

                // After fullscreen is applied, bring the window to foreground and
                // focus Everything's search edit box so keyboard/dpad input works immediately.
                // We use PostMessage (not SendInput) because PostMessage is not blocked by UIPI,
                // and F3 is Everything's built-in 'focus search edit' shortcut.
                await System.Threading.Tasks.Task.Delay(150);
                SetForegroundWindow(hWnd);

                // Find the search Edit child window inside EVERYTHING and post F3 to it.
                // If not found, post to the main window — Everything will route it internally.
                IntPtr editHwnd = FindWindowEx(hWnd, IntPtr.Zero, "Edit", null);
                IntPtr targetHwnd = editHwnd != IntPtr.Zero ? editHwnd : hWnd;
                PostMessage(targetHwnd, WM_KEYDOWN, (IntPtr)VK_F3, IntPtr.Zero);
                PostMessage(targetHwnd, WM_KEYUP,   (IntPtr)VK_F3, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MakeWindowFullscreenBorderless error: {ex.Message}");
            }
        }

        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DPICHANGED    = 0x02E0;
        private const uint SWP_NOZORDER    = 0x0004;

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_DPICHANGED)
            {
                EnsureFullScreenBounds();
            }
            base.WndProc(ref m);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (webView != null && webView.Dock != DockStyle.Fill && this.ClientSize.Width > 0 && this.ClientSize.Height > 0)
            {
                webView.Size = this.ClientSize;
            }
        }

        public void EnsureFullScreenBounds()
        {
            try
            {
                var screen = Screen.PrimaryScreen.Bounds;
                if (this.WindowState == FormWindowState.Normal && this.Bounds == screen && webView?.Dock == DockStyle.Fill)
                {
                    return; // Already matches screen bounds perfectly; avoid layout thrash and flicker
                }

                this.WindowState = FormWindowState.Normal;
                this.StartPosition = FormStartPosition.Manual;
                this.Bounds = screen;

                SetWindowPos(this.Handle, IntPtr.Zero, screen.X, screen.Y, screen.Width, screen.Height,
                    SWP_NOZORDER | SWP_SHOWWINDOW);

                if (webView != null && webView.Dock != DockStyle.Fill)
                {
                    webView.Dock = DockStyle.Fill;
                }
            }
            catch { }
        }

        private void ScheduleWebViewRecovery(bool recreateControl, string reason)
        {
            if (_appCts.IsCancellationRequested || this.IsDisposed) return;
            if (Interlocked.CompareExchange(ref _webViewRecoveryInProgress, 1, 0) != 0)
                return;

            if (_webViewRecoveryAttempts >= MaxWebViewRecoveryAttempts)
            {
                Interlocked.Exchange(ref _webViewRecoveryInProgress, 0);
                LogLaunch($"WebView2 recovery limit ({MaxWebViewRecoveryAttempts}) reached. Reason: {reason}");
                try
                {
                    if (!this.IsDisposed && this.IsHandleCreated)
                    {
                        this.BeginInvoke(new Action(() =>
                            MessageBox.Show(this,
                                $"{reason}\n\nAutomatic recovery stopped after {MaxWebViewRecoveryAttempts} attempts.",
                                "WebView2 Process Failed", MessageBoxButtons.OK, MessageBoxIcon.Error)));
                    }
                }
                catch { }
                return;
            }

            _webViewRecoveryAttempts++;
            int attempt = _webViewRecoveryAttempts;
            int delayMs = 1000 * (1 << Math.Min(attempt - 1, 2)); // 1s, 2s, 4s
            _pageReady = false;
            LogLaunch($"Scheduling WebView2 recovery attempt {attempt}/{MaxWebViewRecoveryAttempts} (recreate={recreateControl}) in {delayMs}ms...");

            Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, _appCts.Token).ConfigureAwait(false);
                    if (_appCts.IsCancellationRequested || this.IsDisposed || !this.IsHandleCreated)
                        return;

                    this.BeginInvoke(new Action(async () =>
                    {
                        try
                        {
                            if (_appCts.IsCancellationRequested || this.IsDisposed)
                                return;

                            if (recreateControl)
                            {
                                var oldProps = webView?.CreationProperties;
                                if (webView != null)
                                {
                                    try { webView.ZoomFactorChanged -= WebView_ZoomFactorChanged; } catch { }
                                    try { this.Controls.Remove(webView); } catch { }
                                    try { webView.Dispose(); } catch { }
                                }
                                var replacement = new Microsoft.Web.WebView2.WinForms.WebView2
                                {
                                    AllowExternalDrop = true,
                                    CreationProperties = oldProps ?? new Microsoft.Web.WebView2.WinForms.CoreWebView2CreationProperties
                                    {
                                        BrowserExecutableFolder = GetWebView2BrowserFolder(),
                                        UserDataFolder = AppPaths.WebView2DataDir,
                                        AdditionalBrowserArguments = "--disable-smooth-scrolling"
                                    },
                                    DefaultBackgroundColor = System.Drawing.Color.FromArgb(12, 13, 18),
                                    Dock = System.Windows.Forms.DockStyle.Fill,
                                    Name = "webView",
                                    ZoomFactor = savedZoomFactor
                                };
                                webView = replacement;
                                this.Controls.Add(webView);
                                await ReattachRecoveredWebViewAsync();
                            }
                            else if (webView?.CoreWebView2 != null)
                            {
                                webView.CoreWebView2.Reload();
                            }
                        }
                        catch (Exception ex)
                        {
                            LogLaunch($"WebView2 recovery attempt {attempt} failed: {ex.Message}");
                        }
                        finally
                        {
                            Interlocked.Exchange(ref _webViewRecoveryInProgress, 0);
                        }
                    }));
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref _webViewRecoveryInProgress, 0);
                }
                catch (Exception ex)
                {
                    LogLaunch($"WebView2 recovery scheduler error: {ex.Message}");
                    Interlocked.Exchange(ref _webViewRecoveryInProgress, 0);
                }
            });
        }

        private async Task ReattachRecoveredWebViewAsync()
        {
            _ = webView.Handle;
            await webView.EnsureCoreWebView2Async();
            webView.DefaultBackgroundColor = System.Drawing.Color.FromArgb(12, 13, 18);
            webView.CoreWebView2.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            webView.ZoomFactor = savedZoomFactor;
            webView.ZoomFactorChanged += WebView_ZoomFactorChanged;
            webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
            webView.CoreWebView2.ProcessFailed += (s, e) =>
            {
                string err = $"WebView2 Process Event: {e.ProcessFailedKind}";
                LogLaunch(err);
                if (_appCts.IsCancellationRequested || this.IsDisposed) return;
                if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.BrowserProcessExited)
                {
                    LogCrash("WebViewBrowserProcessFailed", err);
                    ScheduleWebViewRecovery(recreateControl: true, reason: err);
                }
                else if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited ||
                         e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
                {
                    LogCrash("WebViewRenderProcessFailed", err);
                    ScheduleWebViewRecovery(recreateControl: false, reason: err);
                }
            };
            var capturedServer = remoteServer;
            webView.CoreWebView2.NavigationCompleted += async (s, e) =>
            {
                if (!e.IsSuccess)
                {
                    LogLaunch($"CRITICAL: Recovered WebView2 navigation failed: {e.WebErrorStatus}");
                    return;
                }
                _pageReady = true;
                _webViewRecoveryAttempts = 0;
                _webViewNavRetryAttempts = 0;
                string defaultUserJson = JsonSerializer.Serialize(Environment.UserName);
                await webView.CoreWebView2.ExecuteScriptAsync($"if (window.setDefaultUser) window.setDefaultUser({defaultUserJson});");
                if (capturedServer != null)
                {
                    string ipJson = JsonSerializer.Serialize(capturedServer.ServerUrl ?? "");
                    string hostJson = JsonSerializer.Serialize(capturedServer.HostnameUrl ?? "");
                    string pairJson = JsonSerializer.Serialize(capturedServer.GetPairPayload() ?? "");
                    await webView.CoreWebView2.ExecuteScriptAsync($"if (window.setRemoteControlInfo) window.setRemoteControlInfo({ipJson}, {hostJson}, {pairJson});");
                }
                AutoDetectAndPinDefaultApps();
                SendRunningAppsToWebView(force: true);
                _updateService?.PushInitialStatus();
                _firebaseAuth?.PushStatus();
                PushWallpapersToWebView();
                PushBatteryStatusNow();
                PushTrayAppsToWebView();
                RegainFocus();
            };

            string htmlPath = Path.Combine(Application.StartupPath, "tvkk.html");
            if (File.Exists(htmlPath))
                webView.Source = new Uri(htmlPath);
            LogLaunch("WebView2 recovered and reloaded tvkk.html.");
        }

        private void PushTrayAppsToWebView()
        {
            if (!_pageReady || webView?.CoreWebView2 == null) return;
            Task.Run(() =>
            {
                try
                {
                    var apps = _shellTrayHost != null
                        ? _shellTrayHost.GetTrayAppsSnapshot(includePreLaunchApps: true)
                        : new System.Collections.Generic.List<TrayAppInfo>();
                    string json = JsonSerializer.Serialize(new
                    {
                        shellMode = IsRunningAsWindowsShell(),
                        apps = apps
                    });
                    if (this.IsDisposed || !this.IsHandleCreated) return;
                    this.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            webView?.CoreWebView2?.ExecuteScriptAsync($"if (window.updateTrayApps) window.updateTrayApps({json});");
                        }
                        catch { }
                    }));
                }
                catch { }
            });
        }

        private void PushWallpapersToWebView()
        {
            Task.Run(() =>
            {
                try
                {
                    var list = new List<string>();
                    string assetsDir = Path.Combine(Application.StartupPath, "assets");
                    if (Directory.Exists(assetsDir))
                    {
                        var files = Directory.GetFiles(assetsDir, "*.*", SearchOption.AllDirectories)
                            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                            .Select(f => f.Substring(Application.StartupPath.Length).Replace('\\', '/').TrimStart('/'));
                        list.AddRange(files);
                    }

                    string customDir = AppPaths.CustomWallpapersDir;
                    if (Directory.Exists(customDir))
                    {
                        var customFiles = Directory.GetFiles(customDir, "*.*", SearchOption.AllDirectories)
                            .Where(f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                                        f.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
                            .Select(f => new Uri(f).AbsoluteUri);
                        list.AddRange(customFiles);
                    }

                    string json = JsonSerializer.Serialize(list.ToArray());
                    if (!this.IsDisposed && this.IsHandleCreated && !_appCts.IsCancellationRequested)
                    {
                        this.BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                webView?.CoreWebView2?.ExecuteScriptAsync($"if(window.receiveWallpapers) window.receiveWallpapers({json});");
                            }
                            catch { }
                        }));
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to get wallpapers: {ex.Message}");
                    if (!this.IsDisposed && this.IsHandleCreated && !_appCts.IsCancellationRequested)
                    {
                        this.BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                webView?.CoreWebView2?.ExecuteScriptAsync("if(window.receiveWallpapers) window.receiveWallpapers([]);");
                            }
                            catch { }
                        }));
                    }
                }
            });
        }

        private void LaunchBQC()
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string bqcPath = Path.Combine(baseDir, "bluetooth core", "bqc.exe");
                if (!File.Exists(bqcPath))
                {
                    bqcPath = Path.Combine(baseDir, "bqc.exe");
                }

                if (File.Exists(bqcPath))
                {
                    LogLaunch($"Launching BQC Bluetooth Core: {bqcPath}");
                    string bqcDir = Path.GetDirectoryName(bqcPath);

                    var existingProcesses = System.Diagnostics.Process.GetProcessesByName("bqc");
                    try
                    {
                        if (existingProcesses.Length > 0)
                        {
                            IntPtr hWnd = existingProcesses[0].MainWindowHandle;
                            if (hWnd != IntPtr.Zero)
                            {
                                AltTabManager.ActivateWindow(hWnd);
                                return;
                            }
                        }
                    }
                    finally
                    {
                        foreach (var p in existingProcesses)
                            try { p?.Dispose(); } catch { }
                    }

                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = bqcPath,
                        WorkingDirectory = bqcDir,
                        UseShellExecute = true
                    })?.Dispose();
                }
                else
                {
                    LogLaunch($"BQC executable not found at: {bqcPath}");
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "ms-settings:bluetooth",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                LogLaunch($"Failed to launch BQC: {ex.Message}");
            }
        }

        private void LaunchWifi()
        {
            const string wifiSettingsUri = "ms-settings:network-wifi";
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string wqcPath = Path.Combine(baseDir, "wifi", "wqc.exe");
                if (!File.Exists(wqcPath))
                {
                    wqcPath = Path.Combine(baseDir, "wqc.exe");
                }

                if (File.Exists(wqcPath))
                {
                    LogLaunch($"Launching Wi-Fi Quick Connect: {wqcPath}");
                    string wqcDir = Path.GetDirectoryName(wqcPath);

                    var existingProcesses = System.Diagnostics.Process.GetProcessesByName("wqc");
                    try
                    {
                        if (existingProcesses.Length > 0)
                        {
                            IntPtr hWnd = existingProcesses[0].MainWindowHandle;
                            if (hWnd != IntPtr.Zero)
                            {
                                AltTabManager.ActivateWindow(hWnd);
                                return;
                            }
                        }
                    }
                    finally
                    {
                        foreach (var p in existingProcesses)
                            try { p?.Dispose(); } catch { }
                    }

                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = wqcPath,
                        WorkingDirectory = wqcDir,
                        UseShellExecute = true
                    })?.Dispose();
                    return;
                }

                LogLaunch($"Launching Windows Wi-Fi Settings ({wifiSettingsUri})...");

                // Drop Z-order so fullscreen TVKK does not obscure Windows Settings
                this.TopMost = false;
                SetWindowPos(this.Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

                bool shellExecuteStarted = false;
                try
                {
                    using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = wifiSettingsUri,
                        UseShellExecute = true
                    });
                    shellExecuteStarted = true;
                }
                catch (Exception exShell)
                {
                    LogLaunch($"ShellExecute '{wifiSettingsUri}' failed: {exShell.Message}");
                }

                // If monitor is already running, just bring an already-open Settings window forward
                if (Interlocked.CompareExchange(ref _settingsMonitorActive, 1, 0) != 0)
                {
                    IntPtr existingHwnd = AltTabManager.FindSettingsWindow();
                    if (existingHwnd != IntPtr.Zero)
                    {
                        AltTabManager.ActivateWindow(existingHwnd);
                    }
                    return;
                }

                Task.Run(async () =>
                {
                    try
                    {
                        IntPtr settingsHwnd = IntPtr.Zero;

                        if (shellExecuteStarted)
                        {
                            for (int i = 0; i < 15 && !_appCts.IsCancellationRequested; i++)
                            {
                                settingsHwnd = AltTabManager.FindSettingsWindow();
                                if (settingsHwnd != IntPtr.Zero) break;
                                await Task.Delay(100);
                            }
                        }

                        // Shell-replacement fallback: activate via IApplicationActivationManager COM
                        if (settingsHwnd == IntPtr.Zero && !_appCts.IsCancellationRequested)
                        {
                            if (TryActivateSettingsProtocol(wifiSettingsUri))
                            {
                                for (int i = 0; i < 25 && !_appCts.IsCancellationRequested; i++)
                                {
                                    settingsHwnd = AltTabManager.FindSettingsWindow();
                                    if (settingsHwnd != IntPtr.Zero) break;
                                    await Task.Delay(100);
                                }
                            }
                        }

                        if (settingsHwnd == IntPtr.Zero)
                        {
                            LogLaunch("Windows Settings window did not appear; falling back to Network and Sharing Center.");
                            try
                            {
                                using var ctrlProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                                {
                                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "control.exe"),
                                    Arguments = "/name Microsoft.NetworkAndSharingCenter",
                                    UseShellExecute = false
                                });
                                ctrlProc?.WaitForExit();
                            }
                            catch (Exception exCtrl)
                            {
                                LogLaunch($"Network and Sharing Center fallback failed: {exCtrl.Message}");
                            }

                            if (!_appCts.IsCancellationRequested && !this.IsDisposed)
                            {
                                this.BeginInvoke(new Action(() => RegainFocus()));
                            }
                            return;
                        }

                        if (!_appCts.IsCancellationRequested && !this.IsDisposed)
                        {
                            this.BeginInvoke(new Action(() => AltTabManager.ActivateWindow(settingsHwnd)));
                        }

                        // Wait until the user closes/dismisses Settings, then return focus to TVKK
                        while (!_appCts.IsCancellationRequested && AltTabManager.IsWindowOpenAndVisible(settingsHwnd))
                        {
                            await Task.Delay(300);
                        }

                        if (!_appCts.IsCancellationRequested && !this.IsDisposed)
                        {
                            this.BeginInvoke(new Action(() => RegainFocus()));
                        }
                    }
                    catch (Exception exMon)
                    {
                        LogLaunch($"Settings window monitor failed: {exMon.Message}");
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _settingsMonitorActive, 0);
                    }
                });
            }
            catch (Exception ex)
            {
                LogLaunch($"Failed to launch Wi-Fi Settings: {ex.Message}");
            }
        }

        private static bool TryActivateSettingsProtocol(string uri)
        {
            const string SettingsAumid = "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
            IApplicationActivationManager manager = null;
            IntPtr shellItem = IntPtr.Zero;
            IntPtr shellItemArray = IntPtr.Zero;
            try
            {
                manager = (IApplicationActivationManager)new ApplicationActivationManager();
                Guid iidShellItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                Guid iidShellItemArray = new Guid("b63ea76d-1f85-456f-a19c-48159efa858b");

                int hr = SHCreateItemFromParsingName(uri, IntPtr.Zero, ref iidShellItem, out shellItem);
                if (hr == 0 && shellItem != IntPtr.Zero)
                {
                    hr = SHCreateShellItemArrayFromShellItem(shellItem, ref iidShellItemArray, out shellItemArray);
                    if (hr == 0 && shellItemArray != IntPtr.Zero)
                    {
                        hr = manager.ActivateForProtocol(SettingsAumid, shellItemArray, out _);
                        if (hr == 0)
                        {
                            LogLaunch($"Activated '{uri}' via IApplicationActivationManager.ActivateForProtocol.");
                            return true;
                        }
                        LogLaunch($"ActivateForProtocol('{uri}') failed with HRESULT 0x{hr:X8}.");
                    }
                }

                hr = manager.ActivateApplication(SettingsAumid, uri, 0, out _);
                if (hr == 0)
                {
                    LogLaunch("Activated Settings via IApplicationActivationManager.ActivateApplication.");
                    return true;
                }
                LogLaunch($"ActivateApplication(Settings) failed with HRESULT 0x{hr:X8}.");
            }
            catch (Exception ex)
            {
                LogLaunch($"TryActivateSettingsProtocol failed: {ex.Message}");
            }
            finally
            {
                if (shellItemArray != IntPtr.Zero) Marshal.Release(shellItemArray);
                if (shellItem != IntPtr.Zero) Marshal.Release(shellItem);
                if (manager != null) try { Marshal.ReleaseComObject(manager); } catch { }
            }
            return false;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (_pageReady && webView?.CoreWebView2 != null && !(_altTabManager?.IsSwitcherActive ?? false))
            {
                string cmd = keyData switch
                {
                    Keys.Up => "ArrowUp",
                    Keys.Down => "ArrowDown",
                    Keys.Left => "ArrowLeft",
                    Keys.Right => "ArrowRight",
                    _ => null
                };
                if (cmd != null)
                {
                    LogLaunch($"ProcessCmdKey intercepted {cmd} (routing to WebView2).");
                    FocusWebViewForKeyboard();
                    webView.CoreWebView2.ExecuteScriptAsync(
                        $"document.dispatchEvent(new KeyboardEvent('keydown', {{ key: '{cmd}', bubbles: true, cancelable: true }}));");
                    return true;
                }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void FocusWebViewForKeyboard()
        {
            if (_isModalDialogOpen) return;
            if (webView == null || webView.IsDisposed || webView.CoreWebView2 == null) return;
            try
            {
                // Move focus away and back to WebView2 so WebView2.OnGotFocus invokes
                // CoreWebView2Controller.MoveFocus(Programmatic) cleanly without any mouse click.
                if (this.ActiveControl == webView)
                {
                    this.ActiveControl = null;
                }
                this.ActiveControl = webView;
                webView.Select();
                webView.Focus();
            }
            catch { }
        }

        private void RegainFocus()
        {
            if (_isModalDialogOpen) return;
            // Always stop cursor hiding when launcher regains focus
            StopYouTubeCursorHiding();

            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != this.Handle)
                {
                    EnsureFullScreenBounds();
                    if (currentRunningProcess == null || currentRunningProcess.HasExited)
                    {
                        // Unlock SetForegroundWindow when another boot/shell process holds foreground
                        keybd_event(VK_MENU, 0x38, 0, UIntPtr.Zero);
                        keybd_event(VK_MENU, 0x38, KEYEVENTF_KEYUP, UIntPtr.Zero);
                        this.TopMost = true;
                        AltTabManager.ActivateWindow(this.Handle);
                        this.Activate();
                        SetForegroundWindow(this.Handle);
                        this.TopMost = false;
                        if (GetForegroundWindow() != this.Handle)
                        {
                            LogLaunch($"RegainFocus: foreground still 0x{GetForegroundWindow().ToInt64():X} (expected 0x{this.Handle.ToInt64():X}).");
                        }
                    }
                    else
                    {
                        AltTabManager.ActivateWindow(this.Handle);
                    }
                }

                this.Activate();
                FocusWebViewForKeyboard();

                webView?.CoreWebView2?.ExecuteScriptAsync(
                    "if (window.refocusApp) window.refocusApp(); else { window.focus(); document.body.focus({ preventScroll: true }); if (typeof updateSelection === 'function') updateSelection(); }");
                SendRunningAppsToWebView(force: true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to regain focus: {ex.Message}");
            }
        }


        private void HandleFileSelection()
        {
            try
            {
                using (OpenFileDialog openFileDialog = new OpenFileDialog())
                {
                    openFileDialog.Filter = "All Files (*.*)|*.*|Applications (*.exe;*.lnk;*.url;*.bat;*.cmd)|*.exe;*.lnk;*.url;*.bat;*.cmd";
                    openFileDialog.Title = "Select an Application";
                    openFileDialog.FilterIndex = 1; // Default to All Files

                    // Set the owner to the main form to ensure dialog is properly hosted
                    if (openFileDialog.ShowDialog(this) == DialogResult.OK)
                    {
                        string filePath = openFileDialog.FileName;
                        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                        {
                            MessageBox.Show("Selected file is invalid or does not exist.", "Selection Error", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                            return;
                        }

                        string fileName = Path.GetFileNameWithoutExtension(filePath);

                        // Extract icon and convert to base64
                        string iconBase64 = ExtractIconAsBase64(filePath);

                        // Send data back to JavaScript using the unified handler
                        var payloadObj = new { path = filePath, name = fileName, icon = iconBase64 };
                        string payloadJson = JsonSerializer.Serialize(payloadObj);
                        string script = $"if (window.receiveFileSelection) window.receiveFileSelection({payloadJson});";

                        webView.CoreWebView2.ExecuteScriptAsync(script);
                    }
                }
            }
            catch (Exception ex)
            {
                // Detailed error reporting to identify "Catastrophic failure" (HRESULT 0x8000FFFF)
                string errorMsg = $"A file selection error occurred:\n\nMessage: {ex.Message}\nType: {ex.GetType().Name}";
                if (ex.HResult != 0) errorMsg += $"\nHResult: 0x{ex.HResult:X8}";
                
                MessageBox.Show(errorMsg, "File Selection Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                System.Diagnostics.Debug.WriteLine($"File Selection Exception: {ex}");
            }
        }

        private string ExtractIconAsBase64(string filePath)
        {
            try
            {
                if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

                using (System.Drawing.Icon icon = System.Drawing.Icon.ExtractAssociatedIcon(filePath))
                {
                    if (icon != null)
                    {
                        using (var bitmap = icon.ToBitmap())
                        using (var ms = new MemoryStream())
                        {
                            bitmap.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                            byte[] imageBytes = ms.ToArray();
                            return "data:image/png;base64," + Convert.ToBase64String(imageBytes);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Log icon extraction failures but don't crash or block selection
                System.Diagnostics.Debug.WriteLine($"Icon extraction error for '{filePath}': {ex.Message}");
            }
            return null;
        }


        private volatile bool _isDownloadingPlaynite = false;

        private string FindPlayniteFullscreenExe()
        {
            const string exeName = "Playnite.FullscreenApp.exe";

            // 1. Check standard portable / install locations
            string[] candidates =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Playnite", exeName),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Playnite", exeName),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Playnite", exeName),
                Path.Combine(AppPaths.BaseDir, "game mode", "Playnite", exeName)
            };
            foreach (string path in candidates)
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    return path;
            }

            // 2. Check Windows Uninstall registry keys (handles custom install drives/folders)
            try
            {
                var regLocations = new (Microsoft.Win32.RegistryHive hive, Microsoft.Win32.RegistryView view, string subKey)[]
                {
                    (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                    (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                    (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
                };
                foreach (var (hive, view, subKey) in regLocations)
                {
                    using (var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view))
                    using (var uninstall = baseKey.OpenSubKey(subKey, false))
                    {
                        if (uninstall == null) continue;
                        foreach (string name in uninstall.GetSubKeyNames())
                        {
                            using (var appKey = uninstall.OpenSubKey(name, false))
                            {
                                string disp = appKey?.GetValue("DisplayName") as string;
                                if (string.IsNullOrEmpty(disp) || disp.IndexOf("Playnite", StringComparison.OrdinalIgnoreCase) < 0)
                                    continue;

                                string installLoc = (appKey.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                                if (!string.IsNullOrEmpty(installLoc))
                                {
                                    string exe = Path.Combine(installLoc, exeName);
                                    if (File.Exists(exe)) return exe;
                                }

                                string dispIcon = (appKey.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim().Trim('"');
                                if (!string.IsNullOrEmpty(dispIcon))
                                {
                                    string dir = Path.GetDirectoryName(dispIcon);
                                    if (!string.IsNullOrEmpty(dir))
                                    {
                                        string exe = Path.Combine(dir, exeName);
                                        if (File.Exists(exe)) return exe;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // 3. Check Start Menu shortcuts (handles any custom install path)
            try
            {
                string[] menuDirs =
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
                };
                foreach (string menuDir in menuDirs)
                {
                    if (string.IsNullOrEmpty(menuDir) || !Directory.Exists(menuDir)) continue;
                    foreach (string lnk in Directory.GetFiles(menuDir, "*Playnite*.lnk", SearchOption.AllDirectories))
                    {
                        if (ResolveLnkShortcut(lnk, out string target, out _, out _) && !string.IsNullOrEmpty(target))
                        {
                            string dir = Path.GetDirectoryName(target);
                            if (!string.IsNullOrEmpty(dir))
                            {
                                string exe = Path.Combine(dir, exeName);
                                if (File.Exists(exe)) return exe;
                            }
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private void EmitGameModeStatus(string state, int progress, string message)
        {
            try
            {
                string json = JsonSerializer.Serialize(new { state, progress, message });
                if (!this.IsDisposed && this.IsHandleCreated)
                {
                    this.BeginInvoke(new Action(() =>
                    {
                        try
                        {
                            webView?.CoreWebView2?.ExecuteScriptAsync(
                                $"if (window.onGameModeStatus) window.onGameModeStatus({json});");
                        }
                        catch { }
                    }));
                }
            }
            catch { }
        }

        private async Task LaunchOrInstallPlayniteAsync()
        {
            string existingExe = FindPlayniteFullscreenExe();
            if (!string.IsNullOrEmpty(existingExe))
            {
                try
                {
                    EmitGameModeStatus("launching", 100, "Launching Playnite Fullscreen...");
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = existingExe,
                        WorkingDirectory = Path.GetDirectoryName(existingExe),
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    EmitGameModeStatus("error", 0, $"Failed to launch Playnite: {ex.Message}");
                }
                return;
            }

            if (_isDownloadingPlaynite)
            {
                EmitGameModeStatus("downloading", 0, "Playnite download already in progress...");
                return;
            }

            _isDownloadingPlaynite = true;
            try
            {
                EmitGameModeStatus("checking", 0, "Fetching latest Playnite release from GitHub...");

                using (var http = new System.Net.Http.HttpClient())
                {
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsTV-GameMode/1.0");
                    http.Timeout = TimeSpan.FromMinutes(10);

                    string apiJson = await http.GetStringAsync("https://api.github.com/repos/JosefNemec/Playnite/releases/latest").ConfigureAwait(false);
                    string tag = "";
                    string installerUrl = null;
                    string installerName = "PlayniteSetup.exe";
                    long totalSize = 0;

                    using (var doc = JsonDocument.Parse(apiJson))
                    {
                        tag = doc.RootElement.TryGetProperty("tag_name", out var tProp) ? (tProp.GetString() ?? "") : "";
                        if (doc.RootElement.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var asset in assets.EnumerateArray())
                            {
                                string name = asset.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? "") : "";
                                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                {
                                    installerName = name;
                                    installerUrl = asset.TryGetProperty("browser_download_url", out var uProp) ? uProp.GetString() : null;
                                    totalSize = asset.TryGetProperty("size", out var sProp) && sProp.TryGetInt64(out long sv) ? sv : 0;
                                    break;
                                }
                            }
                        }
                    }

                    const string expectedPlaynitePrefix = "https://github.com/JosefNemec/Playnite/releases/download/";
                    if (string.IsNullOrEmpty(installerUrl) ||
                        !Uri.TryCreate(installerUrl, UriKind.Absolute, out Uri playniteUri) ||
                        playniteUri.Scheme != Uri.UriSchemeHttps ||
                        !string.Equals(playniteUri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
                        !installerUrl.StartsWith(expectedPlaynitePrefix, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Could not find a trusted Playnite installer in latest GitHub release.");

                    string safeInstallerName = Path.GetFileName(installerName);
                    if (string.IsNullOrWhiteSpace(safeInstallerName) || !safeInstallerName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        safeInstallerName = "PlayniteSetup.exe";

                    string tempDir = Path.Combine(Path.GetTempPath(), "WindowsTV_Playnite");
                    Directory.CreateDirectory(tempDir);
                    string fullTempRoot = Path.GetFullPath(tempDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string destExe = Path.GetFullPath(Path.Combine(tempDir, safeInstallerName));
                    if (!destExe.StartsWith(fullTempRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Invalid Playnite installer path.");

                    EmitGameModeStatus("downloading", 0, $"Downloading Playnite {tag}...");

                    using (var resp = await http.GetAsync(installerUrl, System.Net.Http.HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        long contentLen = resp.Content.Headers.ContentLength ?? totalSize;
                        using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var dst = File.Create(destExe))
                        {
                            byte[] buf = new byte[65536];
                            long readTotal = 0;
                            int lastPct = -1;
                            int read;
                            while ((read = await src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                            {
                                await dst.WriteAsync(buf, 0, read).ConfigureAwait(false);
                                readTotal += read;
                                int pct = contentLen > 0 ? (int)Math.Min(100, (readTotal * 100L) / contentLen) : 0;
                                if (pct != lastPct)
                                {
                                    lastPct = pct;
                                    EmitGameModeStatus("downloading", pct, $"Downloading Playnite {tag}... {pct}%");
                                }
                            }
                        }
                    }

                    EmitGameModeStatus("installing", 100, "Launching Playnite Installer...");
                    if (!this.IsDisposed && this.IsHandleCreated)
                    {
                        this.Invoke(new Action(() =>
                        {
                            try { this.TopMost = false; } catch { }
                        }));
                    }

                    using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = destExe,
                        WorkingDirectory = tempDir,
                        UseShellExecute = true
                    }))
                    {
                        if (proc != null)
                        {
                            await proc.WaitForExitAsync().ConfigureAwait(false);
                        }
                    }

                    // Refresh pinned apps & UI silently once installer exits
                    if (!this.IsDisposed && this.IsHandleCreated)
                    {
                        this.BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                AutoDetectAndPinDefaultApps();
                                RegainFocus();
                            }
                            catch { }
                        }));
                    }
                }
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"[GameMode] Playnite auto-download failed: {ex.Message}");
                EmitGameModeStatus("error", 0, $"Playnite setup failed: {ex.Message}");
            }
            finally
            {
                _isDownloadingPlaynite = false;
            }
        }

        private void HandleScanPrograms()
        {
            _isModalDialogOpen = true;
            try
            {
                this.ActiveControl = null;
                using (var dialog = new ScanProgramsForm())
                {
                    if (dialog.ShowDialog(this) == DialogResult.OK && dialog.SelectedPrograms.Count > 0)
                    {
                        // Build JSON array for JavaScript
                        var programsForJs = dialog.SelectedPrograms.Select(p => new
                        {
                            name = p.Name,
                            path = p.Path,
                            icon = p.Icon
                        }).ToArray();

                        string json = JsonSerializer.Serialize(programsForJs);
                        string script = $"window.receiveScannedPrograms({json});";
                        webView.CoreWebView2.ExecuteScriptAsync(script);
                    }
                }
                AutoDetectAndPinDefaultApps();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to scan programs: {ex.Message}", "Scan Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                _isModalDialogOpen = false;
                RegainFocus();
            }
        }

        private static string FindPortableOrInstalledApp(string[] relativeCandidates, string portableSearchSubDir, string searchPattern, string[] standardInstallSubPaths)
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (relativeCandidates != null)
            {
                foreach (string rel in relativeCandidates)
                {
                    string full = Path.Combine(baseDir, rel);
                    if (File.Exists(full)) return full;
                }
            }
            if (!string.IsNullOrEmpty(portableSearchSubDir) && !string.IsNullOrEmpty(searchPattern))
            {
                string subDir = Path.Combine(baseDir, portableSearchSubDir);
                if (Directory.Exists(subDir))
                {
                    try
                    {
                        var matches = Directory.GetFiles(subDir, searchPattern, SearchOption.AllDirectories);
                        if (matches.Length > 0) return matches[0];
                    }
                    catch { }
                }
            }
            if (standardInstallSubPaths != null)
            {
                string[] systemRoots =
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                };
                foreach (string root in systemRoots)
                {
                    if (string.IsNullOrEmpty(root)) continue;
                    foreach (string sub in standardInstallSubPaths)
                    {
                        string full = Path.Combine(root, sub);
                        if (File.Exists(full)) return full;
                    }
                }
            }
            return null;
        }

        public void AutoDetectAndPinDefaultApps()
        {
            try
            {
                if (webView?.CoreWebView2 == null) return;

                string vacuumPath = FindPortableOrInstalledApp(
                    new[] { @"youtubeTV]\adblockedyt\VacuumTube.exe", @"youtubeTV]\VacuumTube.exe" },
                    "youtubeTV]",
                    "*VacuumTube*.exe",
                    new[] { @"Programs\VacuumTube\VacuumTube.exe", @"VacuumTube\VacuumTube.exe" });

                var pinnedApps = new List<object>();

                if (!string.IsNullOrEmpty(vacuumPath) && File.Exists(vacuumPath))
                {
                    string icon = ExtractIconAsBase64(vacuumPath) ?? "Streaming Homepage Design_files/youtube.ico";
                    pinnedApps.Add(new
                    {
                        name = "VacuumTube",
                        url = ToPortableAppPath(vacuumPath),
                        icon = icon,
                        pinnedOrder = 1
                    });
                }

                string playnitePath = FindPlayniteFullscreenExe();
                if (!string.IsNullOrEmpty(playnitePath) && File.Exists(playnitePath))
                {
                    string icon = ExtractIconAsBase64(playnitePath) ?? "";
                    pinnedApps.Add(new
                    {
                        name = "Playnite",
                        url = ToPortableAppPath(playnitePath),
                        icon = icon,
                        isPlaynite = true,
                        pinnedOrder = 999
                    });
                }

                string json = JsonSerializer.Serialize(pinnedApps);
                string availJson = JsonSerializer.Serialize(new
                {
                    vacuumTube = !string.IsNullOrEmpty(vacuumPath),
                    playnite = !string.IsNullOrEmpty(playnitePath)
                });
                string script = $"if (window.ensurePinnedApps) window.ensurePinnedApps({json}, {availJson});";
                webView.CoreWebView2.ExecuteScriptAsync(script);
                LogLaunch($"Auto-detected and pinned {pinnedApps.Count} default apps.");
            }
            catch (Exception ex)
            {
                LogLaunch($"Failed to auto-detect and pin default apps: {ex.Message}");
            }
        }

        // ── Global Power Command Handlers ─────────────────────────────────────
        // All handlers use direct Windows APIs or trusted system commands.
        // They are focus-independent and work from any screen/app/game.

        private void HandleSwitchToDesktopMode()
        {
            SetWindowsShell("explorer.exe", true);
        }

        private void HandleSwitchToConsoleMode()
        {
            string tvkkExe = FindTvkkExecutablePath();
            if (string.IsNullOrEmpty(tvkkExe))
            {
                this.BeginInvoke(new Action(() =>
                    MessageBox.Show(this, "Could not locate the tvkk launcher executable.", "Console Mode", MessageBoxButtons.OK, MessageBoxIcon.Error)));
                return;
            }
            SetWindowsShell($"\"{tvkkExe}\"", true);
        }

        private static string FindTvkkExecutablePath()
        {
            try
            {
                // Under Velopack, always register the stable root stub (one folder above current\)
                // in Winlogon\Shell so updates replacing current\ never break the shell path.
                if (AppPaths.IsVelopackInstalled)
                {
                    string stub = AppPaths.GetShellExecutablePath(Application.ExecutablePath);
                    if (!string.IsNullOrEmpty(stub) && File.Exists(stub))
                        return stub;
                }

                string currentExe = Application.ExecutablePath;
                if (!string.IsNullOrEmpty(currentExe) &&
                    currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(currentExe).StartsWith("tvkk", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(currentExe))
                {
                    return currentExe;
                }

                string startup = Application.StartupPath;
                if (!string.IsNullOrEmpty(startup) && Directory.Exists(startup))
                {
                    string[] matches = Directory.GetFiles(startup, "tvkk*.exe", SearchOption.TopDirectoryOnly);
                    if (matches.Length > 0) return matches[0];
                }
            }
            catch { }
            return null;
        }

        private void UpdateLiveAltTabOverlay(string rawJson)
        {
            if (_liveThumbOverlay == null || _liveThumbOverlay.IsDisposed || webView == null || webView.IsDisposed)
                return;
            if (_altTabManager == null || !_altTabManager.IsSwitcherActive)
            {
                _liveThumbOverlay.HideOverlay();
                return;
            }

            try
            {
                using (var doc = JsonDocument.Parse(rawJson))
                {
                    var root = doc.RootElement;
                    double vw = root.TryGetProperty("vw", out var vwEl) ? vwEl.GetDouble() : 0;
                    double vh = root.TryGetProperty("vh", out var vhEl) ? vhEl.GetDouble() : 0;
                    if (vw <= 0 || vh <= 0 || !root.TryGetProperty("rects", out var rectsEl) || rectsEl.ValueKind != JsonValueKind.Array)
                    {
                        _liveThumbOverlay.HideOverlay();
                        return;
                    }

                    Point origin = webView.PointToScreen(Point.Empty);
                    int hostW = webView.ClientSize.Width;
                    int hostH = webView.ClientSize.Height;
                    if (hostW <= 0 || hostH <= 0)
                    {
                        _liveThumbOverlay.HideOverlay();
                        return;
                    }

                    var hostScreenBounds = new Rectangle(origin.X, origin.Y, hostW, hostH);
                    double sx = hostW / vw;
                    double sy = hostH / vh;
                    var mapped = new List<LiveThumbnailRect>();

                    foreach (var el in rectsEl.EnumerateArray())
                    {
                        string hWnd = el.TryGetProperty("hWnd", out var hEl) ? (hEl.GetString() ?? "") : "";
                        double left = el.TryGetProperty("left", out var lEl) ? lEl.GetDouble() : 0;
                        double top = el.TryGetProperty("top", out var tEl) ? tEl.GetDouble() : 0;
                        double width = el.TryGetProperty("width", out var wEl) ? wEl.GetDouble() : 0;
                        double height = el.TryGetProperty("height", out var htEl) ? htEl.GetDouble() : 0;

                        if (string.IsNullOrEmpty(hWnd) || width <= 4 || height <= 4) continue;

                        mapped.Add(new LiveThumbnailRect
                        {
                            hWnd = hWnd,
                            x = origin.X + (int)Math.Round(left * sx),
                            y = origin.Y + (int)Math.Round(top * sy),
                            width = (int)Math.Round(width * sx),
                            height = (int)Math.Round(height * sy)
                        });
                    }

                    _liveThumbOverlay.UpdateThumbnails(hostScreenBounds, mapped);
                }
            }
            catch (Exception ex)
            {
                LogLaunch($"[AltTab] Live DWM thumbnail update failed: {ex.Message}");
            }
        }

        private void PrepareForUpdateExit()
        {
            try { _appCts.Cancel(); } catch { }
            try { remoteServer?.Stop(); } catch { }
            try { _warmupTimer?.Stop(); _warmupTimer?.Dispose(); } catch { }
            try { _statsTimer?.Stop(); _statsTimer?.Dispose(); } catch { }
            try { _zoomSaveTimer?.Stop(); _zoomSaveTimer?.Dispose(); } catch { }
            try { _runningAppsTimer?.Stop(); _runningAppsTimer?.Dispose(); } catch { }
            try { cursorIdleTimer?.Stop(); cursorIdleTimer?.Dispose(); } catch { }
            try { _liveThumbOverlay?.HideOverlay(); _liveThumbOverlay?.Dispose(); _liveThumbOverlay = null; } catch { }
            try { _shellTrayHost?.Dispose(); _shellTrayHost = null; } catch { }
            try { _altTabManager?.Dispose(); } catch { }
            try
            {
                if (_taskbarIconHandle != IntPtr.Zero)
                {
                    DestroyIcon(_taskbarIconHandle);
                    _taskbarIconHandle = IntPtr.Zero;
                }
            }
            catch { }
            try { _cpuCounter?.Dispose(); } catch { }
            try { _ramCounter?.Dispose(); } catch { }
            try
            {
                foreach (var c in _gpuCounters)
                    try { c?.Dispose(); } catch { }
            }
            catch { }
            try
            {
                if (this.InvokeRequired)
                    this.Invoke(new Action(() => { try { webView?.Dispose(); } catch { } }));
                else
                    webView?.Dispose();
            }
            catch { }
        }

        private void SetWindowsShell(string shellValue, bool restartAfter)
        {
            Task.Run(() =>
            {
                try
                {
                    using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", true))
                    {
                        if (key != null)
                        {
                            key.SetValue("Shell", shellValue);
                            if (restartAfter)
                            {
                                HandleRestart();
                            }
                            else
                            {
                                this.BeginInvoke(new Action(() =>
                                    MessageBox.Show(this, $"Default Windows Shell set to:\n{shellValue}\n\nIt will take effect on your next sign-in or restart.", "Console Mode", MessageBoxButtons.OK, MessageBoxIcon.Information)));
                            }
                            return;
                        }
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] Shell update failed: {ex.Message}");
                }

                try
                {
                    string regPath = GetSystemToolExePath("reg.exe");
                    string shutdownPath = GetSystemToolExePath("shutdown.exe");
                    string escapedValue = shellValue.Replace("\"", "\\\"");
                    string args = $"add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /t REG_SZ /d \"{escapedValue}\" /f";

                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = regPath,
                        Arguments = args,
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                    };
                    using (var proc = System.Diagnostics.Process.Start(psi))
                    {
                        if (proc != null && proc.WaitForExit(15000) && proc.ExitCode == 0)
                        {
                            if (restartAfter)
                            {
                                HandleRestart();
                            }
                            else
                            {
                                this.BeginInvoke(new Action(() =>
                                    MessageBox.Show(this, $"Default Windows Shell set to:\n{shellValue}\n\nIt will take effect on your next sign-in or restart.", "Console Mode", MessageBoxButtons.OK, MessageBoxIcon.Information)));
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] Elevated shell update failed or cancelled: {ex.Message}");
                }
            });
        }

        private void HandleShutdown()
        {
            if (!TryAcquirePowerAction("Shutdown")) return;
            Task.Run(() =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = GetSystemToolExePath("shutdown.exe"),
                        Arguments = "/s /f /t 0",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] Shutdown failed: {ex.Message}");
                }
            });
        }

        private void HandleRestart()
        {
            if (!TryAcquirePowerAction("Restart")) return;
            Task.Run(() =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = GetSystemToolExePath("shutdown.exe"),
                        Arguments = "/r /f /t 0",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] Restart failed: {ex.Message}");
                }
            });
        }

        private void HandleSleep()
        {
            if (!TryAcquirePowerAction("Sleep")) return;
            Task.Run(() =>
            {
                try
                {
                    if (!SetSuspendState(false, true, false))
                    {
                        System.Windows.Forms.Application.SetSuspendState(
                            System.Windows.Forms.PowerState.Suspend, true, false);
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] Sleep failed: {ex.Message}");
                }
            });
        }

        private void HandleHibernate()
        {
            if (!TryAcquirePowerAction("Hibernate")) return;
            Task.Run(() =>
            {
                try
                {
                    // SetSuspendState(hibernate: true, forceCritical: true, disableWakeEvent: true)
                    // Puts the machine into S4 hibernation state directly via native API.
                    SetSuspendState(true, true, true);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] Hibernate failed: {ex.Message}");
                }
            });
        }

        private void HandleLock()
        {
            if (!TryAcquirePowerAction("Lock")) return;
            Task.Run(() =>
            {
                try
                {
                    // LockWorkStation() — locks the Windows session immediately.
                    // Focus-independent, works from any app/game/fullscreen.
                    LockWorkStation();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[Power] Lock failed: {ex.Message}");
                }
            });
        }

        private const double ZoomStep = 0.01;

        private void ApplyZoomDelta(double delta)
        {
            if (webView == null) return;
            webView.ZoomFactor = Math.Min(5.0, Math.Max(0.1, Math.Round(webView.ZoomFactor + delta, 2)));
            SaveZoomSettings(webView.ZoomFactor);
            UpdateJavaScriptZoom(webView.ZoomFactor);
        }

        private void ResetZoom()
        {
            if (webView == null) return;
            webView.ZoomFactor = 1.0;
            SaveZoomSettings(webView.ZoomFactor);
            UpdateJavaScriptZoom(webView.ZoomFactor);
        }

        private void WebView_ZoomFactorChanged(object sender, EventArgs e)
        {
            if (webView != null)
            {
                UpdateJavaScriptZoom(webView.ZoomFactor);
            }
            // Debounce disk writes so rapid zooming does not spam disk
            _zoomSaveTimer?.Stop();
            _zoomSaveTimer?.Start();
        }

        private void UpdateJavaScriptZoom(double zoomFactor)
        {
            try
            {
                if (webView?.CoreWebView2 != null)
                {
                    string script = $"if (window.updateZoomIndicator) window.updateZoomIndicator({zoomFactor.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)});";
                    webView.CoreWebView2.ExecuteScriptAsync(script);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to update zoom indicator in JS: {ex.Message}");
            }
        }

        private void LoadZoomSettings()
        {
            try
            {
                string targetFile = currentTheme == "light" ? zoomSettingsFileLight : zoomSettingsFileDark;
                if (File.Exists(targetFile))
                {
                    string content = File.ReadAllText(targetFile).Trim();
                    if (double.TryParse(content, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double zoom))
                    {
                        // Validate zoom range (WebView2 supports 0.1 to 5.0)
                        if (zoom >= 0.1 && zoom <= 5.0)
                        {
                            savedZoomFactor = zoom;
                            return;
                        }
                    }
                }

                // Fallback: load from the old unified zoom settings file if it exists
                string oldFile = AppPaths.ZoomSettingsLegacyFile;
                if (File.Exists(oldFile))
                {
                    string content = File.ReadAllText(oldFile).Trim();
                    if (double.TryParse(content, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double zoom))
                    {
                        if (zoom >= 0.1 && zoom <= 5.0)
                        {
                            savedZoomFactor = zoom;
                            return;
                        }
                    }
                }

                savedZoomFactor = 1.0;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error loading zoom settings: {ex.Message}");
                savedZoomFactor = 1.0;
            }
        }

        private void SaveZoomSettings(double zoomFactor)
        {
            try
            {
                string targetFile = currentTheme == "light" ? zoomSettingsFileLight : zoomSettingsFileDark;
                File.WriteAllText(targetFile, zoomFactor.ToString("F2", System.Globalization.CultureInfo.InvariantCulture));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Error saving zoom settings: {ex.Message}");
            }
        }

        private void HandleResetSettings()
        {
            try
            {
                if (File.Exists(zoomSettingsFileDark)) File.Delete(zoomSettingsFileDark);
                if (File.Exists(zoomSettingsFileLight)) File.Delete(zoomSettingsFileLight);
                string oldFile = AppPaths.ZoomSettingsLegacyFile;
                if (File.Exists(oldFile)) File.Delete(oldFile);
                savedZoomFactor = 1.0;
                if (webView != null)
                {
                    webView.ZoomFactor = 1.0;
                }
                UpdateJavaScriptZoom(1.0);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to reset settings: {ex.Message}", "Reset Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>
        /// Checks if any directory segment in the path is named "youtube" (case-insensitive).
        /// Works on any system — not hardcoded to specific drives or paths.
        /// </summary>
        private bool IsYouTubePath(string path)
        {
            try
            {
                string[] segments = path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string segment in segments)
                {
                    if (string.Equals(segment, "youtube", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private void StartYouTubeCursorHiding()
        {
            isYouTubeAppRunning = true;
            lastCursorPosition = Cursor.Position;
            lastCursorMoveTime = DateTime.Now;

            // Immediately hide cursor and move to corner
            HideSystemCursor();
            SetCursorPos(0, 0);
            lastCursorPosition = new Point(0, 0);

            // Start the idle timer
            cursorIdleTimer.Start();
        }

        private void StopYouTubeCursorHiding()
        {
            isYouTubeAppRunning = false;
            cursorIdleTimer.Stop();
            RestoreSystemCursor();
        }

        private void CursorIdleTimer_Tick(object sender, EventArgs e)
        {
            if (!isYouTubeAppRunning) return;

            try
            {
                Point currentPos = Cursor.Position;

                if (currentPos != lastCursorPosition)
                {
                    // Cursor moved — restore visibility and track
                    lastCursorPosition = currentPos;
                    lastCursorMoveTime = DateTime.Now;
                    RestoreSystemCursor();
                }
                else
                {
                    if (isCursorHidden && currentPos.X == 0 && currentPos.Y == 0) return;

                    double idleMs = (DateTime.Now - lastCursorMoveTime).TotalMilliseconds;
                    if (idleMs >= CURSOR_IDLE_TIMEOUT_MS)
                    {
                        // Hide cursor system-wide and move to corner
                        HideSystemCursor();
                        if (currentPos.X != 0 || currentPos.Y != 0)
                        {
                            SetCursorPos(0, 0);
                            lastCursorPosition = new Point(0, 0);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Cursor idle check error: {ex.Message}");
            }
        }

        /// <summary>
        /// Replaces ALL system cursors with a blank (invisible) cursor.
        /// This hides the cursor system-wide, including inside other apps.
        /// </summary>
        private void HideSystemCursor()
        {
            if (isCursorHidden) return;

            try
            {
                // Create a fully transparent 32x32 cursor
                // AND mask: all 0xFF = transparent, XOR mask: all 0x00 = no color
                byte[] andMask = new byte[128];
                byte[] xorMask = new byte[128];
                for (int i = 0; i < 128; i++) { andMask[i] = 0xFF; xorMask[i] = 0x00; }

                IntPtr blankCursor = CreateCursor(IntPtr.Zero, 0, 0, 32, 32, andMask, xorMask);
                if (blankCursor != IntPtr.Zero)
                {
                    try
                    {
                        foreach (uint cursorId in ALL_CURSOR_IDS)
                        {
                            IntPtr copy = CopyIcon(blankCursor);
                            if (copy != IntPtr.Zero)
                            {
                                SetSystemCursor(copy, cursorId);
                                // SetSystemCursor takes ownership, do NOT destroy 'copy'
                            }
                        }
                    }
                    finally
                    {
                        DestroyCursor(blankCursor);
                    }
                }

                isCursorHidden = true;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to hide system cursor: {ex.Message}");
            }
        }

        /// <summary>
        /// Restores all system cursors to their defaults.
        /// </summary>
        private void RestoreSystemCursor()
        {
            if (!isCursorHidden) return;

            try
            {
                // SPI_SETCURSORS reloads all system cursors from the registry
                SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0);
                isCursorHidden = false;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to restore system cursor: {ex.Message}");
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            // ── Shell guard ───────────────────────────────────────────────────
            // When this app is the Windows shell, closing it leaves the user on
            // a black screen with no way to interact with the system.
            // Block all user-initiated closes (Alt+F4, window X button, etc.).
            if (e.CloseReason == CloseReason.UserClosing && IsRunningAsWindowsShell())
            {
                e.Cancel = true;
                return;
            }

            // Cancel background tasks
            try { _appCts.Cancel(); _appCts.Dispose(); } catch { }

            // Stop remote server
            try { remoteServer?.Stop(); } catch { }

            // Stop stats timer and dispose counters
            _warmupTimer?.Stop();
            _warmupTimer?.Dispose();
            _statsTimer?.Stop();
            _statsTimer?.Dispose();
            _zoomSaveTimer?.Stop();
            _zoomSaveTimer?.Dispose();
            try { _cpuCounter?.Dispose(); } catch { }
            try { _ramCounter?.Dispose(); } catch { }
            foreach (var c in _gpuCounters)
                try { c?.Dispose(); } catch { }

            // Always restore system cursors when the launcher exits
            cursorIdleTimer?.Stop();
            cursorIdleTimer?.Dispose();
            _runningAppsTimer?.Stop();
            _runningAppsTimer?.Dispose();
            try { _liveThumbOverlay?.HideOverlay(); _liveThumbOverlay?.Dispose(); _liveThumbOverlay = null; } catch { }
            try { _shellTrayHost?.Dispose(); _shellTrayHost = null; } catch { }
            try { _altTabManager?.Dispose(); } catch { }
            // Free the GDI HICON we own for the taskbar icon
            if (_taskbarIconHandle != IntPtr.Zero)
                try { DestroyIcon(_taskbarIconHandle); } catch { }
            if (isCursorHidden)
            {
                try { SystemParametersInfo(SPI_SETCURSORS, 0, IntPtr.Zero, 0); } catch { }
            }
            base.OnFormClosing(e);
        }

        // ════════════════════════════════════════════════════════════════════
        // Shell-independence helper methods
        // ════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Ensures that all common environment variables are populated.
        /// When this app runs as the shell, the environment it inherits can be
        /// incomplete. This boots them from registry and .NET special folder APIs.
        /// </summary>
        private static void EnsureEnvironmentVariables()
        {
            try
            {
                // Ensure critical standard variables are populated using .NET SpecialFolder
                string[] criticalVars = {
                    "USERPROFILE",
                    "APPDATA",
                    "LOCALAPPDATA",
                    "TEMP",
                    "TMP",
                    "PUBLIC",
                    "ALLUSERSPROFILE",
                    "ProgramData",
                    "SystemDrive",
                    "SystemRoot",
                    "ProgramFiles",
                    "ProgramFiles(x86)",
                    "CommonProgramFiles",
                    "CommonProgramFiles(x86)"
                };

                foreach (var v in criticalVars)
                {
                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(v)))
                    {
                        string val = null;
                        if (v == "USERPROFILE") val = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                        else if (v == "APPDATA") val = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                        else if (v == "LOCALAPPDATA") val = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        else if (v == "TEMP" || v == "TMP") val = Path.GetTempPath();
                        else if (v == "PUBLIC")
                        {
                            // Read the Public folder path from the registry ProfileList for reliability;
                            // the relative "..\Public" trick breaks on non-standard folder redirections.
                            try
                            {
                                using (var pl = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList"))
                                    val = pl?.GetValue("Public") as string;
                            }
                            catch { }
                            if (string.IsNullOrEmpty(val))
                                val = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "..\\Public"));
                        }
                        else if (v == "ALLUSERSPROFILE" || v == "ProgramData") val = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                        else if (v == "SystemDrive") val = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.System))?.TrimEnd('\\');
                        else if (v == "SystemRoot") val = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                        else if (v == "ProgramFiles") val = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                        else if (v == "ProgramFiles(x86)") val = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                        else if (v == "CommonProgramFiles") val = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
                        else if (v == "CommonProgramFiles(x86)") val = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86);

                        if (!string.IsNullOrEmpty(val))
                        {
                            Environment.SetEnvironmentVariable(v, val);
                        }
                    }
                }

                // System environment registry key
                using (var systemKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"))
                {
                    if (systemKey != null)
                    {
                        foreach (var name in systemKey.GetValueNames())
                        {
                            try
                            {
                                string val = systemKey.GetValue(name)?.ToString();
                                if (!string.IsNullOrEmpty(val))
                                {
                                    string expanded = Environment.ExpandEnvironmentVariables(val);
                                    if (name.Equals("Path", StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }
                                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                                    {
                                        Environment.SetEnvironmentVariable(name, expanded);
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }

                // User environment registry key
                using (var userKey = Registry.CurrentUser.OpenSubKey(@"Environment"))
                {
                    if (userKey != null)
                    {
                        foreach (var name in userKey.GetValueNames())
                        {
                            try
                            {
                                string val = userKey.GetValue(name)?.ToString();
                                if (!string.IsNullOrEmpty(val))
                                {
                                    string expanded = Environment.ExpandEnvironmentVariables(val);
                                    if (name.Equals("Path", StringComparison.OrdinalIgnoreCase))
                                    {
                                        continue;
                                    }
                                    if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)))
                                    {
                                        Environment.SetEnvironmentVariable(name, expanded);
                                    }
                                }
                            }
                            catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"EnsureEnvironmentVariables error: {ex.Message}");
            }

            // Also rebuild PATH variable
            EnsureEnvironmentPath();
        }

        /// <summary>
        /// Ensures that the process PATH contains all critical Windows directories.
        /// When this app runs as the shell, the environment it inherits can be
        /// incomplete (no user PATH, no System32, etc.).  This rebuilds PATH from
        /// the system and user registry keys so every feature works correctly.
        /// </summary>
        private static void EnsureEnvironmentPath()
        {
            try
            {
                string system32 = Environment.GetFolderPath(Environment.SpecialFolder.System);
                string winDir   = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                string sysX86   = Environment.GetFolderPath(Environment.SpecialFolder.SystemX86);

                // Pull the full PATH from registry (richer than what the process inherits)
                string regSystem = "";
                using (var _sysEnvKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"))
                    regSystem = _sysEnvKey?.GetValue("Path") as string ?? "";
                string regUser = "";
                using (var _userEnvKey = Registry.CurrentUser.OpenSubKey(@"Environment"))
                    regUser = _userEnvKey?.GetValue("Path") as string ?? "";

                var existing = (Environment.GetEnvironmentVariable("PATH") ?? "")
                    .Split(';')
                    .Select(p => p.Trim())
                    .Where(p => !string.IsNullOrEmpty(p))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var toAdd = new List<string>();
                void Ensure(string p)
                {
                    if (!string.IsNullOrWhiteSpace(p) && !existing.Contains(p))
                    {
                        toAdd.Add(p);
                        existing.Add(p);
                    }
                }

                // Critical system paths first
                Ensure(system32);
                Ensure(winDir);
                Ensure(sysX86);

                // Full registry paths (expand %SystemRoot% etc.)
                foreach (var seg in regSystem.Split(';').Concat(regUser.Split(';')))
                {
                    try { Ensure(Environment.ExpandEnvironmentVariables(seg.Trim())); } catch { }
                }

                if (toAdd.Count > 0)
                {
                    string newPath = string.Join(";", toAdd) + ";" +
                                     Environment.GetEnvironmentVariable("PATH");
                    Environment.SetEnvironmentVariable("PATH", newPath);
                    Debug.WriteLine($"EnsureEnvironmentPath: added {toAdd.Count} entries.");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"EnsureEnvironmentPath error: {ex.Message}");
            }
        }

        /// <summary>
        /// Returns true when this process IS the Windows shell (Explorer is not running).
        /// Checks live status so that if Explorer is restarted while TVKKApp is running,
        /// closing is no longer prevented.
        /// </summary>
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (_pageReady && webView != null)
            {
                RegainFocus();
            }
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (_isModalDialogOpen) return;
            if (_pageReady && webView != null)
            {
                FocusWebViewForKeyboard();
                webView?.CoreWebView2?.ExecuteScriptAsync("if (window.refocusApp) window.refocusApp();");
            }
        }

        private void StartRunningAppsMonitor()
        {
            if (_runningAppsTimer != null) return;
            _runningAppsTimer = new System.Windows.Forms.Timer();
            _runningAppsTimer.Interval = 3000;
            _runningAppsTimer.Tick += (s, e) =>
            {
                if (_pageReady && !this.IsDisposed && this.Visible && GetForegroundWindow() == this.Handle)
                {
                    SendRunningAppsToWebView(force: false);
                }
            };
            _runningAppsTimer.Start();
        }

        private void SendRunningAppsToWebView(bool force = false)
        {
            if (!_pageReady || this.IsDisposed || !this.IsHandleCreated) return;
            if (System.Threading.Interlocked.CompareExchange(ref _runningAppsRefreshPending, 1, 0) != 0)
                return;

            IntPtr shellHwnd = this.Handle;
            Task.Run(() =>
            {
                try
                {
                    var windows = AltTabManager.GetOpenWindowsFast(shellHwnd);
                    var sbSig = new System.Text.StringBuilder();
                    foreach (var w in windows)
                    {
                        sbSig.Append(w.hWnd).Append(':').Append(w.title).Append('|');
                    }
                    string sig = sbSig.ToString();
                    if (!force && string.Equals(sig, _lastRunningAppsSignature, StringComparison.Ordinal))
                    {
                        return;
                    }
                    _lastRunningAppsSignature = sig;

                    var payload = new
                    {
                        isShell = IsRunningAsWindowsShell(),
                        windows = windows
                    };
                    string json = JsonSerializer.Serialize(payload);
                    if (!this.IsDisposed && this.IsHandleCreated)
                    {
                        this.BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                webView?.CoreWebView2?.ExecuteScriptAsync(
                                    $"if (window.updateRunningApps) window.updateRunningApps({json});");
                            }
                            catch { }
                        }));
                    }
                }
                catch { }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _runningAppsRefreshPending, 0);
                }
            });
        }

        private static bool IsRunningAsWindowsShell()
        {
            return !HasRunningProcess("explorer");
        }

        private System.Threading.CancellationTokenSource _startupEnforcementCts;

        private static bool IsStartupApprovedDisabledBytes(byte[] bytes)
        {
            // Windows StartupApproved binary format: bit 0 (0x01) of byte 0 indicates disabled (e.g. 0x03, 0x07, 0x01).
            // Enabled values have bit 0 cleared (e.g. 0x02, 0x06).
            return bytes != null && bytes.Length > 0 && (bytes[0] & 0x01) == 1;
        }

        private static string ExtractExePathFromCommand(string command)
        {
            if (string.IsNullOrWhiteSpace(command)) return null;
            string expanded = Environment.ExpandEnvironmentVariables(command).Trim();
            if (expanded.Length == 0) return null;

            string candidate;
            if (expanded[0] == '"')
            {
                int closeQuote = expanded.IndexOf('"', 1);
                candidate = closeQuote > 1 ? expanded.Substring(1, closeQuote - 1) : expanded.Trim('"');
            }
            else
            {
                int exeIdx = expanded.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                if (exeIdx >= 0)
                {
                    int end = exeIdx + 4;
                    if (end == expanded.Length || char.IsWhiteSpace(expanded[end]))
                        candidate = expanded.Substring(0, end);
                    else
                    {
                        int space = expanded.IndexOf(' ');
                        candidate = space > 0 ? expanded.Substring(0, space) : expanded;
                    }
                }
                else
                {
                    int space = expanded.IndexOf(' ');
                    candidate = space > 0 ? expanded.Substring(0, space) : expanded;
                }
            }

            candidate = candidate.Trim().Trim('"');
            try
            {
                if (Path.IsPathRooted(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch { }
            return candidate;
        }

        private static bool IsStartupEntryEnabled(string entryName, string exePath = null)
        {
            try
            {
                var approvedRoots = new (Microsoft.Win32.RegistryKey root, string approvedPath, string runPath)[]
                {
                    (Microsoft.Win32.Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", null),
                    (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", null)
                };

                string normalizedTarget = null;
                if (!string.IsNullOrEmpty(exePath))
                {
                    try { normalizedTarget = Path.GetFullPath(exePath); } catch { normalizedTarget = exePath; }
                }

                foreach (var (root, approvedPath, runPath) in approvedRoots)
                {
                    using (var appKey = root.OpenSubKey(approvedPath, false))
                    {
                        if (appKey == null) continue;

                        foreach (string valName in appKey.GetValueNames())
                        {
                            bool nameMatch = string.Equals(valName, entryName, StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(valName, entryName + ".exe", StringComparison.OrdinalIgnoreCase) ||
                                             string.Equals(valName, entryName + ".lnk", StringComparison.OrdinalIgnoreCase);

                            if (!nameMatch && !string.IsNullOrEmpty(normalizedTarget) && !string.IsNullOrEmpty(runPath))
                            {
                                using (var rKey = root.OpenSubKey(runPath, false))
                                {
                                    string cmd = rKey?.GetValue(valName) as string;
                                    string cmdExe = ExtractExePathFromCommand(cmd);
                                    if (!string.IsNullOrEmpty(cmdExe) &&
                                        string.Equals(cmdExe, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                                    {
                                        nameMatch = true;
                                    }
                                }
                            }

                            if (nameMatch)
                            {
                                if (appKey.GetValue(valName) is byte[] bytes && IsStartupApprovedDisabledBytes(bytes))
                                {
                                    return false;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return true;
        }

        private (HashSet<string> disabledPaths, HashSet<string> disabledProcNames) GetDisabledStartupTargets()
        {
            var disabledPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var disabledProcNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var protectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "tvkk", "tvkkv4.1", "explorer", "userinit", "winlogon", "csrss",
                "svchost", "dwm", "conhost", "cmd", "powershell", "pwsh",
                "msedgewebview2", "ShellAppRuntime", "ApplicationFrameHost"
            };

            void AddTarget(string exeCandidate)
            {
                if (string.IsNullOrWhiteSpace(exeCandidate)) return;
                string procName = Path.GetFileNameWithoutExtension(exeCandidate);
                if (string.IsNullOrWhiteSpace(procName) || protectedNames.Contains(procName) ||
                    procName.StartsWith("tvkk", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                disabledProcNames.Add(procName);
                try
                {
                    if (Path.IsPathRooted(exeCandidate))
                        disabledPaths.Add(Path.GetFullPath(exeCandidate));
                }
                catch { }
            }

            try
            {
                var runPairs = new (Microsoft.Win32.RegistryHive hive, Microsoft.Win32.RegistryView view, string approvedSubKey, string runSubKey)[]
                {
                    (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run"),
                    (Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run")
                };

                foreach (var (hive, view, approvedSubKey, runSubKey) in runPairs)
                {
                    using (var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, view))
                    using (var appKey = baseKey.OpenSubKey(approvedSubKey, false))
                    using (var runKey = baseKey.OpenSubKey(runSubKey, false))
                    {
                        if (appKey == null || runKey == null) continue;
                        foreach (string name in appKey.GetValueNames())
                        {
                            if (appKey.GetValue(name) is byte[] bytes && IsStartupApprovedDisabledBytes(bytes))
                            {
                                string cmd = runKey.GetValue(name) as string;
                                string exe = ExtractExePathFromCommand(cmd);
                                AddTarget(exe);

                                // Also handle Squirrel/Electron launchers (e.g. Update.exe --processStart Discord.exe)
                                if (!string.IsNullOrEmpty(cmd))
                                {
                                    var m = System.Text.RegularExpressions.Regex.Match(cmd, @"--?processStart\s+""?([^""\s]+\.exe)""?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                    if (m.Success)
                                        AddTarget(m.Groups[1].Value);
                                }
                            }
                        }
                    }
                }

                var folderPairs = new (Microsoft.Win32.RegistryKey root, string approvedSubKey, string folderPath)[]
                {
                    (Microsoft.Win32.Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", Environment.GetFolderPath(Environment.SpecialFolder.Startup)),
                    (Microsoft.Win32.Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder", Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup))
                };

                foreach (var (root, approvedSubKey, folderPath) in folderPairs)
                {
                    if (string.IsNullOrEmpty(folderPath) || !Directory.Exists(folderPath)) continue;
                    using (var appKey = root.OpenSubKey(approvedSubKey, false))
                    {
                        if (appKey == null) continue;
                        foreach (string itemName in appKey.GetValueNames())
                        {
                            if (appKey.GetValue(itemName) is byte[] bytes && IsStartupApprovedDisabledBytes(bytes))
                            {
                                string itemPath = Path.Combine(folderPath, itemName);
                                if (itemName.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(itemPath))
                                {
                                    if (ResolveLnkShortcut(itemPath, out string target, out _, out _) && !string.IsNullOrEmpty(target))
                                        AddTarget(target);
                                }
                                else if (itemName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                                {
                                    AddTarget(File.Exists(itemPath) ? itemPath : itemName);
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogLaunch($"Error reading StartupApproved targets: {ex.Message}");
            }

            return (disabledPaths, disabledProcNames);
        }

        private void StartStartupApprovedEnforcement()
        {
            try
            {
                _startupEnforcementCts?.Cancel();
                _startupEnforcementCts = new System.Threading.CancellationTokenSource();
                var token = _startupEnforcementCts.Token;

                Task.Run(async () =>
                {
                    var (disabledPaths, disabledProcNames) = GetDisabledStartupTargets();
                    if (disabledPaths.Count == 0 && disabledProcNames.Count == 0)
                        return;

                    LogLaunch($"StartupApproved enforcement active for 45s. Disabled targets: {string.Join(", ", disabledProcNames)}");

                    DateTime shellStartTime;
                    try { shellStartTime = System.Diagnostics.Process.GetCurrentProcess().StartTime; }
                    catch { shellStartTime = DateTime.Now; }

                    DateTime deadline = DateTime.UtcNow.AddSeconds(45);
                    while (!token.IsCancellationRequested && DateTime.UtcNow < deadline)
                    {
                        try
                        {
                            foreach (var proc in System.Diagnostics.Process.GetProcesses())
                            {
                                if (token.IsCancellationRequested) break;
                                try
                                {
                                    if (!disabledProcNames.Contains(proc.ProcessName))
                                        continue;

                                    bool pathMatches = true;
                                    try
                                    {
                                        string fullPath = proc.MainModule?.FileName;
                                        if (!string.IsNullOrEmpty(fullPath) && disabledPaths.Count > 0)
                                        {
                                            string norm = Path.GetFullPath(fullPath);
                                            if (disabledPaths.Contains(norm))
                                            {
                                                pathMatches = true;
                                            }
                                            else
                                            {
                                                // If we have a rooted path for this proc name, require exact path match when accessible
                                                bool hasRootedSameName = disabledPaths.Any(p =>
                                                    string.Equals(Path.GetFileNameWithoutExtension(p), proc.ProcessName, StringComparison.OrdinalIgnoreCase));
                                                pathMatches = !hasRootedSameName;
                                            }
                                        }
                                    }
                                    catch
                                    {
                                        // MainModule inaccessible (e.g. elevated process) — fall back to ProcessName match
                                    }

                                    if (!pathMatches) continue;

                                    try
                                    {
                                        if (proc.StartTime > shellStartTime.AddSeconds(45))
                                            continue;
                                    }
                                    catch { }

                                    LogLaunch($"Stopping disabled startup app '{proc.ProcessName}' (PID={proc.Id}) per StartupApproved.");
                                    try { proc.Kill(true); }
                                    catch
                                    {
                                        try { proc.Kill(); } catch { }
                                    }

                                    // Reclaim foreground focus if the killed startup app had stolen it during shell boot
                                    if (_pageReady && !this.IsDisposed && this.IsHandleCreated &&
                                        (currentRunningProcess == null || currentRunningProcess.HasExited))
                                    {
                                        try
                                        {
                                            this.BeginInvoke(new Action(() =>
                                            {
                                                if (_pageReady && this.Visible && _altTabManager?.IsSwitcherActive != true &&
                                                    (currentRunningProcess == null || currentRunningProcess.HasExited) &&
                                                    GetForegroundWindow() != this.Handle)
                                                {
                                                    RegainFocus();
                                                }
                                            }));
                                        }
                                        catch { }
                                    }
                                }
                                catch { }
                                finally
                                {
                                    try { proc.Dispose(); } catch { }
                                }
                            }
                        }
                        catch { }

                        try { await Task.Delay(350, token); }
                        catch (TaskCanceledException) { break; }
                    }
                }, token);
            }
            catch (Exception ex)
            {
                LogLaunch($"Failed to start StartupApproved enforcement: {ex.Message}");
            }
        }


        /// <summary>
        /// Resolves a Windows .lnk shortcut to its target path, arguments and
        /// working directory using the IShellLink COM interface (shell32.dll).
        /// This works without Explorer.exe running.
        /// </summary>
        private bool ResolveLnkShortcut(string lnkPath,
            out string targetPath, out string targetArgs, out string workingDir)
        {
            targetPath = null; targetArgs = null; workingDir = null;
            IShellLinkW link = null;
            IPersistFile pf = null;
            try
            {
                link = (IShellLinkW)new ShellLinkCoClass();
                pf   = (IPersistFile)link;
                pf.Load(lnkPath, 0); // STGM_READ = 0

                var sb = new System.Text.StringBuilder(260);
                link.GetPath(sb, 260, IntPtr.Zero, 0);
                targetPath = sb.ToString();

                sb.Clear(); sb.EnsureCapacity(1024);
                link.GetArguments(sb, 1024);
                targetArgs = sb.ToString();

                sb.Clear(); sb.EnsureCapacity(260);
                link.GetWorkingDirectory(sb, 260);
                workingDir = sb.ToString();

                // Resolve relative paths against the shortcut's own directory
                if (!string.IsNullOrEmpty(targetPath) && !Path.IsPathRooted(targetPath))
                {
                    targetPath = Path.Combine(Path.GetDirectoryName(lnkPath) ?? "", targetPath);
                }

                return !string.IsNullOrWhiteSpace(targetPath);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ResolveLnkShortcut '{lnkPath}': {ex.Message}");
                return false;
            }
            finally
            {
                if (pf != null)   try { Marshal.ReleaseComObject(pf); } catch { }
                if (link != null) try { Marshal.ReleaseComObject(link); } catch { }
            }
        }

        /// <summary>
        /// Finds the default browser executable by reading the registry ProgId for
        /// http associations.  Returns null if the browser can't be located.
        /// </summary>
        private static string GetDefaultBrowserExe()
        {
            try
            {
                // HKCU\SOFTWARE\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice
                using var choice = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\Shell\Associations\UrlAssociations\http\UserChoice");
                string progId = choice?.GetValue("ProgId") as string;
                if (!string.IsNullOrEmpty(progId))
                {
                    using var cmd = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
                    string command = cmd?.GetValue(null) as string;
                    if (!string.IsNullOrEmpty(command))
                    {
                        command = command.Trim();
                        string exePath;
                        if (command.StartsWith("\""))
                        {
                            int end = command.IndexOf('"', 1);
                            exePath = end > 1 ? command.Substring(1, end - 1) : null;
                        }
                        else
                        {
                            int space = command.IndexOf(' ');
                            exePath = space > 0 ? command.Substring(0, space) : command;
                        }
                        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                            return exePath;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"GetDefaultBrowserExe registry lookup: {ex.Message}");
            }

            // Known-path fallback for common browsers
            string[] fallbacks =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                             "Microsoft\\Edge\\Application\\msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                             "Microsoft\\Edge\\Application\\msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                             "Google\\Chrome\\Application\\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                             "Google\\Chrome\\Application\\chrome.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                             "Mozilla Firefox\\firefox.exe"),
            };
            foreach (var f in fallbacks)
                if (File.Exists(f)) return f;

            return null;
        }

        private void SetTaskbarIcon()
        {
            try
            {
                int size = 64;
                using (Bitmap bmp = new Bitmap(size, size))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                        g.Clear(Color.Transparent);

                        // Generous 16px transparent margin around a 32px circle to ensure taskbar icon is smaller with plenty of padding/space
                        int padding = 16;
                        int diameter = size - (padding * 2);
                        Rectangle rect = new Rectangle(padding, padding, diameter, diameter);

                        // Draw Xbox green gradient circle matching WindowsTV gamertag theme
                        using (var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
                            rect,
                            Color.FromArgb(0x10, 0x7C, 0x10),
                            Color.FromArgb(0x0E, 0x6B, 0x0E),
                            45f))
                        {
                            g.FillEllipse(brush, rect);
                        }

                        // Add accent border
                        using (var pen = new Pen(Color.FromArgb(107, 201, 107), 1.5f))
                        {
                            g.DrawEllipse(pen, rect);
                        }

                        // Elegant bold W symbol inside circle
                        string text = "W";
                        using (Font font = new Font("Segoe UI", 16f, FontStyle.Bold))
                        {
                            SizeF textSize = g.MeasureString(text, font);
                            float x = padding + (diameter - textSize.Width) / 2f;
                            float y = padding + (diameter - textSize.Height) / 2f + 1f;
                            g.DrawString(text, font, Brushes.White, x, y);
                        }
                    }

                    IntPtr hIcon = bmp.GetHicon();
                    if (_taskbarIconHandle != IntPtr.Zero)
                    {
                        try { DestroyIcon(_taskbarIconHandle); } catch { }
                    }
                    _taskbarIconHandle = hIcon;
                    this.Icon = Icon.FromHandle(hIcon);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to set custom taskbar icon: {ex.Message}");
            }
        }

        public static void LogLaunch(string message)
        {
            try
            {
                string logFile = AppPaths.LaunchLogFile;
                
                // Rotate log if it exceeds 10 MB to prevent unbounded disk growth
                var fi = new FileInfo(logFile);
                if (fi.Exists && fi.Length > 10 * 1024 * 1024)
                {
                    string oldLog = Path.Combine(AppPaths.DataRoot, "tvkk_launch.old.log");
                    try { File.Delete(oldLog); } catch { }
                    try { File.Move(logFile, oldLog); } catch { }
                }

                string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
                File.AppendAllText(logFile, $"[{timestamp}] {message}{Environment.NewLine}");
            }
            catch { }
        }

        public static void LogCrash(string type, string detail)
        {
            try
            {
                string logFile = AppPaths.CrashLogFile;
                File.AppendAllText(logFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {type}:\r\n{detail}\r\n\r\n");
            }
            catch { }
        }

        private static void EnsureVolume2Config(string baseDir)
        {
            try
            {
                string localConfig = Path.Combine(baseDir, "Config.ini");
                string appDataConfig = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Volume2", "Config.ini");

                void FixConfig(string configPath)
                {
                    if (File.Exists(configPath))
                    {
                        string content = File.ReadAllText(configPath);
                        if (!content.Contains("VolumeUp=5"))
                        {
                            if (content.Contains("VolumeDown=6"))
                            {
                                content = content.Replace("VolumeDown=6", "VolumeUp=5\r\nVolumeUp_Parameter=\r\nVolumeDown=6");
                            }
                            else if (content.Contains("[ShortKeys]"))
                            {
                                content = content.Replace("[ShortKeys]", "[ShortKeys]\r\nVolumeUp=5\r\nVolumeUp_Parameter=\r\nVolumeDown=6\r\nVolumeDown_Parameter=\r\nVolumeMute=3\r\nVolumeMute_Parameter=");
                            }
                            File.WriteAllText(configPath, content);
                        }
                    }
                }

                FixConfig(localConfig);
                FixConfig(appDataConfig);
            }
            catch { }
        }
    }
}

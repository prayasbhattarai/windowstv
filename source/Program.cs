using System;
using System.IO;
using System.Windows.Forms;
using System.Threading.Tasks;
using Velopack;

namespace TVKKApp
{
    internal static class Program
    {
        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        public static void Main(string[] args)
        {
            // MUST be the very first call in Main so Velopack install/update/uninstall
            // hooks execute and exit early without launching the shell UI or Volume2.
            VelopackApp.Build()
                .OnAfterInstallFastCallback((v) => AutoSetShellAndRestartOnInstall())
                .Run();

            MainForm.LogLaunch("==================================================");
            MainForm.LogLaunch("TVKK application starting...");

            // ── Crash Recovery ────────────────────────────────────────────────
            // When this app is set as the Windows shell (replacing Explorer), any
            // unhandled crash leaves the user on a permanent black screen with no
            // keyboard or mouse access.  These handlers catch every unhandled error,
            // write a crash log next to the executable, and automatically restart
            // the launcher so the user is never permanently locked out.
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            Application.ThreadException += (s, ex) =>
            {
                LogCrash("ThreadException", ex.Exception?.ToString());
                HandleCriticalCrash(ex.Exception);
            };

            AppDomain.CurrentDomain.UnhandledException += (s, ex) =>
            {
                LogCrash("UnhandledException", ex.ExceptionObject?.ToString());
                HandleCriticalCrash(ex.ExceptionObject as Exception);
            };

            TaskScheduler.UnobservedTaskException += (s, ex) =>
            {
                LogCrash("UnobservedTaskException", ex.Exception?.ToString());
                ex.SetObserved();
            };

            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            MainForm.LogLaunch("Running Application.Run(new MainForm())...");
            Application.Run(new MainForm());
        }

        private static void AutoSetShellAndRestartOnInstall()
        {
            try
            {
                string shellExe = AppPaths.GetShellExecutablePath();
                if (string.IsNullOrEmpty(shellExe)) return;
                string shellValue = $"\"{shellExe}\"";
                MainForm.LogLaunch($"Velopack OnAfterInstallFastCallback: setting Shell to {shellValue} and restarting...");

                try
                {
                    using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon", true))
                    {
                        if (key != null)
                        {
                            key.SetValue("Shell", shellValue);
                            string shutdownExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe");
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = shutdownExe,
                                Arguments = "/r /f /t 0",
                                UseShellExecute = false,
                                CreateNoWindow = true
                            });
                            return;
                        }
                    }
                }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }

                // Fallback: elevate reg.exe directly via UAC (no cmd.exe shell parsing), then reboot
                string regExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "reg.exe");
                string shutdownPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "shutdown.exe");
                string regArgs = $"add \"HKLM\\SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Winlogon\" /v Shell /t REG_SZ /d \"{shellValue.Replace("\"", "\\\"")}\" /f";
                bool regOk = false;
                using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = regExe,
                    Arguments = regArgs,
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                }))
                {
                    if (proc != null && proc.WaitForExit(30000))
                        regOk = proc.ExitCode == 0;
                }
                if (regOk)
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = shutdownPath,
                        Arguments = "/r /f /t 0",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                }
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"AutoSetShellAndRestartOnInstall failed: {ex.Message}");
            }
        }

        private static void HandleCriticalCrash(Exception ex)
        {
            try
            {
                string errMsg = ex != null ? ex.ToString() : "Unknown exception";
                MainForm.LogLaunch($"CRITICAL CRASH OCCURRED:\n{errMsg}");

                // Detect if running as the Windows Shell by checking if explorer is running
                bool isShell = System.Diagnostics.Process.GetProcessesByName("explorer").Length == 0;
                string msg = $"TVKK Launcher encountered a critical error: {(ex != null ? ex.Message : "Unknown error")}\n\n";
                if (isShell)
                {
                    msg += "The application is running as the Windows Shell replacement.\n\nWould you like to start Windows Explorer (explorer.exe) to restore your standard desktop?";
                    DialogResult res = MessageBox.Show(msg, "Critical Crash Recovery", MessageBoxButtons.YesNo, MessageBoxIcon.Error);
                    if (res == DialogResult.Yes)
                    {
                        try
                        {
                            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                                UseShellExecute = true
                            });
                        }
                        catch { }
                        Environment.Exit(1);
                        return;
                    }
                }
                else
                {
                    MessageBox.Show(msg, "Critical Crash", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            catch { }

            // Default fallback if explorer wasn't launched or we chose not to: attempt restart to keep shell running
            try
            {
                string self = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(self))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(self) { UseShellExecute = false });
            }
            catch { }
            Environment.Exit(1);
        }

        private static void LogCrash(string type, string detail)
        {
            try
            {
                string logFile = AppPaths.CrashLogFile;
                var fi = new FileInfo(logFile);
                if (fi.Exists && fi.Length > 10 * 1024 * 1024)
                {
                    string oldLog = Path.Combine(AppPaths.DataRoot, "crash.old.log");
                    try { File.Delete(oldLog); } catch { }
                    try { File.Move(logFile, oldLog); } catch { }
                }

                File.AppendAllText(logFile,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {type}:\r\n{detail}\r\n\r\n");
            }
            catch { /* never throw inside an error handler */ }
        }
    }
}

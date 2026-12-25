using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace WindowsTVSetup
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool silent = args != null && args.Any(a =>
                string.Equals(a, "/s", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "-s", StringComparison.OrdinalIgnoreCase));

            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string[] dataRoots = new[]
            {
                baseDir,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsTV", "UserData")
            };

            try
            {
                foreach (string root in dataRoots)
                {
                    if (!Directory.Exists(root)) continue;

                    string[] settingFiles = new[]
                    {
                        Path.Combine(root, "zoom_settings_dark.txt"),
                        Path.Combine(root, "zoom_settings_light.txt"),
                        Path.Combine(root, "zoom_settings.txt"),
                        Path.Combine(root, "recent.json"),
                        Path.Combine(root, "programs_cache.json")
                    };

                    foreach (string file in settingFiles)
                    {
                        if (File.Exists(file))
                        {
                            File.Delete(file);
                        }
                    }

                    string webViewDataDir = Path.Combine(root, "tvkk.WebView2Data");
                    string localStorageDir = Path.Combine(webViewDataDir, "EBWebView", "Default", "Local Storage");
                    string sessionStorageDir = Path.Combine(webViewDataDir, "EBWebView", "Default", "Session Storage");

                    // Clear WebView2 localStorage (equivalent to localStorage.clear() without launching the app)
                    if (Directory.Exists(webViewDataDir))
                    {
                        try
                        {
                            Directory.Delete(webViewDataDir, true);
                        }
                        catch
                        {
                            if (Directory.Exists(localStorageDir)) Directory.Delete(localStorageDir, true);
                            if (Directory.Exists(sessionStorageDir)) Directory.Delete(sessionStorageDir, true);
                        }
                    }
                }

                if (!silent)
                {
                    MessageBox.Show(
                        "WindowsTV settings and local data have been reset to defaults.",
                        "Setup PC - Reset Complete",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    MessageBox.Show(
                        "Failed to reset settings (make sure WindowsTV is closed):\n\n" + ex.Message,
                        "Setup PC - Reset Error",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                Environment.ExitCode = 1;
            }
        }
    }
}

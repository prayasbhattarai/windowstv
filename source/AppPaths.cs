using System;
using System.IO;
using System.Reflection;

namespace TVKKApp
{
    /// <summary>
    /// Centralizes binary directory vs persistent user-data directory resolution.
    /// Under Velopack, binaries live in %LocalAppData%\WindowsTV\current\ which is
    /// wiped and replaced on every update. Persistent user state lives alongside it
    /// in %LocalAppData%\WindowsTV\UserData\ so updates never delete profiles, apps,
    /// wallpapers, WebView2 storage, or settings.
    /// </summary>
    internal static class AppPaths
    {
        public static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        private static readonly Lazy<bool> _isVelopack = new Lazy<bool>(() =>
        {
            try
            {
                string dirName = Path.GetFileName(BaseDir);
                if (!string.Equals(dirName, "current", StringComparison.OrdinalIgnoreCase))
                    return false;
                string parent = Path.GetDirectoryName(BaseDir);
                return !string.IsNullOrEmpty(parent) && File.Exists(Path.Combine(parent, "Update.exe"));
            }
            catch
            {
                return false;
            }
        });

        private static readonly Lazy<string> _dataRoot = new Lazy<string>(ResolveDataRoot);

        public static bool IsVelopackInstalled => _isVelopack.Value;

        /// <summary>
        /// Returns the parent install root when running under Velopack (e.g. %LocalAppData%\WindowsTV),
        /// or BaseDir otherwise.
        /// </summary>
        public static string InstallRoot => IsVelopackInstalled
            ? (Path.GetDirectoryName(BaseDir) ?? BaseDir)
            : BaseDir;

        /// <summary>
        /// Returns the directory where all mutable user state should be stored.
        /// </summary>
        public static string DataRoot => _dataRoot.Value;

        public static string WebView2DataDir => Path.Combine(DataRoot, "tvkk.WebView2Data");
        public static string RecentAppsFile => Path.Combine(DataRoot, "recent.json");
        public static string ProgramsCacheFile => Path.Combine(DataRoot, "programs_cache.json");
        public static string ZoomSettingsDarkFile => Path.Combine(DataRoot, "zoom_settings_dark.txt");
        public static string ZoomSettingsLightFile => Path.Combine(DataRoot, "zoom_settings_light.txt");
        public static string ZoomSettingsLegacyFile => Path.Combine(DataRoot, "zoom_settings.txt");
        public static string CustomWallpapersDir => Path.Combine(DataRoot, "custom_wallpapers");
        public static string LaunchLogFile => Path.Combine(DataRoot, "tvkk_launch.log");
        public static string CrashLogFile => Path.Combine(DataRoot, "crash.log");

        /// <summary>
        /// Returns the stable executable path to register in Winlogon\Shell.
        /// When running under Velopack, returns the root-level stub (one folder above current\)
        /// so Winlogon\Shell never breaks when updates replace current\.
        /// </summary>
        public static string GetShellExecutablePath(string fallbackExePath = null)
        {
            if (IsVelopackInstalled)
            {
                string currentExeName = Path.GetFileName(fallbackExePath ?? Assembly.GetEntryAssembly()?.Location ?? "tvkkv4.1.exe");
                if (currentExeName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    currentExeName = Path.ChangeExtension(currentExeName, ".exe");

                string rootStub = Path.Combine(InstallRoot, currentExeName);
                if (File.Exists(rootStub))
                    return rootStub;

                string[] tvkkStubs = Directory.GetFiles(InstallRoot, "tvkk*.exe", SearchOption.TopDirectoryOnly);
                if (tvkkStubs.Length > 0)
                    return tvkkStubs[0];
            }

            return !string.IsNullOrEmpty(fallbackExePath) && File.Exists(fallbackExePath)
                ? fallbackExePath
                : Path.Combine(BaseDir, "tvkkv4.1.exe");
        }

        public static string GetCurrentVersionString()
        {
            try
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null)
                    return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
            }
            catch { }
            return "4.1.0";
        }

        private static string ResolveDataRoot()
        {
            string preferred;
            if (IsVelopackInstalled)
            {
                preferred = Path.Combine(InstallRoot, "UserData");
            }
            else if (IsDirectoryWritable(BaseDir))
            {
                preferred = BaseDir;
            }
            else
            {
                preferred = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WindowsTV",
                    "UserData");
            }

            try
            {
                Directory.CreateDirectory(preferred);
                if (IsVelopackInstalled)
                {
                    MigrateLegacyData(BaseDir, preferred);
                }
            }
            catch
            {
                // Fallback to LocalAppData\WindowsTV\UserData if anything fails
                preferred = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "WindowsTV",
                    "UserData");
                try { Directory.CreateDirectory(preferred); } catch { }
            }

            return preferred;
        }

        private static bool IsDirectoryWritable(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".wtv_write_test");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static void MigrateLegacyData(string oldDir, string newDir)
        {
            if (string.Equals(Path.GetFullPath(oldDir), Path.GetFullPath(newDir), StringComparison.OrdinalIgnoreCase))
                return;

            string[] files =
            {
                "recent.json",
                "programs_cache.json",
                "zoom_settings_dark.txt",
                "zoom_settings_light.txt",
                "zoom_settings.txt"
            };

            foreach (string name in files)
            {
                try
                {
                    string src = Path.Combine(oldDir, name);
                    string dst = Path.Combine(newDir, name);
                    if (File.Exists(src) && !File.Exists(dst))
                        File.Copy(src, dst, false);
                }
                catch { }
            }

            // Copy WebView2 profile once if not present in UserData
            try
            {
                string srcWv = Path.Combine(oldDir, "tvkk.WebView2Data");
                string dstWv = Path.Combine(newDir, "tvkk.WebView2Data");
                if (Directory.Exists(srcWv) && !Directory.Exists(dstWv))
                {
                    CopyDirectoryRecursive(srcWv, dstWv);
                }
            }
            catch { }
        }

        private static void CopyDirectoryRecursive(string sourceDir, string destDir)
        {
            Directory.CreateDirectory(destDir);
            foreach (string file in Directory.GetFiles(sourceDir))
            {
                string dstFile = Path.Combine(destDir, Path.GetFileName(file));
                File.Copy(file, dstFile, false);
            }
            foreach (string subDir in Directory.GetDirectories(sourceDir))
            {
                string dstSub = Path.Combine(destDir, Path.GetFileName(subDir));
                CopyDirectoryRecursive(subDir, dstSub);
            }
        }
    }
}

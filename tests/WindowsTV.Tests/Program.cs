using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using TVKKApp;

namespace WindowsTV.Tests
{
    internal static class Program
    {
        private static int _passed = 0;
        private static int _failed = 0;

        private static void Check(string name, bool condition, string detail = "")
        {
            if (condition)
            {
                _passed++;
                Console.WriteLine($"PASS: {name}");
            }
            else
            {
                _failed++;
                Console.WriteLine($"FAIL: {name}" + (string.IsNullOrEmpty(detail) ? "" : $" ({detail})"));
            }
        }

        private static int Main()
        {
            var asm = typeof(MainForm).Assembly;
            var fbType = asm.GetType("TVKKApp.FirebaseAuthService", throwOnError: true);
            var appPathsType = asm.GetType("TVKKApp.AppPaths", throwOnError: true);
            var mainFormType = typeof(MainForm);
            var altTabType = typeof(AltTabManager);

            // 1. FirebaseAuthService.BuildUserQuotaKey priority
            var buildKey = fbType.GetMethod("BuildUserQuotaKey", BindingFlags.NonPublic | BindingFlags.Static);
            Check("QuotaKey prefers uid over email and profile",
                (string)buildKey.Invoke(null, new object[] { "p1", "User@Gmail.com", "uid123" }) == "uid:uid123");
            Check("QuotaKey falls back to lowercased email",
                (string)buildKey.Invoke(null, new object[] { "p1", " User@Gmail.com ", "" }) == "email:user@gmail.com");
            Check("QuotaKey falls back to profileId",
                (string)buildKey.Invoke(null, new object[] { "prof_1", "", "" }) == "profile:prof_1");
            Check("QuotaKey falls back to default",
                (string)buildKey.Invoke(null, new object[] { "", "", "" }) == "default");

            // 2. FirebaseAuthService DPAPI round-trip
            var protect = fbType.GetMethod("ProtectForCurrentUser", BindingFlags.NonPublic | BindingFlags.Static);
            var unprotect = fbType.GetMethod("UnprotectForCurrentUser", BindingFlags.NonPublic | BindingFlags.Static);
            string sampleSecret = "{\"refreshToken\":\"test-token-12345\",\"email\":\"test@example.com\"}";
            byte[] plainBytes = Encoding.UTF8.GetBytes(sampleSecret);
            byte[] encBytes = (byte[])protect.Invoke(null, new object[] { plainBytes });
            Check("DPAPI output differs from plaintext",
                encBytes != null && encBytes.Length > 0 && !Encoding.UTF8.GetString(encBytes).Contains("test-token-12345"));
            byte[] decBytes = (byte[])unprotect.Invoke(null, new object[] { encBytes });
            Check("DPAPI round-trip recovers exact plaintext",
                Encoding.UTF8.GetString(decBytes) == sampleSecret);

            // 3. FirebaseAuthService.FormatRetryAfter
            var fmtRetry = fbType.GetMethod("FormatRetryAfter", BindingFlags.NonPublic | BindingFlags.Static);
            long nowMs = 1_000_000_000_000L;
            long oneHourLater = nowMs - (23L * 3600L * 1000L);
            string retryHour = (string)fmtRetry.Invoke(null, new object[] { oneHourLater, nowMs });
            Check("FormatRetryAfter formats hours cleanly", retryHour.Contains("1h"), $"got '{retryHour}'");
            long tenMinLater = nowMs - ((24L * 3600L - 600L) * 1000L);
            string retryMin = (string)fmtRetry.Invoke(null, new object[] { tenMinLater, nowMs });
            Check("FormatRetryAfter formats minutes cleanly", retryMin.Contains("10m"), $"got '{retryMin}'");

            // 4. MainForm.DetectAllowedWallpaperExtension
            var detectExt = mainFormType.GetMethod("DetectAllowedWallpaperExtension", BindingFlags.NonPublic | BindingFlags.Static);
            Check("Wallpaper magic allows JPEG",
                (string)detectExt.Invoke(null, new object[] { new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0, 0, 0 } }) == ".jpg");
            Check("Wallpaper magic allows PNG",
                (string)detectExt.Invoke(null, new object[] { new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0 } }) == ".png");
            Check("Wallpaper magic allows WEBP",
                (string)detectExt.Invoke(null, new object[] { new byte[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F', 0, 0, 0, 0, (byte)'W', (byte)'E', (byte)'B', (byte)'P' } }) == ".webp");
            Check("Wallpaper magic rejects PE/EXE header",
                detectExt.Invoke(null, new object[] { new byte[] { (byte)'M', (byte)'Z', 0x90, 0, 3, 0, 0, 0, 4, 0, 0, 0 } }) == null);
            Check("Wallpaper magic rejects short buffer",
                detectExt.Invoke(null, new object[] { new byte[] { 0xFF, 0xD8, 0xFF } }) == null);

            // 5. MainForm.HasRunningProcess (disposes Process[] cleanly)
            var hasProc = mainFormType.GetMethod("HasRunningProcess", BindingFlags.NonPublic | BindingFlags.Static);
            Check("HasRunningProcess returns false for nonexistent process",
                !(bool)hasProc.Invoke(null, new object[] { "__wtv_nonexistent_proc_99999__" }));
            Check("HasRunningProcess detects current process",
                (bool)hasProc.Invoke(null, new object[] { System.Diagnostics.Process.GetCurrentProcess().ProcessName }));

            // 6. AltTabManager bounded _iconCache eviction
            var storeIcon = altTabType.GetMethod("StoreIconInCache", BindingFlags.NonPublic | BindingFlags.Static);
            var iconCacheField = altTabType.GetField("_iconCache", BindingFlags.NonPublic | BindingFlags.Static);
            var iconCache = (ConcurrentDictionary<string, string>)iconCacheField.GetValue(null);
            iconCache.Clear();
            for (int i = 0; i < 200; i++)
            {
                storeIcon.Invoke(null, new object[] { $"app_{i}.exe", $"data:image/png;base64,ICON_{i}" });
            }
            Check("AltTabManager _iconCache stays bounded <= 128 after 200 inserts",
                iconCache.Count <= 128 && iconCache.Count > 0, $"count={iconCache.Count}");
            iconCache.Clear();

            // 7. AltTabManager CloseTargetWindow null-safety & idempotent Dispose
            var mgr = new AltTabManager(IntPtr.Zero);
            mgr.Dispose();
            mgr.Dispose(); // idempotent
            bool closeThrew = false;
            try
            {
                mgr.CloseTargetWindow("999999999");
            }
            catch (Exception ex)
            {
                closeThrew = true;
                Console.WriteLine("  CloseTargetWindow threw: " + ex);
            }
            Check("AltTabManager CloseTargetWindow is null-safe after Dispose", !closeThrew);
            Check("AltTabManager IsSwitcherActive is false after Dispose", !mgr.IsSwitcherActive);
            Check("AltTabManager CachedWindows is null after Dispose", mgr.CachedWindows == null);

            // 8. AltTabManager.IsMostlyBlankFrame rejects solid black/white frames and accepts varied frames
            var isBlank = altTabType.GetMethod("IsMostlyBlankFrame", BindingFlags.NonPublic | BindingFlags.Static);
            using (var blackBmp = new System.Drawing.Bitmap(64, 48))
            using (var whiteBmp = new System.Drawing.Bitmap(64, 48))
            using (var variedBmp = new System.Drawing.Bitmap(64, 48))
            {
                using (var g = System.Drawing.Graphics.FromImage(blackBmp)) g.Clear(System.Drawing.Color.Black);
                using (var g = System.Drawing.Graphics.FromImage(whiteBmp)) g.Clear(System.Drawing.Color.White);
                using (var g = System.Drawing.Graphics.FromImage(variedBmp))
                {
                    g.Clear(System.Drawing.Color.FromArgb(20, 30, 50));
                    g.FillRectangle(System.Drawing.Brushes.Orange, 8, 8, 24, 16);
                    g.FillRectangle(System.Drawing.Brushes.LightGreen, 34, 22, 22, 18);
                }
                Check("IsMostlyBlankFrame rejects solid black frame", (bool)isBlank.Invoke(null, new object[] { blackBmp }));
                Check("IsMostlyBlankFrame rejects solid white frame", (bool)isBlank.Invoke(null, new object[] { whiteBmp }));
                Check("IsMostlyBlankFrame accepts varied content frame", !(bool)isBlank.Invoke(null, new object[] { variedBmp }));
            }

            // 9. AppPaths.GetCurrentVersionString returns valid semver-like string
            var getVer = appPathsType.GetMethod("GetCurrentVersionString", BindingFlags.Public | BindingFlags.Static);
            string ver = (string)getVer.Invoke(null, null);
            Check("AppPaths.GetCurrentVersionString returns non-empty version", !string.IsNullOrWhiteSpace(ver) && ver.Contains("."), $"got '{ver}'");

            Console.WriteLine();
            Console.WriteLine($"Summary: {_passed} passed, {_failed} failed");
            return _failed == 0 ? 0 : 1;
        }
    }
}

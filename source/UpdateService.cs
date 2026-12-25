using System;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Velopack;
using Velopack.Sources;

namespace TVKKApp
{
    /// <summary>
    /// Manages Velopack update checks, delta downloads, and shell-safe restart handoffs
    /// against GitHub Releases (prayasbhattarai/windowstv).
    /// </summary>
    internal sealed class UpdateService
    {
        public const string GithubRepoUrl = "https://github.com/prayasbhattarai/windowstv";
        public const string SplashCloseEventName = @"Local\WindowsTV_UpdateSplashClose";

        private readonly Action<object> _notifyUi;
        private readonly Action _beforeApplyExit;
        private UpdateManager _manager;
        private UpdateInfo _pendingUpdate;
        private bool _isChecking;
        private bool _isDownloading;
        private bool _isApplying;

        public bool IsInstalled => _manager != null && _manager.IsInstalled;
        public string CurrentVersion => AppPaths.GetCurrentVersionString();

        public UpdateService(Action<object> notifyUi, Action beforeApplyExit)
        {
            _notifyUi = notifyUi;
            _beforeApplyExit = beforeApplyExit;

            try
            {
                var source = new GithubSource(GithubRepoUrl, null, false);
                _manager = new UpdateManager(source);
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"[Updater] Failed to initialize UpdateManager: {ex.Message}");
            }
        }

        public static void SignalSplashClose()
        {
            try
            {
                using (var ev = EventWaitHandle.OpenExisting(SplashCloseEventName))
                {
                    ev.Set();
                }
            }
            catch { }
        }

        public void PushInitialStatus()
        {
            Emit(new
            {
                state = _pendingUpdate != null ? "available" : "idle",
                installed = IsInstalled,
                currentVersion = CurrentVersion,
                availableVersion = _pendingUpdate?.TargetFullRelease?.Version?.ToString() ?? "",
                progress = 0,
                message = IsInstalled
                    ? "Ready to check for updates"
                    : "Dev/unpackaged mode — install via Velopack Setup to enable auto-updates"
            });
        }

        public Task CheckForUpdatesAsync(bool silentIfUpToDate = false)
        {
            if (_isChecking || _isDownloading || _isApplying)
                return Task.CompletedTask;

            return Task.Run(async () =>
            {
                _isChecking = true;
                try
                {
                    if (_manager == null || !_manager.IsInstalled)
                    {
                        if (!silentIfUpToDate)
                        {
                            Emit(new
                            {
                                state = "not_installed",
                                installed = false,
                                currentVersion = CurrentVersion,
                                message = "Auto-updates are active when installed via WindowsTV Setup (Velopack)."
                            });
                        }
                        return;
                    }

                    if (!NetworkInterface.GetIsNetworkAvailable())
                    {
                        if (!silentIfUpToDate)
                        {
                            Emit(new
                            {
                                state = "error",
                                installed = true,
                                currentVersion = CurrentVersion,
                                message = "No internet connection available."
                            });
                        }
                        return;
                    }

                    if (!silentIfUpToDate)
                    {
                        Emit(new
                        {
                            state = "checking",
                            installed = true,
                            currentVersion = CurrentVersion,
                            message = "Checking GitHub Releases..."
                        });
                    }

                    var update = await _manager.CheckForUpdatesAsync().ConfigureAwait(false);
                    if (update == null || update.TargetFullRelease == null)
                    {
                        _pendingUpdate = null;
                        if (!silentIfUpToDate)
                        {
                            Emit(new
                            {
                                state = "up_to_date",
                                installed = true,
                                currentVersion = CurrentVersion,
                                message = $"You're up to date (v{CurrentVersion})."
                            });
                        }
                        return;
                    }

                    _pendingUpdate = update;
                    string nextVer = update.TargetFullRelease.Version.ToString();
                    string notes = update.TargetFullRelease.NotesMarkdown ?? "";
                    MainForm.LogLaunch($"[Updater] Update available: v{nextVer}");

                    Emit(new
                    {
                        state = "available",
                        installed = true,
                        currentVersion = CurrentVersion,
                        availableVersion = nextVer,
                        notes = notes,
                        progress = 0,
                        message = $"Update v{nextVer} is available."
                    });
                }
                catch (Velopack.Exceptions.NotInstalledException)
                {
                    if (!silentIfUpToDate)
                    {
                        Emit(new
                        {
                            state = "not_installed",
                            installed = false,
                            currentVersion = CurrentVersion,
                            message = "Running outside Velopack install directory."
                        });
                    }
                }
                catch (Exception ex)
                {
                    MainForm.LogLaunch($"[Updater] Check failed: {ex.Message}");
                    if (!silentIfUpToDate)
                    {
                        Emit(new
                        {
                            state = "error",
                            installed = IsInstalled,
                            currentVersion = CurrentVersion,
                            message = $"Update check failed: {ex.Message}"
                        });
                    }
                }
                finally
                {
                    _isChecking = false;
                }
            });
        }

        public Task DownloadPendingUpdateAsync()
        {
            if (_isDownloading || _isApplying || _pendingUpdate == null || _manager == null || !_manager.IsInstalled)
                return Task.CompletedTask;

            return Task.Run(async () =>
            {
                _isDownloading = true;
                string nextVer = _pendingUpdate.TargetFullRelease.Version.ToString();
                int lastReported = -1;
                try
                {
                    Emit(new
                    {
                        state = "downloading",
                        installed = true,
                        currentVersion = CurrentVersion,
                        availableVersion = nextVer,
                        progress = 0,
                        message = $"Downloading v{nextVer}..."
                    });

                    await _manager.DownloadUpdatesAsync(_pendingUpdate, progress =>
                    {
                        if (progress != lastReported && (progress == 100 || progress - lastReported >= 2))
                        {
                            lastReported = progress;
                            Emit(new
                            {
                                state = "downloading",
                                installed = true,
                                currentVersion = CurrentVersion,
                                availableVersion = nextVer,
                                progress = progress,
                                message = $"Downloading v{nextVer}... {progress}%"
                            });
                        }
                    }).ConfigureAwait(false);

                    MainForm.LogLaunch($"[Updater] Downloaded v{nextVer} successfully.");
                    Emit(new
                    {
                        state = "ready",
                        installed = true,
                        currentVersion = CurrentVersion,
                        availableVersion = nextVer,
                        progress = 100,
                        message = $"v{nextVer} is ready to install."
                    });
                }
                catch (Exception ex)
                {
                    MainForm.LogLaunch($"[Updater] Download failed: {ex.Message}");
                    Emit(new
                    {
                        state = "error",
                        installed = true,
                        currentVersion = CurrentVersion,
                        availableVersion = nextVer,
                        message = $"Download failed: {ex.Message}"
                    });
                }
                finally
                {
                    _isDownloading = false;
                }
            });
        }

        public void ApplyPendingUpdateAndRestart()
        {
            if (_isApplying || _pendingUpdate == null || _manager == null || !_manager.IsInstalled)
                return;

            _isApplying = true;
            string nextVer = _pendingUpdate.TargetFullRelease.Version.ToString();

            try
            {
                Emit(new
                {
                    state = "applying",
                    installed = true,
                    currentVersion = CurrentVersion,
                    availableVersion = nextVer,
                    progress = 100,
                    message = $"Installing v{nextVer}... Restarting WindowsTV"
                });

                // Launch zero-black-screen splash from %TEMP% so current\ has zero locks
                LaunchTempSplash(nextVer);

                // Close companion helpers (Volume2, etc.) running from current\
                StopBundledCompanionProcesses();

                // Let MainForm dispose WebView2, timers, remote server, and hooks
                try { _beforeApplyExit?.Invoke(); } catch { }

                MainForm.LogLaunch($"[Updater] Applying v{nextVer} via Velopack WaitExitThenApplyUpdates...");
                _manager.WaitExitThenApplyUpdates(_pendingUpdate.TargetFullRelease, silent: true, restart: true);

                // Exit promptly so Update.exe swaps current\ cleanly well within its 60s timeout
                Environment.Exit(0);
            }
            catch (Exception ex)
            {
                _isApplying = false;
                SignalSplashClose();
                MainForm.LogLaunch($"[Updater] Apply failed: {ex.Message}");
                Emit(new
                {
                    state = "error",
                    installed = true,
                    currentVersion = CurrentVersion,
                    availableVersion = nextVer,
                    message = $"Failed to apply update: {ex.Message}"
                });
            }
        }

        private static void LaunchTempSplash(string targetVersion)
        {
            try
            {
                string srcSplash = Path.Combine(AppPaths.BaseDir, "UpdateSplash.exe");
                if (!File.Exists(srcSplash)) return;

                string tempDir = Path.Combine(Path.GetTempPath(), "WindowsTV_Update");
                Directory.CreateDirectory(tempDir);
                string tempSplash = Path.Combine(tempDir, "UpdateSplash.exe");
                File.Copy(srcSplash, tempSplash, true);

                Process.Start(new ProcessStartInfo
                {
                    FileName = tempSplash,
                    Arguments = $"\"v{targetVersion}\"",
                    WorkingDirectory = tempDir,
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"[Updater] Temp splash launch failed (non-critical): {ex.Message}");
            }
        }

        private static void StopBundledCompanionProcesses()
        {
            string baseDirNorm = Path.GetFullPath(AppPaths.BaseDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string[] names = { "Volume2", "Volume2PM", "wqc", "bqc" };

            foreach (string name in names)
            {
                try
                {
                    foreach (var proc in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            string mod = proc.MainModule?.FileName;
                            if (string.IsNullOrEmpty(mod) || mod.StartsWith(baseDirNorm, StringComparison.OrdinalIgnoreCase))
                            {
                                proc.Kill();
                                proc.WaitForExit(1500);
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
            }
        }

        private void Emit(object payload)
        {
            try { _notifyUi?.Invoke(payload); } catch { }
        }
    }
}

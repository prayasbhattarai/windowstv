using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NuGet.Versioning;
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
        public const string LatestDownloadBaseUrl = GithubRepoUrl + "/releases/latest/download";
        public const string SplashCloseEventName = @"Local\WindowsTV_UpdateSplashClose";

        private readonly Action<object> _notifyUi;
        private readonly Action _beforeApplyExit;
        private UpdateManager _manager;
        private UpdateInfo _pendingUpdate;
        private (string Version, string FileName, long Size)? _devPendingRelease;
        private bool _isChecking;
        private bool _isDownloading;
        private bool _isApplying;
        private object _lastPayload;

        public bool IsInstalled => _manager != null && _manager.IsInstalled;
        public string CurrentVersion => AppPaths.GetCurrentVersionString();

        public UpdateService(Action<object> notifyUi, Action beforeApplyExit)
        {
            _notifyUi = notifyUi;
            _beforeApplyExit = beforeApplyExit;

            try
            {
                // Use GitHub's direct releases/latest/download CDN via SimpleWebSource so update
                // checks never hit api.github.com's 60 req/hr unauthenticated 403 rate limit.
                var source = new SimpleWebSource(LatestDownloadBaseUrl);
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
            if (_lastPayload != null)
            {
                Emit(_lastPayload);
                return;
            }

            Emit(new
            {
                state = _pendingUpdate != null || _devPendingRelease != null ? "available" : "idle",
                installed = IsInstalled,
                currentVersion = CurrentVersion,
                availableVersion = _pendingUpdate?.TargetFullRelease?.Version?.ToString() ?? _devPendingRelease?.Version ?? "",
                progress = 0,
                message = IsInstalled
                    ? "Ready to check for updates"
                    : "Local test mode — ready to check GitHub Releases"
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
                        await CheckUpdatesDevModeAsync(silentIfUpToDate).ConfigureAwait(false);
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
            if (_isDownloading || _isApplying)
                return Task.CompletedTask;
            if ((_manager == null || !_manager.IsInstalled) && _devPendingRelease != null)
                return DownloadDevModeAsync();
            if (_pendingUpdate == null || _manager == null || !_manager.IsInstalled)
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

                    await _manager.DownloadUpdatesAsync(_pendingUpdate, rawProgress =>
                    {
                        int progress = Math.Max(0, Math.Min(100, rawProgress));
                        if (progress != lastReported)
                        {
                            lastReported = progress;
                            string msg = progress >= 100
                                ? $"Preparing v{nextVer}..."
                                : $"Downloading v{nextVer}... {progress}%";
                            Emit(new
                            {
                                state = "downloading",
                                installed = true,
                                currentVersion = CurrentVersion,
                                availableVersion = nextVer,
                                progress = progress,
                                message = msg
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
            if (_isApplying)
                return;
            if (_manager == null || !_manager.IsInstalled)
            {
                Emit(new
                {
                    state = "up_to_date",
                    installed = false,
                    currentVersion = CurrentVersion,
                    message = "Local test download verified! Install via WindowsTV Setup to apply live updates."
                });
                return;
            }
            if (_pendingUpdate == null)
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

        private async Task CheckUpdatesDevModeAsync(bool silentIfUpToDate)
        {
            if (!silentIfUpToDate)
            {
                Emit(new
                {
                    state = "checking",
                    installed = false,
                    currentVersion = CurrentVersion,
                    message = "Checking GitHub Releases (local test)..."
                });
            }

            using (var http = new HttpClient())
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsTV-Updater/1.0");
                http.Timeout = TimeSpan.FromSeconds(15);
                string json = await http.GetStringAsync($"{GithubRepoUrl}/releases/latest/download/releases.win.json").ConfigureAwait(false);

                using (var doc = JsonDocument.Parse(json))
                {
                    if (!doc.RootElement.TryGetProperty("Assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                        throw new InvalidOperationException("Invalid releases.win.json feed.");

                    SemanticVersion.TryParse(CurrentVersion, out var localVer);
                    SemanticVersion bestVer = null;
                    string bestFile = null;
                    long bestSize = 0;

                    foreach (var asset in assets.EnumerateArray())
                    {
                        string type = asset.TryGetProperty("Type", out var tProp) ? tProp.GetString() : "";
                        if (!string.Equals(type, "Full", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(type, "Delta", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string verStr = asset.TryGetProperty("Version", out var vProp) ? vProp.GetString() : null;
                        string file = asset.TryGetProperty("FileName", out var fProp) ? fProp.GetString() : null;
                        long size = asset.TryGetProperty("Size", out var sProp) && sProp.TryGetInt64(out long sv) ? sv : 0;
                        if (string.IsNullOrEmpty(verStr) || string.IsNullOrEmpty(file)) continue;

                        if (SemanticVersion.TryParse(verStr, out var parsed))
                        {
                            // Prefer Delta over Full for same version so local download test is fast
                            if (bestVer == null || parsed > bestVer ||
                                (parsed == bestVer && string.Equals(type, "Delta", StringComparison.OrdinalIgnoreCase)))
                            {
                                bestVer = parsed;
                                bestFile = file;
                                bestSize = size;
                            }
                        }
                    }

                    if (bestVer != null && (localVer == null || bestVer > localVer))
                    {
                        _devPendingRelease = (bestVer.ToString(), bestFile, bestSize);
                        Emit(new
                        {
                            state = "available",
                            installed = false,
                            currentVersion = CurrentVersion,
                            availableVersion = bestVer.ToString(),
                            progress = 0,
                            message = $"Update v{bestVer} is available (local test)."
                        });
                    }
                    else
                    {
                        _devPendingRelease = null;
                        if (!silentIfUpToDate)
                        {
                            Emit(new
                            {
                                state = "up_to_date",
                                installed = false,
                                currentVersion = CurrentVersion,
                                message = $"You're up to date (v{CurrentVersion}) [Local Test]."
                            });
                        }
                    }
                }
            }
        }

        private Task DownloadDevModeAsync()
        {
            var rel = _devPendingRelease.Value;
            return Task.Run(async () =>
            {
                _isDownloading = true;
                int lastReported = -1;
                try
                {
                    Emit(new
                    {
                        state = "downloading",
                        installed = false,
                        currentVersion = CurrentVersion,
                        availableVersion = rel.Version,
                        progress = 0,
                        message = $"Downloading v{rel.Version}..."
                    });

                    string safeFileName = Path.GetFileName(rel.FileName);
                    if (string.IsNullOrWhiteSpace(safeFileName) || !SemanticVersion.TryParse(rel.Version, out var parsedVer))
                        throw new InvalidOperationException("Invalid update release metadata.");

                    string url = $"{LatestDownloadBaseUrl}/{Uri.EscapeDataString(safeFileName)}";
                    if (!Uri.TryCreate(url, UriKind.Absolute, out var dlUri) ||
                        dlUri.Scheme != Uri.UriSchemeHttps ||
                        !string.Equals(dlUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Untrusted update download URL.");

                    string testDir = Path.Combine(Path.GetTempPath(), "WindowsTV_DevUpdateTest");
                    Directory.CreateDirectory(testDir);
                    string fullTestRoot = Path.GetFullPath(testDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    string destFile = Path.GetFullPath(Path.Combine(testDir, safeFileName));
                    if (!destFile.StartsWith(fullTestRoot, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Invalid update file path.");

                    using (var http = new HttpClient())
                    {
                        http.DefaultRequestHeaders.UserAgent.ParseAdd("WindowsTV-Updater/1.0");
                        using (var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                        {
                            resp.EnsureSuccessStatusCode();
                            long total = resp.Content.Headers.ContentLength ?? rel.Size;
                            using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var dst = File.Create(destFile))
                            {
                                byte[] buf = new byte[65536];
                                long readTotal = 0;
                                int read;
                                while ((read = await src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                                {
                                    await dst.WriteAsync(buf, 0, read).ConfigureAwait(false);
                                    readTotal += read;
                                    int pct = total > 0 ? (int)Math.Min(100, (readTotal * 100L) / total) : 0;
                                    if (pct != lastReported)
                                    {
                                        lastReported = pct;
                                        Emit(new
                                        {
                                            state = "downloading",
                                            installed = false,
                                            currentVersion = CurrentVersion,
                                            availableVersion = rel.Version,
                                            progress = pct,
                                            message = $"Downloading v{rel.Version}... {pct}%"
                                        });
                                    }
                                }
                            }
                        }
                    }

                    Emit(new
                    {
                        state = "ready",
                        installed = false,
                        currentVersion = CurrentVersion,
                        availableVersion = rel.Version,
                        progress = 100,
                        message = $"v{rel.Version} downloaded (local test ready)."
                    });
                }
                catch (Exception ex)
                {
                    Emit(new
                    {
                        state = "error",
                        installed = false,
                        currentVersion = CurrentVersion,
                        availableVersion = rel.Version,
                        message = $"Download failed: {ex.Message}"
                    });
                }
                finally
                {
                    _isDownloading = false;
                }
            });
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
            _lastPayload = payload;
            try { _notifyUi?.Invoke(payload); } catch { }
        }
    }
}

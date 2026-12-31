using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TVKKApp
{
    /// <summary>
    /// Handles Firebase Google (Gmail) Sign-In and password-reset verification via
    /// loopback OAuth 2.0 (PKCE) + Firebase Identity Toolkit REST API.
    /// </summary>
    internal sealed class FirebaseAuthService
    {
        public sealed class FirebaseConfig
        {
            public string apiKey { get; set; } = "";
            public string authDomain { get; set; } = "";
            public string projectId { get; set; } = "";
            public string clientId { get; set; } = "";
            public string clientSecret { get; set; } = "";
        }

        public sealed class FirebaseAccount
        {
            public string uid { get; set; } = "";
            public string email { get; set; } = "";
            public bool emailVerified { get; set; } = false;
            public string displayName { get; set; } = "";
            public string photoUrl { get; set; } = "";
            public string refreshToken { get; set; } = "";
            public long signedInAt { get; set; }
        }

        public const int MaxResetAttemptsPerDay = 5;
        private static readonly TimeSpan ResetAttemptWindow = TimeSpan.FromHours(24);
        private static readonly object _attemptsLock = new object();

        private readonly Action<object> _notifyUi;
        private readonly Action _bringToFront;
        private FirebaseConfig _config;
        private FirebaseAccount _account;
        private CancellationTokenSource _authCts;

        private static string UserConfigPath => Path.Combine(AppPaths.DataRoot, "firebase_config.json");
        private static string BundledConfigPath => Path.Combine(AppPaths.BaseDir, "firebase_config.json");
        private static string AccountFilePath => Path.Combine(AppPaths.DataRoot, "firebase_account.json");
        private static string ResetAttemptsFilePath => Path.Combine(AppPaths.DataRoot, "forgot_password_attempts.json");

        public bool IsConfigured =>
            _config != null &&
            !string.IsNullOrWhiteSpace(_config.apiKey) &&
            !string.IsNullOrWhiteSpace(_config.clientId);

        public FirebaseAuthService(Action<object> notifyUi, Action bringToFront)
        {
            _notifyUi = notifyUi;
            _bringToFront = bringToFront;
            LoadConfig();
            LoadAccount();
        }

        public void LoadConfig()
        {
            try
            {
                string path = File.Exists(UserConfigPath) ? UserConfigPath : (File.Exists(BundledConfigPath) ? BundledConfigPath : null);
                if (!string.IsNullOrEmpty(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    _config = JsonSerializer.Deserialize<FirebaseConfig>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"[FirebaseAuth] Failed to load config: {ex.Message}");
            }
            if (_config == null) _config = new FirebaseConfig();
        }

        public bool SaveConfig(string jsonOrApiKey, string clientId = null, string clientSecret = null, string projectId = null)
        {
            try
            {
                FirebaseConfig cfg = null;
                string trimmed = (jsonOrApiKey ?? "").Trim();
                if (trimmed.StartsWith("{"))
                {
                    cfg = JsonSerializer.Deserialize<FirebaseConfig>(trimmed, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                else
                {
                    cfg = new FirebaseConfig
                    {
                        apiKey = trimmed,
                        clientId = (clientId ?? "").Trim(),
                        clientSecret = (clientSecret ?? "").Trim(),
                        projectId = (projectId ?? "").Trim()
                    };
                }

                if (cfg == null || string.IsNullOrWhiteSpace(cfg.apiKey) || string.IsNullOrWhiteSpace(cfg.clientId))
                    return false;

                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllText(UserConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
                _config = cfg;
                PushStatus();
                return true;
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"[FirebaseAuth] Failed to save config: {ex.Message}");
                return false;
            }
        }

        private struct DATA_BLOB
        {
            public int cbData;
            public IntPtr pbData;
        }

        private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(
            ref DATA_BLOB pDataIn,
            string szDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            ref DATA_BLOB pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(
            ref DATA_BLOB pDataIn,
            IntPtr ppszDataDescr,
            IntPtr pOptionalEntropy,
            IntPtr pvReserved,
            IntPtr pPromptStruct,
            int dwFlags,
            ref DATA_BLOB pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static byte[] ProtectForCurrentUser(byte[] plainBytes)
        {
            DATA_BLOB inBlob = new DATA_BLOB();
            DATA_BLOB outBlob = new DATA_BLOB();
            try
            {
                inBlob.cbData = plainBytes.Length;
                inBlob.pbData = Marshal.AllocHGlobal(plainBytes.Length);
                Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);
                if (!CryptProtectData(ref inBlob, "WindowsTV Firebase Account", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob))
                    throw new InvalidOperationException("DPAPI CryptProtectData failed.");
                byte[] encrypted = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, encrypted, 0, outBlob.cbData);
                return encrypted;
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        private static byte[] UnprotectForCurrentUser(byte[] protectedBytes)
        {
            DATA_BLOB inBlob = new DATA_BLOB();
            DATA_BLOB outBlob = new DATA_BLOB();
            try
            {
                inBlob.cbData = protectedBytes.Length;
                inBlob.pbData = Marshal.AllocHGlobal(protectedBytes.Length);
                Marshal.Copy(protectedBytes, 0, inBlob.pbData, protectedBytes.Length);
                if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob))
                    throw new InvalidOperationException("DPAPI CryptUnprotectData failed.");
                byte[] plain = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
                return plain;
            }
            finally
            {
                if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }

        private void LoadAccount()
        {
            try
            {
                if (File.Exists(AccountFilePath))
                {
                    string raw = File.ReadAllText(AccountFilePath, Encoding.UTF8);
                    bool migrated = false;
                    using (var doc = JsonDocument.Parse(raw))
                    {
                        if (doc.RootElement.TryGetProperty("protected", out var p) && p.ValueKind == JsonValueKind.True &&
                            doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String)
                        {
                            byte[] enc = Convert.FromBase64String(d.GetString() ?? "");
                            string plainJson = Encoding.UTF8.GetString(UnprotectForCurrentUser(enc));
                            _account = JsonSerializer.Deserialize<FirebaseAccount>(plainJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                        }
                        else
                        {
                            _account = JsonSerializer.Deserialize<FirebaseAccount>(raw, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                            migrated = _account != null;
                        }
                    }
                    if (migrated)
                    {
                        SaveAccount(_account);
                    }
                }
            }
            catch { }
        }

        private void SaveAccount(FirebaseAccount acc)
        {
            _account = acc;
            try
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                if (acc == null)
                {
                    if (File.Exists(AccountFilePath)) File.Delete(AccountFilePath);
                }
                else
                {
                    string plainJson = JsonSerializer.Serialize(acc);
                    byte[] enc = ProtectForCurrentUser(Encoding.UTF8.GetBytes(plainJson));
                    string wrapper = JsonSerializer.Serialize(new { @protected = true, data = Convert.ToBase64String(enc) }, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(AccountFilePath, wrapper, Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"[FirebaseAuth] Failed to save account: {ex.Message}");
            }
        }

        public void PushStatus(string purpose = "status", string message = "")
        {
            Emit(new
            {
                state = _account != null && !string.IsNullOrEmpty(_account.email) ? "signed_in" : "signed_out",
                purpose = purpose,
                configured = IsConfigured,
                uid = _account?.uid ?? "",
                email = _account?.email ?? "",
                displayName = _account?.displayName ?? "",
                photoUrl = _account?.photoUrl ?? "",
                message = message
            });
        }

        public void SignOut()
        {
            CancelPendingAuth();
            SaveAccount(null);
            PushStatus("signout", "Signed out of WindowsTV Account.");
        }

        public void CancelPendingAuth()
        {
            try { _authCts?.Cancel(); } catch { }
        }

        private static string BuildUserQuotaKey(string profileId, string email, string uid)
        {
            if (!string.IsNullOrWhiteSpace(uid))
                return "uid:" + uid.Trim();
            if (!string.IsNullOrWhiteSpace(email))
                return "email:" + email.Trim().ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(profileId))
                return "profile:" + profileId.Trim();
            return "default";
        }

        private static Dictionary<string, List<long>> LoadResetAttemptsNoLock()
        {
            try
            {
                if (File.Exists(ResetAttemptsFilePath))
                {
                    string json = File.ReadAllText(ResetAttemptsFilePath, Encoding.UTF8);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, List<long>>>(json);
                    if (dict != null) return dict;
                }
            }
            catch { }
            return new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        }

        private static void SaveResetAttemptsNoLock(Dictionary<string, List<long>> dict)
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllText(ResetAttemptsFilePath, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                MainForm.LogLaunch($"[FirebaseAuth] Failed to save reset attempts: {ex.Message}");
            }
        }

        private static string FormatRetryAfter(long oldestTimestampMs, long nowMs)
        {
            long unlockMs = oldestTimestampMs + (long)ResetAttemptWindow.TotalMilliseconds;
            long waitMs = Math.Max(0, unlockMs - nowMs);
            var ts = TimeSpan.FromMilliseconds(waitMs);
            if (ts.TotalHours >= 1)
                return $"{(int)ts.TotalHours}h {ts.Minutes}m";
            if (ts.TotalMinutes >= 1)
                return $"{(int)Math.Ceiling(ts.TotalMinutes)}m";
            return "less than 1m";
        }

        private static (int used, int remaining, string retryAfterText) GetResetQuota(string key, bool recordAttempt)
        {
            lock (_attemptsLock)
            {
                var dict = LoadResetAttemptsNoLock();
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long cutoffMs = nowMs - (long)ResetAttemptWindow.TotalMilliseconds;

                if (!dict.TryGetValue(key, out var list) || list == null)
                    list = new List<long>();

                list.RemoveAll(ts => ts <= cutoffMs || ts > nowMs + 60000);

                if (recordAttempt && list.Count < MaxResetAttemptsPerDay)
                {
                    list.Add(nowMs);
                }

                dict[key] = list;
                SaveResetAttemptsNoLock(dict);

                int used = list.Count;
                int remaining = Math.Max(0, MaxResetAttemptsPerDay - used);
                string retryAfterText = "";
                if (remaining == 0 && list.Count > 0)
                {
                    list.Sort();
                    retryAfterText = FormatRetryAfter(list[0], nowMs);
                }

                return (used, remaining, retryAfterText);
            }
        }

        public void PushResetQuota(string profileId, string email, string uid)
        {
            string key = BuildUserQuotaKey(profileId, email, uid);
            var (used, remaining, retryAfterText) = GetResetQuota(key, false);
            Emit(new
            {
                state = _account != null ? "signed_in" : "signed_out",
                purpose = "reset_quota",
                configured = IsConfigured,
                profileId = profileId ?? "",
                used = used,
                remaining = remaining,
                limit = MaxResetAttemptsPerDay,
                retryAfterText = retryAfterText,
                uid = _account?.uid ?? "",
                email = _account?.email ?? "",
                displayName = _account?.displayName ?? "",
                photoUrl = _account?.photoUrl ?? ""
            });
        }

        public Task StartGoogleSignInAsync(string purpose = "signin", string loginHintEmail = null, string expectedUid = null, string profileId = null)
        {
            bool isResetVerify = string.Equals(purpose, "reset_verify", StringComparison.OrdinalIgnoreCase);
            string quotaKey = isResetVerify ? BuildUserQuotaKey(profileId, loginHintEmail, expectedUid) : null;

            if (!IsConfigured)
            {
                Emit(new
                {
                    state = "needs_config",
                    purpose = purpose,
                    configured = false,
                    message = "Firebase config missing. Add your Firebase Web API Key and Google OAuth Client ID."
                });
                return Task.CompletedTask;
            }

            if (!NetworkInterface.GetIsNetworkAvailable())
            {
                Emit(new
                {
                    state = _account != null ? "signed_in" : "signed_out",
                    purpose = "error",
                    originPurpose = purpose,
                    configured = true,
                    uid = _account?.uid ?? "",
                    email = _account?.email ?? "",
                    displayName = _account?.displayName ?? "",
                    photoUrl = _account?.photoUrl ?? "",
                    message = "No internet connection. Connect to Wi-Fi or Ethernet and try again."
                });
                return Task.CompletedTask;
            }

            if (isResetVerify && string.IsNullOrWhiteSpace(loginHintEmail))
            {
                Emit(new
                {
                    state = _account != null ? "signed_in" : "signed_out",
                    purpose = "error",
                    originPurpose = purpose,
                    configured = true,
                    uid = _account?.uid ?? "",
                    email = _account?.email ?? "",
                    displayName = _account?.displayName ?? "",
                    photoUrl = _account?.photoUrl ?? "",
                    message = "No recovery Gmail is linked to this profile."
                });
                return Task.CompletedTask;
            }

            if (isResetVerify)
            {
                var (usedBefore, remainingBefore, retryBefore) = GetResetQuota(quotaKey, false);
                if (remainingBefore <= 0)
                {
                    string waitMsg = string.IsNullOrEmpty(retryBefore) ? "24 hours" : retryBefore;
                    Emit(new
                    {
                        state = _account != null ? "signed_in" : "signed_out",
                        purpose = "error",
                        originPurpose = purpose,
                        rateLimited = true,
                        used = usedBefore,
                        remaining = 0,
                        limit = MaxResetAttemptsPerDay,
                        retryAfterText = waitMsg,
                        configured = true,
                        uid = _account?.uid ?? "",
                        email = _account?.email ?? "",
                        displayName = _account?.displayName ?? "",
                        photoUrl = _account?.photoUrl ?? "",
                        message = $"Daily limit reached ({MaxResetAttemptsPerDay}/{MaxResetAttemptsPerDay} attempts). Try again in {waitMsg}."
                    });
                    return Task.CompletedTask;
                }
            }

            CancelPendingAuth();
            _authCts = new CancellationTokenSource();
            var ct = _authCts.Token;

            return Task.Run(async () =>
            {
                HttpListener listener = null;
                try
                {
                    int port = GetFreeTcpPort();
                    string redirectUri = $"http://127.0.0.1:{port}/";
                    string state = CreateRandomUrlSafe(24);
                    string codeVerifier = CreateRandomUrlSafe(64);
                    string codeChallenge = ComputeSha256Base64Url(codeVerifier);

                    listener = new HttpListener();
                    listener.Prefixes.Add(redirectUri);
                    listener.Start();

                    int quotaUsed = 0;
                    int quotaRemaining = MaxResetAttemptsPerDay;
                    string quotaRetryAfter = "";
                    if (isResetVerify)
                    {
                        (quotaUsed, quotaRemaining, quotaRetryAfter) = GetResetQuota(quotaKey, true);
                    }

                    Emit(new
                    {
                        state = isResetVerify ? (_account != null ? "signed_in" : "signed_out") : "signing_in",
                        purpose = isResetVerify ? "verifying_reset" : purpose,
                        configured = true,
                        used = quotaUsed,
                        remaining = quotaRemaining,
                        limit = MaxResetAttemptsPerDay,
                        retryAfterText = quotaRetryAfter,
                        uid = _account?.uid ?? "",
                        email = _account?.email ?? "",
                        displayName = _account?.displayName ?? "",
                        photoUrl = _account?.photoUrl ?? "",
                        message = isResetVerify
                            ? $"Complete Google verification in your browser... ({quotaRemaining}/{MaxResetAttemptsPerDay} attempts left today)"
                            : "Complete Google sign-in in the browser window..."
                    });

                    var authUrl = new StringBuilder("https://accounts.google.com/o/oauth2/v2/auth");
                    authUrl.Append("?client_id=").Append(Uri.EscapeDataString(_config.clientId.Trim()));
                    authUrl.Append("&redirect_uri=").Append(Uri.EscapeDataString(redirectUri));
                    authUrl.Append("&response_type=code");
                    authUrl.Append("&scope=").Append(Uri.EscapeDataString("openid email profile"));
                    authUrl.Append("&state=").Append(Uri.EscapeDataString(state));
                    authUrl.Append("&code_challenge=").Append(Uri.EscapeDataString(codeChallenge));
                    authUrl.Append("&code_challenge_method=S256");
                    authUrl.Append("&prompt=select_account");
                    if (isResetVerify)
                    {
                        // Force fresh authentication check for password recovery
                        authUrl.Append("&max_age=0");
                    }
                    if (!string.IsNullOrWhiteSpace(loginHintEmail))
                        authUrl.Append("&login_hint=").Append(Uri.EscapeDataString(loginHintEmail.Trim()));

                    LaunchOAuthBrowser(authUrl.ToString());

                    string code = await WaitForOAuthCodeAsync(listener, state, ct).ConfigureAwait(false);
                    try { _bringToFront?.Invoke(); } catch { }

                    if (ct.IsCancellationRequested)
                        return;

                    if (string.IsNullOrEmpty(code))
                    {
                        Emit(new
                        {
                            state = _account != null ? "signed_in" : "signed_out",
                            purpose = "error",
                            originPurpose = purpose,
                            configured = true,
                            uid = _account?.uid ?? "",
                            email = _account?.email ?? "",
                            displayName = _account?.displayName ?? "",
                            photoUrl = _account?.photoUrl ?? "",
                            message = "Google verification was cancelled or timed out."
                        });
                        return;
                    }

                    string googleIdToken = await ExchangeCodeForGoogleIdTokenAsync(code, redirectUri, codeVerifier, ct).ConfigureAwait(false);
                    FirebaseAccount verified = await SignInWithFirebaseIdpAsync(googleIdToken, ct).ConfigureAwait(false);

                    if (ct.IsCancellationRequested)
                        return;

                    if (isResetVerify)
                    {
                        if (!verified.emailVerified)
                        {
                            Emit(new
                            {
                                state = _account != null ? "signed_in" : "signed_out",
                                purpose = "error",
                                originPurpose = purpose,
                                configured = true,
                                uid = _account?.uid ?? "",
                                email = _account?.email ?? "",
                                displayName = _account?.displayName ?? "",
                                photoUrl = _account?.photoUrl ?? "",
                                message = "This Google account's email address is not verified."
                            });
                            return;
                        }

                        bool emailMatches = string.Equals(
                            (verified.email ?? "").Trim(),
                            loginHintEmail.Trim(),
                            StringComparison.OrdinalIgnoreCase);

                        bool uidMatches = string.IsNullOrWhiteSpace(expectedUid) ||
                            string.Equals((verified.uid ?? "").Trim(), expectedUid.Trim(), StringComparison.Ordinal);

                        if (!emailMatches || !uidMatches)
                        {
                            Emit(new
                            {
                                state = _account != null ? "signed_in" : "signed_out",
                                purpose = "error",
                                originPurpose = purpose,
                                configured = true,
                                uid = _account?.uid ?? "",
                                email = _account?.email ?? "",
                                displayName = _account?.displayName ?? "",
                                photoUrl = _account?.photoUrl ?? "",
                                message = "Signed-in Google account does not match this profile's linked recovery account."
                            });
                            return;
                        }

                        // Emit verified reset grant without clobbering the stored global account
                        Emit(new
                        {
                            state = _account != null ? "signed_in" : "signed_out",
                            purpose = "reset_verify_ok",
                            configured = true,
                            verifiedUid = verified.uid,
                            verifiedEmail = verified.email,
                            uid = _account?.uid ?? "",
                            email = _account?.email ?? "",
                            displayName = _account?.displayName ?? "",
                            photoUrl = _account?.photoUrl ?? "",
                            message = $"Verified {verified.email}"
                        });
                        return;
                    }

                    // Normal sign-in flow: persist account
                    SaveAccount(verified);

                    Emit(new
                    {
                        state = "signed_in",
                        purpose = purpose,
                        configured = true,
                        uid = verified.uid,
                        email = verified.email,
                        displayName = verified.displayName,
                        photoUrl = verified.photoUrl,
                        message = $"Signed in as {verified.email}"
                    });
                }
                catch (OperationCanceledException)
                {
                    PushStatus("cancelled", "Sign-in cancelled.");
                }
                catch (ObjectDisposedException)
                {
                    PushStatus("cancelled", "Sign-in cancelled.");
                }
                catch (Exception ex)
                {
                    MainForm.LogLaunch($"[FirebaseAuth] Sign-in error: {ex.Message}");
                    Emit(new
                    {
                        state = _account != null ? "signed_in" : "signed_out",
                        purpose = "error",
                        originPurpose = purpose,
                        configured = IsConfigured,
                        uid = _account?.uid ?? "",
                        email = _account?.email ?? "",
                        displayName = _account?.displayName ?? "",
                        photoUrl = _account?.photoUrl ?? "",
                        message = $"Sign-in failed: {ex.Message}"
                    });
                }
                finally
                {
                    try { listener?.Stop(); listener?.Close(); } catch { }
                }
            }, ct);
        }

        private async Task<string> ExchangeCodeForGoogleIdTokenAsync(string code, string redirectUri, string codeVerifier, CancellationToken ct)
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
            {
                var form = new Dictionary<string, string>
                {
                    ["code"] = code,
                    ["client_id"] = _config.clientId.Trim(),
                    ["redirect_uri"] = redirectUri,
                    ["grant_type"] = "authorization_code",
                    ["code_verifier"] = codeVerifier
                };
                if (!string.IsNullOrWhiteSpace(_config.clientSecret))
                {
                    form["client_secret"] = _config.clientSecret.Trim();
                }

                using (var resp = await http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(form), ct).ConfigureAwait(false))
                {
                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException($"Google token exchange failed ({(int)resp.StatusCode}).");

                    using (var doc = JsonDocument.Parse(body))
                    {
                        if (!doc.RootElement.TryGetProperty("id_token", out var idTokProp) || string.IsNullOrEmpty(idTokProp.GetString()))
                            throw new InvalidOperationException("Google did not return an ID token.");
                        return idTokProp.GetString();
                    }
                }
            }
        }

        private async Task<FirebaseAccount> SignInWithFirebaseIdpAsync(string googleIdToken, CancellationToken ct)
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
            {
                string endpoint = $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithIdp?key={Uri.EscapeDataString(_config.apiKey.Trim())}";
                var payload = new
                {
                    postBody = $"id_token={Uri.EscapeDataString(googleIdToken)}&providerId=google.com",
                    requestUri = "http://localhost",
                    returnIdpCredential = true,
                    returnSecureToken = true
                };

                var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
                using (var resp = await http.PostAsync(endpoint, content, ct).ConfigureAwait(false))
                {
                    string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        string friendly = ExtractJsonError(body) ?? $"Firebase Auth error ({(int)resp.StatusCode})";
                        throw new InvalidOperationException(friendly);
                    }

                    using (var doc = JsonDocument.Parse(body))
                    {
                        var root = doc.RootElement;
                        bool emailVerified = root.TryGetProperty("emailVerified", out var ev) && ev.ValueKind == JsonValueKind.True;
                        return new FirebaseAccount
                        {
                            uid = root.TryGetProperty("localId", out var u) ? u.GetString() ?? "" : "",
                            email = root.TryGetProperty("email", out var em) ? em.GetString() ?? "" : "",
                            emailVerified = emailVerified,
                            displayName = root.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "",
                            photoUrl = root.TryGetProperty("photoUrl", out var ph) ? ph.GetString() ?? "" : "",
                            refreshToken = root.TryGetProperty("refreshToken", out var rt) ? rt.GetString() ?? "" : "",
                            signedInAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        };
                    }
                }
            }
        }

        private static async Task<string> WaitForOAuthCodeAsync(HttpListener listener, string expectedState, CancellationToken ct)
        {
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(TimeSpan.FromMinutes(3));
                while (!timeoutCts.IsCancellationRequested)
                {
                    var getContextTask = listener.GetContextAsync();
                    var cancelTask = Task.Delay(Timeout.Infinite, timeoutCts.Token);

                    var completed = await Task.WhenAny(getContextTask, cancelTask).ConfigureAwait(false);
                    if (completed != getContextTask) return null;

                    var ctx = await getContextTask.ConfigureAwait(false);
                    string reqPath = ctx.Request.Url?.AbsolutePath ?? "/";
                    if (string.Equals(reqPath, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Response.StatusCode = 204;
                        ctx.Response.Close();
                        continue;
                    }

                    string code = ctx.Request.QueryString["code"];
                    string state = ctx.Request.QueryString["state"];
                    string error = ctx.Request.QueryString["error"];

                    bool ok = string.IsNullOrEmpty(error) && !string.IsNullOrEmpty(code) && string.Equals(state, expectedState, StringComparison.Ordinal);
                    string html = ok
                        ? "<html><body style='background:#0b1220;color:#e2e8f0;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;'><div style='text-align:center;'><h2>Signed in to WindowsTV</h2><p>You can close this browser window and return to WindowsTV.</p><script>setTimeout(()=>window.close(),1200);</script></div></body></html>"
                        : "<html><body style='background:#0b1220;color:#fca5a5;font-family:Segoe UI,sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;'><div style='text-align:center;'><h2>Sign-in Not Completed</h2><p>You can close this tab and try again in WindowsTV.</p></div></body></html>";

                    byte[] buf = Encoding.UTF8.GetBytes(html);
                    ctx.Response.ContentType = "text/html; charset=utf-8";
                    ctx.Response.ContentLength64 = buf.Length;
                    await ctx.Response.OutputStream.WriteAsync(buf, 0, buf.Length).ConfigureAwait(false);
                    ctx.Response.OutputStream.Close();

                    return ok ? code : null;
                }
                return null;
            }
        }

        private static void LaunchOAuthBrowser(string url)
        {
            if (string.IsNullOrWhiteSpace(url) ||
                url.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0 ||
                !Uri.TryCreate(url, UriKind.Absolute, out Uri parsed) ||
                parsed.Scheme != Uri.UriSchemeHttps ||
                !string.Equals(parsed.Host, "accounts.google.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Blocked invalid OAuth authorization URL.");
            }

            // Prefer Microsoft Edge (works even in Windows Shell Mode when Explorer is not running)
            string[] edgeCandidates =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe")
            };
            foreach (string edge in edgeCandidates)
            {
                if (File.Exists(edge))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = edge,
                        Arguments = $"--new-window \"{url}\"",
                        UseShellExecute = false
                    });
                    return;
                }
            }

            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }

        private static int GetFreeTcpPort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        private static string CreateRandomUrlSafe(int byteLength)
        {
            byte[] bytes = new byte[byteLength];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            return Base64UrlEncode(bytes);
        }

        private static string ComputeSha256Base64Url(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.ASCII.GetBytes(input));
                return Base64UrlEncode(hash);
            }
        }

        private static string ExtractJsonError(string json)
        {
            try
            {
                using (var doc = JsonDocument.Parse(json))
                {
                    if (doc.RootElement.TryGetProperty("error", out var err))
                    {
                        if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var msg))
                            return msg.GetString();
                        if (err.ValueKind == JsonValueKind.String)
                            return err.GetString();
                    }
                }
            }
            catch { }
            return null;
        }

        private static string Base64UrlEncode(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private void Emit(object payload)
        {
            try { _notifyUi?.Invoke(payload); } catch { }
        }
    }
}

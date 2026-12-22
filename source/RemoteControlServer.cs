using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace TVKKApp
{
    /// <summary>
    /// Lightweight HTTP server built on TcpListener so it works on any network interface
    /// (LAN, Wi-Fi, VPN) without requiring administrator privileges or netsh URL reservations —
    /// which HttpListener needs for non-localhost prefixes.
    ///
    /// Default port is 8765, which is not in Chrome's ERR_UNSAFE_PORT blocked list.
    /// Port 5555 (the old default) IS blocked by Chrome/Android WebView.
    /// </summary>
    public class RemoteControlServer
    {
        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private bool _isRunning;
        private readonly int _startPort;

        public int Port { get; private set; }
        public string IpAddress { get; private set; }
        public string ServerUrl => $"http://{IpAddress}:{Port}";
        public string HostnameUrl => $"http://{Environment.MachineName.ToLowerInvariant()}.local:{Port}";
        public string HotspotUrl => $"http://{GetHotspotIPAddress()}:{Port}";
        public event Action<string, string> OnIpAddressChanged;

        private volatile bool _hotspotCapable = false;
        private volatile bool _hotspotActive = false;
        private volatile bool _hotspotConfigChecked = false;
        private volatile string _hotspotSsid = "";
        private volatile string _hotspotPassphrase = "";
        private DateTime _lastHotspotRefreshUtc = DateTime.MinValue;
        private readonly object _hotspotRefreshLock = new object();
        private Task _hotspotRefreshTask = Task.CompletedTask;
        private int _activeWsClients = 0;

        // ── SendInput — modern, system-wide, Unicode-correct input injection ──

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint   dwFlags;
            public uint   time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT_INNER
        {
            public int    dx;
            public int    dy;
            public uint   mouseData;
            public uint   dwFlags;
            public uint   time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint   uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        // The union: all three variants share the same memory starting at offset 0.
        [StructLayout(LayoutKind.Explicit)]
        private struct InputUnion
        {
            [FieldOffset(0)] public KEYBDINPUT    ki;
            [FieldOffset(0)] public MOUSEINPUT_INNER mi;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        // Sequential layout lets the runtime insert the correct padding between
        // 'type' (4 bytes) and 'U' (which contains an IntPtr, needing 8-byte
        // alignment on x64). This gives the correct 40-byte size on x64.
        [StructLayout(LayoutKind.Sequential)]
        private struct INPUT
        {
            public uint      type;
            public InputUnion U;
        }

        private const uint INPUT_KEYBOARD        = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const uint KEYEVENTF_KEYUP        = 0x0002;
        private const uint KEYEVENTF_UNICODE      = 0x0004;

        // Virtual key codes
        private const ushort VK_VOLUME_MUTE = 0xAD;
        private const ushort VK_VOLUME_DOWN = 0xAE;
        private const ushort VK_VOLUME_UP   = 0xAF;
        private const ushort VK_UP          = 0x26;
        private const ushort VK_DOWN        = 0x28;
        private const ushort VK_LEFT        = 0x25;
        private const ushort VK_RIGHT       = 0x27;
        private const ushort VK_RETURN      = 0x0D;
        private const ushort VK_ESCAPE      = 0x1B;
        private const ushort VK_BACK        = 0x08;
        private const ushort VK_TAB         = 0x09;
        private const ushort VK_MENU        = 0x12; // Alt key
        private const ushort VK_PRIOR       = 0x21; // Page Up
        private const ushort VK_NEXT        = 0x22; // Page Down
        private const ushort VK_END         = 0x23; // End
        private const ushort VK_SPACE       = 0x20;
        private const ushort VK_SHIFT       = 0x10;
        private const ushort VK_DELETE      = 0x2E;
        private const ushort VK_CONTROL     = 0x11;
        private const ushort VK_OEM_PLUS    = 0xBB;
        private const ushort VK_OEM_MINUS   = 0xBD;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern short VkKeyScan(char ch);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int X, int Y);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        private const uint INPUT_MOUSE           = 0;
        private const uint MOUSEEVENTF_MOVE      = 0x01;
        private const uint MOUSEEVENTF_LEFTDOWN  = 0x02;
        private const uint MOUSEEVENTF_LEFTUP    = 0x04;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x08;
        private const uint MOUSEEVENTF_RIGHTUP   = 0x10;

        // Remote server events
        public event Action<string> OnCommandReceived;
        public event Action<string> OnLaunchReceived;
        public event Action OnTrackpadMoved;
        public delegate Task<string> GetAppsDelegate();
        public event GetAppsDelegate OnGetApps;

        /// <param name="startPort">
        ///   First port to try. Avoids Chrome-blocked ports.
        ///   Safe range: 1024–9999 excluding 5555 (ADB), 5900 (VNC), etc.
        ///   Default 8765 is safe on all browsers.
        /// </param>
        public RemoteControlServer(int startPort = 8765)
        {
            _startPort = startPort;
            IpAddress = GetLocalIPAddress();

            try
            {
                System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (s, e) =>
                {
                    Task.Run(async () =>
                    {
                        await Task.Delay(1500).ConfigureAwait(false);
                        RefreshIpAddress();
                        _ = RefreshHotspotConfigAsync();
                    });
                };
                System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (s, e) =>
                {
                    Task.Run(async () =>
                    {
                        await Task.Delay(1500).ConfigureAwait(false);
                        RefreshIpAddress();
                        _ = RefreshHotspotConfigAsync();
                    });
                };
            }
            catch { }
        }

        public bool RefreshIpAddress()
        {
            string newIp = GetLocalIPAddress();
            if (!string.IsNullOrEmpty(newIp) && newIp != "127.0.0.1" && !newIp.StartsWith("169.254"))
            {
                if (newIp != IpAddress)
                {
                    IpAddress = newIp;
                    System.Diagnostics.Debug.WriteLine($"RemoteControlServer: IP address dynamically updated to {ServerUrl} ({HostnameUrl})");
                    OnIpAddressChanged?.Invoke(ServerUrl, HostnameUrl);
                    return true;
                }
            }
            return false;
        }

        // ── Start / Stop ──────────────────────────────────────────────────────

        public void Start()
        {
            if (_isRunning) return;

            int port = _startPort;
            while (port < _startPort + 100)
            {
                try
                {
                    // TcpListener binds to IPAddress.Any (0.0.0.0) so it accepts
                    // connections from localhost AND every LAN adapter without any
                    // admin rights or netsh reservations.
                    _listener = new TcpListener(IPAddress.Any, port);
                    _listener.Start(backlog: 10);
                    Port = port;
                    _isRunning = true;
                    break;
                }
                catch (SocketException)
                {
                    // Port in use — try the next one
                    try { _listener?.Stop(); } catch { }
                    port++;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"RemoteControlServer: port {port} failed: {ex.Message}");
                    try { _listener?.Stop(); } catch { }
                    port++;
                }
            }

            if (!_isRunning)
            {
                System.Diagnostics.Debug.WriteLine("RemoteControlServer: no available port found (tried 100 ports).");
                return;
            }

            _cts = new CancellationTokenSource();
            RefreshHotspotConfigAsync();
            // Run the accept loop on the thread pool so it never blocks the UI thread
            _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            _ = Task.Run(() => UdpBroadcastLoopAsync(_cts.Token));
            StartUdpCommandListener();

            System.Diagnostics.Debug.WriteLine($"RemoteControlServer started at {ServerUrl}");
        }

        public void Stop()
        {
            if (!_isRunning) return;
            _isRunning = false;
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            try { _udpCommandListener?.Close(); } catch { }
            try { _udpCommandListener?.Dispose(); } catch { }
            System.Diagnostics.Debug.WriteLine("RemoteControlServer stopped.");
        }

        // ── Accept Loop ───────────────────────────────────────────────────────

        private async Task AcceptLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _isRunning)
            {
                try
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    // Handle each request in parallel on the thread pool
                    _ = Task.Run(() => HandleClientAsync(client), token);
                }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"AcceptLoop error: {ex.Message}");
                    await Task.Delay(100, token).ConfigureAwait(false);
                }
            }
        }

        // ── UDP Broadcast Loop ────────────────────────────────────────────────

        /// <summary>
        /// Waits until a real LAN IP address is available (not loopback or APIPA).
        /// In Windows shell-replacement mode the network stack initialises several
        /// seconds after the process launches, so we must wait before broadcasting.
        /// </summary>
        private static async Task<string> WaitForRealIpAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                string ip = GetLocalIPAddress();
                if (!string.IsNullOrEmpty(ip)
                    && ip != "127.0.0.1"
                    && !ip.StartsWith("169.254")) // exclude APIPA link-local
                {
                    return ip;
                }
                // Network not ready yet — wait and retry
                System.Diagnostics.Debug.WriteLine("RemoteControlServer: waiting for LAN IP...");
                try { await Task.Delay(2000, token).ConfigureAwait(false); }
                catch (TaskCanceledException) { break; }
            }
            return GetLocalIPAddress();
        }

        private async Task UdpBroadcastLoopAsync(CancellationToken token)
        {
            // Wait until the network stack gives us a real LAN IP.
            // This is critical in Windows shell-replacement mode where the NIC
            // is not ready when the launcher first starts.
            string realIp = await WaitForRealIpAsync(token).ConfigureAwait(false);
            if (!token.IsCancellationRequested)
            {
                if (realIp != IpAddress)
                {
                    IpAddress = realIp;
                    OnIpAddressChanged?.Invoke(ServerUrl, HostnameUrl);
                }
                System.Diagnostics.Debug.WriteLine($"RemoteControlServer: LAN IP confirmed — {IpAddress}. Starting UDP broadcast.");
            }

            // Wait briefly for initial hotspot capability/SSID check so first UDP discovery is accurate
            try
            {
                await RefreshHotspotConfigAsync().ConfigureAwait(false);
            }
            catch { }

            using (var udpClient = new UdpClient())
            {
                udpClient.EnableBroadcast = true;
                IPEndPoint endPoint = new IPEndPoint(IPAddress.Broadcast, 8764);
                bool lastHotspotAdapterUp = !string.IsNullOrEmpty(GetActiveHotspotAdapterIp());
                int loopCount = 0;
                
                while (!token.IsCancellationRequested && _isRunning)
                {
                    loopCount++;
                    string hotspotIp = GetActiveHotspotAdapterIp();
                    bool hotspotAdapterUp = !string.IsNullOrEmpty(hotspotIp);

                    // Event-driven NetworkChange handles instant updates; poll IP only as a slow fallback
                    if (loopCount % 6 == 0 || string.IsNullOrEmpty(IpAddress) || IpAddress == "127.0.0.1")
                    {
                        RefreshIpAddress();
                    }

                    // Only refresh WinRT hotspot config via PowerShell when adapter state flips or every 5 minutes
                    if (!_hotspotConfigChecked ||
                        hotspotAdapterUp != lastHotspotAdapterUp ||
                        (DateTime.UtcNow - _lastHotspotRefreshUtc).TotalSeconds > 300)
                    {
                        lastHotspotAdapterUp = hotspotAdapterUp;
                        _ = RefreshHotspotConfigAsync();
                    }

                    try
                    {
                        string message = BuildDiscoveryPayload(ServerUrl);
                        byte[] bytes = Encoding.UTF8.GetBytes(message);
                        await udpClient.SendAsync(bytes, bytes.Length, endPoint).ConfigureAwait(false);

                        // Send directed subnet broadcasts across every active IPv4 adapter (handles /16, /22, /24, multi-NIC)
                        foreach (var bcast in GetActiveSubnetBroadcastAddresses())
                        {
                            try
                            {
                                await udpClient.SendAsync(bytes, bytes.Length, new IPEndPoint(bcast, 8764)).ConfigureAwait(false);
                            }
                            catch { }
                        }

                        // Also broadcast directly onto the Windows Mobile Hotspot subnet (e.g. 192.168.137.x or custom ICS subnet)
                        if (hotspotAdapterUp)
                        {
                            string hsUrl = $"http://{hotspotIp}:{Port}";
                            string hsMsg = BuildDiscoveryPayload(hsUrl);
                            byte[] hsBytes = Encoding.UTF8.GetBytes(hsMsg);
                            IPAddress hsBcast = GetBroadcastForIp(hotspotIp);
                            if (hsBcast != null)
                            {
                                await udpClient.SendAsync(hsBytes, hsBytes.Length, new IPEndPoint(hsBcast, 8764)).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"UDP Broadcast error: {ex.Message}");
                    }
                    
                    try
                    {
                        int delayMs = System.Threading.Volatile.Read(ref _activeWsClients) > 0 ? 8000 : 2500;
                        await Task.Delay(delayMs, token).ConfigureAwait(false);
                    }
                    catch (TaskCanceledException) { break; }
                }
            }
        }

        // ── Per-Connection Handler ────────────────────────────────────────────

        private async Task HandleClientAsync(TcpClient client)
        {
            try
            {
                client.NoDelay = true; // Disable Nagle's algorithm for low-latency remote control
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;

                using (client)
                {
                    NetworkStream stream = client.GetStream();

                    string raw = await ReadRequestAsync(stream).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(raw)) return;

                    var (method, path, query) = ParseRequestLine(raw);
                    await RouteRequestAsync(client, stream, raw, method, path, query).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"HandleClientAsync error: {ex.Message}");
            }
        }

        // ── Direct UDP Fast Command Listener (< 1ms Latency) ─────────────────

        private UdpClient _udpCommandListener;

        private void StartUdpCommandListener()
        {
            try
            {
                _udpCommandListener = new UdpClient(Port);
                _ = Task.Run(async () =>
                {
                    while (!_cts.IsCancellationRequested && _isRunning)
                    {
                        try
                        {
                            var result = await _udpCommandListener.ReceiveAsync().ConfigureAwait(false);
                            string message = Encoding.UTF8.GetString(result.Buffer);
                            ProcessFastCommand(message);
                        }
                        catch (ObjectDisposedException) { break; }
                        catch (SocketException) { break; }
                        catch (Exception ex)
                        {
                            System.Diagnostics.Debug.WriteLine($"UDP Command error: {ex.Message}");
                        }
                    }
                });
                System.Diagnostics.Debug.WriteLine($"RemoteControlServer: Direct UDP Fast Command Listener active on port {Port}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"RemoteControlServer: Failed to start UDP Command Listener: {ex.Message}");
            }
        }

        private void ProcessFastCommand(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            try
            {
                if (message.StartsWith("cmd:"))
                {
                    string cmd = message.Substring(4);
                    ExecuteCommand(cmd, null);
                }
                else if (message.StartsWith("mousemove:"))
                {
                    string data = message.Substring(10);
                    int commaIdx = data.IndexOf(',');
                    if (commaIdx > 0 &&
                        int.TryParse(data.Substring(0, commaIdx), out int dx) &&
                        int.TryParse(data.Substring(commaIdx + 1), out int dy))
                    {
                        MoveMouseCursor(dx, dy);
                    }
                }
                else if (message == "cmd:click" || message == "cmd:left_click")
                {
                    SimulateMouseClick();
                }
                else if (message == "cmd:right_click")
                {
                    SimulateMouseRightClick();
                }
                else if (message.StartsWith("type:"))
                {
                    InjectUnicodeText(message.Substring(5));
                }
                else
                {
                    ExecuteCommand(message, null);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ProcessFastCommand error: {ex.Message}");
            }
        }

        // ── HTTP Request Parsing ──────────────────────────────────────────────

        private static async Task<string> ReadRequestAsync(NetworkStream stream)
        {
            var buffer = new byte[8192];
            var sb = new StringBuilder();

            try
            {
                // Keep reading until we see the end of HTTP headers (\r\n\r\n)
                while (true)
                {
                    int n = await stream.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
                    if (n == 0) break;
                    sb.Append(Encoding.UTF8.GetString(buffer, 0, n));
                    if (sb.Length > 65_536) break; // guard: reject oversized / malicious request headers
                    if (sb.ToString().Contains("\r\n\r\n")) break;
                }
            }
            catch (IOException) { /* timeout or closed */ }

            return sb.ToString();
        }

        private static (string method, string path, Dictionary<string, string> query) ParseRequestLine(string raw)
        {
            var lines = raw.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var parts  = lines.Length > 0 ? lines[0].Split(' ') : Array.Empty<string>();

            string method   = parts.Length > 0 ? parts[0].ToUpper() : "GET";
            string fullPath = parts.Length > 1 ? parts[1] : "/";

            int qIdx = fullPath.IndexOf('?');
            string path        = (qIdx >= 0 ? fullPath.Substring(0, qIdx) : fullPath).ToLower();
            string queryString = qIdx >= 0 ? fullPath.Substring(qIdx + 1) : string.Empty;

            var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in queryString.Split('&'))
            {
                int eqIdx = pair.IndexOf('=');
                if (eqIdx > 0)
                {
                    try
                    {
                        string k = Uri.UnescapeDataString(pair.Substring(0, eqIdx));
                        string v = Uri.UnescapeDataString(pair.Substring(eqIdx + 1).Replace("+", " "));
                        query[k] = v;
                    }
                    catch { /* malformed pair — skip */ }
                }
            }

            return (method, path, query);
        }

        // ── Request Routing ───────────────────────────────────────────────────

        private async Task RouteRequestAsync(TcpClient client, NetworkStream stream, string rawHeaders, string method, string path,
                                             Dictionary<string, string> query)
        {
            // CORS preflight
            if (method == "OPTIONS")
            {
                await SendResponseAsync(stream, 200, "OK", "text/plain", Array.Empty<byte>())
                    .ConfigureAwait(false);
                return;
            }

            // WebSocket Upgrade Detection
            if (path == "/ws" && rawHeaders.IndexOf("Upgrade: websocket", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                string key = Regex.Match(rawHeaders, "Sec-WebSocket-Key: (.*)").Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(key))
                {
                    // Disable HTTP timeouts for long-lived WebSocket sessions
                    try
                    {
                        client.ReceiveTimeout = 0;
                        client.SendTimeout = 0;
                    }
                    catch { }

                    byte[] sha1Input = Encoding.UTF8.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11");
                    string acceptKey;
                    using (var sha1 = SHA1.Create())
                        acceptKey = Convert.ToBase64String(sha1.ComputeHash(sha1Input));

                    var response = new StringBuilder();
                    response.Append("HTTP/1.1 101 Switching Protocols\r\n");
                    response.Append("Connection: Upgrade\r\n");
                    response.Append("Upgrade: websocket\r\n");
                    response.Append($"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n");
                    
                    byte[] responseBytes = Encoding.UTF8.GetBytes(response.ToString());
                    await stream.WriteAsync(responseBytes, 0, responseBytes.Length).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);

                    // We are now a WebSocket connection, enter the frame reading loop
                    await HandleWebSocketAsync(stream).ConfigureAwait(false);
                    return;
                }
            }

            if (path == "/" || path == "/index.html")
            {
                await ServeRemotePageAsync(stream).ConfigureAwait(false);
            }
            else if (path == "/api/command")
            {
                if (query.TryGetValue("cmd", out string cmd) && !string.IsNullOrEmpty(cmd))
                {
                    ExecuteCommand(cmd, query);
                    await SendJsonAsync(stream, 200, "{\"status\":\"ok\"}").ConfigureAwait(false);
                }
                else
                {
                    await SendJsonAsync(stream, 400, "{\"error\":\"missing cmd parameter\"}")
                        .ConfigureAwait(false);
                }
            }
            else if (path == "/api/apps")
            {
                string appsJson = "{\"customApps\":[],\"recentApps\":[]}";
                if (OnGetApps != null)
                {
                    try { appsJson = await OnGetApps.Invoke().ConfigureAwait(false); }
                    catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"OnGetApps error: {ex.Message}"); }
                }
                await SendJsonAsync(stream, 200, appsJson).ConfigureAwait(false);
            }
            else if (path == "/api/launch")
            {
                if (query.TryGetValue("url", out string appUrl) && !string.IsNullOrEmpty(appUrl))
                {
                    OnLaunchReceived?.Invoke(appUrl);
                    await SendJsonAsync(stream, 200, "{\"status\":\"launched\"}").ConfigureAwait(false);
                }
                else
                {
                    await SendJsonAsync(stream, 400, "{\"error\":\"missing url parameter\"}")
                        .ConfigureAwait(false);
                }
            }
            else if (path == "/favicon.ico")
            {
                await SendResponseAsync(stream, 204, "No Content", "text/plain", Array.Empty<byte>())
                    .ConfigureAwait(false);
            }
            else if (path == "/api/info")
            {
                if (!_hotspotConfigChecked)
                {
                    await RefreshHotspotConfigAsync().ConfigureAwait(false);
                }
                else if ((DateTime.UtcNow - _lastHotspotRefreshUtc).TotalSeconds > 120)
                {
                    _ = RefreshHotspotConfigAsync();
                }

                bool effectiveActive = _hotspotActive || !string.IsNullOrEmpty(GetActiveHotspotAdapterIp());
                bool effectiveCapable = _hotspotCapable || effectiveActive;
                string effectiveHotspotUrl = effectiveCapable ? HotspotUrl : "";
                var infoObj = new
                {
                    status = "ok",
                    ip = IpAddress,
                    port = Port,
                    hostname = Environment.MachineName.ToLowerInvariant(),
                    hotspotCapable = effectiveCapable,
                    hotspotActive = effectiveActive,
                    hotspotSsid = effectiveCapable ? (_hotspotSsid ?? "") : "",
                    hotspotPass = effectiveCapable ? (_hotspotPassphrase ?? "") : "",
                    hotspotUrl = effectiveHotspotUrl
                };
                string infoJson = System.Text.Json.JsonSerializer.Serialize(infoObj);
                await SendJsonAsync(stream, 200, infoJson).ConfigureAwait(false);
            }
            else
            {
                await SendResponseAsync(stream, 404, "Not Found", "text/plain",
                    Encoding.UTF8.GetBytes("Not Found")).ConfigureAwait(false);
            }
        }

        private void ExecuteCommand(string cmd, Dictionary<string, string> query)
        {
            if      (cmd == "ping")         return; // Simple keepalive / discovery probe
            else if (cmd == "volume_up")   SimulateKey(VK_VOLUME_UP);
            else if (cmd == "volume_down")  SimulateKey(VK_VOLUME_DOWN);
            else if (cmd == "mute")         SimulateKey(VK_VOLUME_MUTE);
            else if (cmd == "up")           SimulateKey(VK_UP);
            else if (cmd == "down")         SimulateKey(VK_DOWN);
            else if (cmd == "left")         SimulateKey(VK_LEFT);
            else if (cmd == "right")        SimulateKey(VK_RIGHT);
            else if (cmd == "select")
            {
                if (_isAltHeld)
                {
                    ReleaseAltIfHeld();
                }
                else
                {
                    SimulateKey(VK_RETURN);
                }
            }
            else if (cmd == "back")
            {
                ReleaseAltIfHeld();
                SimulateKey(VK_ESCAPE);
            }
            else if (cmd == "backspace")    SimulateKey(VK_BACK);
            else if (cmd == "delete")       SimulateKey(VK_DELETE, true);
            else if (cmd == "page_up" || cmd == "pageup") SimulateKey(VK_PRIOR);
            else if (cmd == "page_down" || cmd == "pagedown") SimulateKey(VK_NEXT);
            else if (cmd == "end")          SimulateKey(VK_END);
            else if (cmd == "tab")          SimulateKey(VK_TAB);
            else if (cmd == "alt" || cmd == "alt_toggle") SetAltHeld(!_isAltHeld);
            else if (cmd == "alt_down")     SetAltHeld(true);
            else if (cmd == "alt_up")       SetAltHeld(false);
            else if (cmd == "zoom_in" || cmd == "zoom_out" || cmd == "zoom_reset")
            {
                OnCommandReceived?.Invoke(cmd);
            }
            else if (cmd == "type")
            {
                // Inject directly via SendInput — no UI-thread roundtrip, system-wide Unicode
                if (query != null && query.TryGetValue("text", out string txt) && !string.IsNullOrEmpty(txt))
                    InjectUnicodeText(txt);
            }
            else if (cmd == "mousemove")
            {
                if (query != null && query.TryGetValue("dx", out string dxStr) && int.TryParse(dxStr, out int dx) &&
                    query.TryGetValue("dy", out string dyStr) && int.TryParse(dyStr, out int dy))
                {
                    MoveMouseCursor(dx, dy);
                }
            }
            else if (cmd == "click" || cmd == "left_click")
            {
                SimulateMouseClick();
            }
            else if (cmd == "right_click")
            {
                SimulateMouseRightClick();
            }
            else OnCommandReceived?.Invoke(cmd);
        }

        // ── WebSocket Protocol ────────────────────────────────────────────────
        private async Task SendWebSocketTextAsync(NetworkStream stream, string text)
        {
            if (stream == null || string.IsNullOrEmpty(text)) return;
            byte[] payload = Encoding.UTF8.GetBytes(text);
            byte[] frame;
            if (payload.Length < 126)
            {
                frame = new byte[2 + payload.Length];
                frame[0] = 0x81;
                frame[1] = (byte)payload.Length;
                Buffer.BlockCopy(payload, 0, frame, 2, payload.Length);
            }
            else if (payload.Length <= 65535)
            {
                frame = new byte[4 + payload.Length];
                frame[0] = 0x81;
                frame[1] = 126;
                frame[2] = (byte)((payload.Length >> 8) & 0xFF);
                frame[3] = (byte)(payload.Length & 0xFF);
                Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
            }
            else
            {
                return;
            }
            await stream.WriteAsync(frame, 0, frame.Length, _cts.Token).ConfigureAwait(false);
            await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
        }

        private async Task HandleWebSocketAsync(NetworkStream stream)
        {
            System.Threading.Interlocked.Increment(ref _activeWsClients);
            try
            {
                if (!_hotspotConfigChecked)
                    await RefreshHotspotConfigAsync().ConfigureAwait(false);
                else if ((DateTime.UtcNow - _lastHotspotRefreshUtc).TotalSeconds > 120)
                    _ = RefreshHotspotConfigAsync();

                bool effectiveActive = _hotspotActive || !string.IsNullOrEmpty(GetActiveHotspotAdapterIp());
                bool effectiveCapable = _hotspotCapable || effectiveActive;
                string wsInfoJson = System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "hotspot_info",
                    ip = IpAddress,
                    port = Port,
                    hotspotCapable = effectiveCapable,
                    hotspotActive = effectiveActive,
                    hotspotSsid = effectiveCapable ? (_hotspotSsid ?? "") : "",
                    hotspotPass = effectiveCapable ? (_hotspotPassphrase ?? "") : "",
                    hotspotUrl = effectiveCapable ? HotspotUrl : ""
                });
                await SendWebSocketTextAsync(stream, wsInfoJson).ConfigureAwait(false);
            }
            catch { }

            byte[] headerBuffer = new byte[14];
            
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    // Read first two bytes
                    int bytesRead = 0;
                    while (bytesRead < 2)
                    {
                        int read = await stream.ReadAsync(headerBuffer, bytesRead, 2 - bytesRead, _cts.Token).ConfigureAwait(false);
                        if (read == 0) return; // connection closed
                        bytesRead += read;
                    }

                    bool fin = (headerBuffer[0] & 0x80) != 0;
                    int opcode = headerBuffer[0] & 0x0F;
                    bool masked = (headerBuffer[1] & 0x80) != 0;
                    int payloadLength = headerBuffer[1] & 0x7F;

                    if (opcode == 8) // Close frame
                    {
                        return;
                    }

                    int headerSize = 2;
                    if (payloadLength == 126)
                    {
                        headerSize += 2;
                    }
                    else if (payloadLength == 127)
                    {
                        headerSize += 8;
                    }

                    if (masked) headerSize += 4;

                    // Read rest of the header
                    int remainingHeader = headerSize - 2;
                    bytesRead = 0;
                    while (bytesRead < remainingHeader)
                    {
                        int read = await stream.ReadAsync(headerBuffer, 2 + bytesRead, remainingHeader - bytesRead, _cts.Token).ConfigureAwait(false);
                        if (read == 0) return;
                        bytesRead += read;
                    }

                    int offset = 2;
                    long dataLength = payloadLength;
                    if (payloadLength == 126)
                    {
                        dataLength = (headerBuffer[offset] << 8) | headerBuffer[offset + 1];
                        offset += 2;
                    }
                    else if (payloadLength == 127)
                    {
                        // Network byte order is big-endian. Reverse into a temp buffer so that
                        // the in-place reverse cannot corrupt the mask-key bytes that immediately
                        // follow the 8-byte length field inside headerBuffer.
                        byte[] lenBytes = new byte[8];
                        Array.Copy(headerBuffer, offset, lenBytes, 0, 8);
                        Array.Reverse(lenBytes);
                        dataLength = BitConverter.ToInt64(lenBytes, 0);
                        offset += 8;
                    }

                    byte[] maskKey = null;
                    if (masked)
                    {
                        maskKey = new byte[4];
                        Array.Copy(headerBuffer, offset, maskKey, 0, 4);
                        offset += 4;
                    }

                    // Protect against large payloads
                    if (dataLength > 1024 * 64) return;

                    byte[] payload = new byte[dataLength];
                    bytesRead = 0;
                    while (bytesRead < dataLength)
                    {
                        int read = await stream.ReadAsync(payload, bytesRead, (int)dataLength - bytesRead, _cts.Token).ConfigureAwait(false);
                        if (read == 0) return;
                        bytesRead += read;
                    }

                    if (masked && maskKey != null)
                    {
                        for (int i = 0; i < payload.Length; i++)
                        {
                            payload[i] = (byte)(payload[i] ^ maskKey[i % 4]);
                        }
                    }

                    if (opcode == 9) // Ping
                    {
                        // Send Pong
                        byte[] pong = new byte[2];
                        pong[0] = 0x8A; // FIN + Pong
                        pong[1] = 0x00;
                        await stream.WriteAsync(pong, 0, 2).ConfigureAwait(false);
                        await stream.FlushAsync().ConfigureAwait(false);
                    }
                    else if (opcode == 1) // Text frame
                    {
                        string message = Encoding.UTF8.GetString(payload);
                        ProcessWebSocketCommand(message);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"HandleWebSocketAsync error: {ex.Message}");
                    break;
                }
            }
            System.Threading.Interlocked.Decrement(ref _activeWsClients);
        }

        private void ProcessWebSocketCommand(string message)
        {
            try
            {
                if (string.IsNullOrEmpty(message)) return;

                // Simple format: cmd:volume_up, mousemove:10,-5, type:hello
                int colonIdx = message.IndexOf(':');
                if (colonIdx > 0)
                {
                    string action = message.Substring(0, colonIdx);
                    string data = message.Substring(colonIdx + 1);

                    if (action == "mousemove")
                    {
                        int commaIdx = data.IndexOf(',');
                        if (commaIdx > 0)
                        {
                            if (int.TryParse(data.Substring(0, commaIdx), out int dx) &&
                                int.TryParse(data.Substring(commaIdx + 1), out int dy))
                            {
                                MoveMouseCursor(dx, dy);
                            }
                        }
                    }
                    else if (action == "type")
                    {
                        InjectUnicodeText(data);
                    }
                    else if (action == "cmd")
                    {
                        ExecuteCommand(data, null);
                    }
                }
                else
                {
                    // Fallback to plain command string if it's just a simple action
                    ExecuteCommand(message, null);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"ProcessWebSocketCommand error: {ex.Message}");
            }
        }


        // ── Serve Remote HTML Page ────────────────────────────────────────────

        private static string   _cachedRemoteHtml     = null;
        private static DateTime _lastRemoteHtmlWrite  = DateTime.MinValue;
        private static readonly object _htmlCacheLock = new object();

        private async Task ServeRemotePageAsync(NetworkStream stream)
        {
            string baseDir        = AppDomain.CurrentDomain.BaseDirectory;
            string remoteHtmlPath = Path.Combine(baseDir, "remote.html");

            if (File.Exists(remoteHtmlPath))
            {
                try
                {
                    string html;
                    DateTime lastWrite = File.GetLastWriteTimeUtc(remoteHtmlPath);
                    lock (_htmlCacheLock)
                    {
                        if (_cachedRemoteHtml == null || lastWrite > _lastRemoteHtmlWrite)
                        {
                            _cachedRemoteHtml = File.ReadAllText(remoteHtmlPath, Encoding.UTF8);
                            _lastRemoteHtmlWrite = lastWrite;
                        }
                        html = _cachedRemoteHtml;
                    }

                    // Inject the live server URL so the mobile page always talks to the right host
                    html = html.Replace("window.TV_SERVER_URL = '';",
                                        $"window.TV_SERVER_URL = '{ServerUrl}';");

                    byte[] body = Encoding.UTF8.GetBytes(html);
                    await SendResponseAsync(stream, 200, "OK", "text/html", body)
                        .ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"ServeRemotePage failed: {ex.Message}");
                }
            }

            // Fallback: minimal inline page
            string fallback = $@"<!DOCTYPE html>
<html>
<head>
  <meta name='viewport' content='width=device-width, initial-scale=1.0'>
  <title>Prayas TV Remote</title>
  <style>
    body {{ background:#0c0e14; color:#fff; font-family:sans-serif; display:flex;
           flex-direction:column; align-items:center; justify-content:center;
           height:100vh; margin:0; text-align:center; }}
    h1 {{ color:#107C10; }} p {{ color:#8f95a5; max-width:300px; line-height:1.5; }}
  </style>
</head>
<body>
  <h1>Prayas TV Launcher</h1>
  <p>Open <strong>{ServerUrl}</strong> on your phone browser,
     or ensure <em>remote.html</em> exists next to the launcher exe.</p>
  <button onclick='location.reload()'
          style='background:#107C10;border:none;color:#fff;padding:14px 28px;
                 border-radius:30px;font-size:16px;cursor:pointer;margin-top:16px'>
    Retry
  </button>
</body>
</html>";
            await SendResponseAsync(stream, 200, "OK", "text/html",
                Encoding.UTF8.GetBytes(fallback)).ConfigureAwait(false);
        }

        // ── Response Helpers ──────────────────────────────────────────────────

        private static Task SendJsonAsync(NetworkStream stream, int status, string json)
            => SendResponseAsync(stream, status,
                                 status == 200 ? "OK" : "Error",
                                 "application/json",
                                 Encoding.UTF8.GetBytes(json));

        private static async Task SendResponseAsync(NetworkStream stream,
                                                    int    statusCode,
                                                    string statusText,
                                                    string contentType,
                                                    byte[] body)
        {
            try
            {
                var hdr = new StringBuilder();
                hdr.AppendLine($"HTTP/1.1 {statusCode} {statusText}");
                hdr.AppendLine($"Content-Type: {contentType}; charset=utf-8");
                hdr.AppendLine($"Content-Length: {body.Length}");
                hdr.AppendLine("Connection: close");
                hdr.AppendLine("Access-Control-Allow-Origin: *");
                hdr.AppendLine("Access-Control-Allow-Methods: GET, POST, OPTIONS");
                hdr.AppendLine("Access-Control-Allow-Headers: Content-Type");
                hdr.AppendLine("Cache-Control: no-store");
                hdr.AppendLine();   // blank line marks end of headers

                byte[] hdrBytes = Encoding.UTF8.GetBytes(hdr.ToString());
                await stream.WriteAsync(hdrBytes, 0, hdrBytes.Length).ConfigureAwait(false);
                if (body.Length > 0)
                    await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SendResponse error: {ex.Message}");
            }
        }

        // ── Keyboard Simulation via SendInput ─────────────────────────────────

        private static readonly int _inputSize = Marshal.SizeOf(typeof(INPUT));

        private static bool _isAltHeld = false;
        private static System.Threading.Timer _altSafetyTimer = null;

        /// <summary>Simulate a press+release of a virtual key system-wide via SendInput.</summary>
        private static void SimulateKey(ushort vk, bool extended = false)
        {
            try
            {
                uint flags = extended ? KEYEVENTF_EXTENDEDKEY : 0;
                var inputs = new INPUT[2];
                inputs[0] = new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } } };
                inputs[1] = new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags | KEYEVENTF_KEYUP } } };
                SendInput(2, inputs, _inputSize);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SimulateKey 0x{vk:X4} error: {ex.Message}");
            }
        }

        /// <summary>Simulate single key down or key up system-wide via SendInput.</summary>
        private static void SimulateKeyState(ushort vk, bool isDown, bool extended = false)
        {
            try
            {
                uint flags = (extended ? KEYEVENTF_EXTENDEDKEY : 0) | (isDown ? 0 : KEYEVENTF_KEYUP);
                var inputs = new INPUT[1];
                inputs[0] = new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = flags } } };
                SendInput(1, inputs, _inputSize);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SimulateKeyState 0x{vk:X4} (isDown={isDown}) error: {ex.Message}");
            }
        }

        private static void SetAltHeld(bool held)
        {
            if (held == _isAltHeld) return;
            _isAltHeld = held;
            SimulateKeyState(VK_MENU, held);

            if (_altSafetyTimer != null)
            {
                _altSafetyTimer.Dispose();
                _altSafetyTimer = null;
            }

            if (held)
            {
                // Safety timer: auto-release Alt after 30 seconds to prevent getting stuck if remote disconnects
                _altSafetyTimer = new System.Threading.Timer(_ =>
                {
                    ReleaseAltIfHeld();
                }, null, 30000, System.Threading.Timeout.Infinite);
            }
        }

        public static void ReleaseAltIfHeld()
        {
            if (_isAltHeld)
            {
                _isAltHeld = false;
                SimulateKeyState(VK_MENU, false);
                if (_altSafetyTimer != null)
                {
                    _altSafetyTimer.Dispose();
                    _altSafetyTimer = null;
                }
            }
        }

        /// <summary>
        /// Inject arbitrary Unicode text system-wide using KEYEVENTF_UNICODE.
        /// Works in any focused window: browsers, VS Code, Notepad, Discord, etc.
        /// Handles the full Unicode BMP and surrogate pairs for emoji/extended chars.
        /// </summary>
        public static void InjectUnicodeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return;

            try
            {
                var inputList = new System.Collections.Generic.List<INPUT>(text.Length * 4);

                foreach (char ch in text)
                {
                    short vkRes = VkKeyScan(ch);
                    if (vkRes != -1)
                    {
                        byte vk = (byte)(vkRes & 0xFF);
                        byte shift = (byte)((vkRes >> 8) & 0xFF);
                        bool needShift = (shift & 1) != 0;

                        if (needShift)
                        {
                            inputList.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_SHIFT, dwFlags = 0 } } });
                        }
                        
                        inputList.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = 0 } } });
                        inputList.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = KEYEVENTF_KEYUP } } });
                        
                        if (needShift)
                        {
                            inputList.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wVk = VK_SHIFT, dwFlags = KEYEVENTF_KEYUP } } });
                        }
                    }
                    else
                    {
                        // Fallback to unicode packet for chars not on the keyboard
                        inputList.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } } });
                        inputList.Add(new INPUT { type = INPUT_KEYBOARD, U = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
                    }
                }

                SendInput((uint)inputList.Count, inputList.ToArray(), _inputSize);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"InjectUnicodeText error: {ex.Message}");
            }
        }

        private void MoveMouseCursor(int dx, int dy)
        {
            try
            {
                // If cursor is parked at (0,0), center it first so it's visible on screen.
                GetCursorPos(out POINT curPos);
                if (curPos.X == 0 && curPos.Y == 0)
                {
                    int cx = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width  / 2;
                    int cy = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Height / 2;
                    SetCursorPos(cx, cy);
                }

                // Use SendInput with MOUSEEVENTF_MOVE so Windows treats it as real
                // mouse hardware activity and shows the cursor even when no physical
                // mouse is connected.
                var inputs = new INPUT[1];
                inputs[0] = new INPUT
                {
                    type = INPUT_MOUSE,
                    U = new InputUnion
                    {
                        mi = new MOUSEINPUT_INNER
                        {
                            dx = dx,
                            dy = dy,
                            dwFlags = MOUSEEVENTF_MOVE
                        }
                    }
                };
                SendInput(1, inputs, _inputSize);

                // Notify MainForm so it can un-hide the WebView2 cursor CSS class.
                OnTrackpadMoved?.Invoke();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"MoveMouseCursor error: {ex.Message}");
            }
        }

        private void SimulateMouseClick()
        {
            try
            {
                var inputs = new INPUT[2];
                inputs[0] = new INPUT { type = INPUT_MOUSE, U = new InputUnion { mi = new MOUSEINPUT_INNER { dwFlags = MOUSEEVENTF_LEFTDOWN } } };
                inputs[1] = new INPUT { type = INPUT_MOUSE, U = new InputUnion { mi = new MOUSEINPUT_INNER { dwFlags = MOUSEEVENTF_LEFTUP  } } };
                SendInput(2, inputs, _inputSize);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SimulateMouseClick error: {ex.Message}");
            }
        }

        private void SimulateMouseRightClick()
        {
            try
            {
                var inputs = new INPUT[2];
                inputs[0] = new INPUT { type = INPUT_MOUSE, U = new InputUnion { mi = new MOUSEINPUT_INNER { dwFlags = MOUSEEVENTF_RIGHTDOWN } } };
                inputs[1] = new INPUT { type = INPUT_MOUSE, U = new InputUnion { mi = new MOUSEINPUT_INNER { dwFlags = MOUSEEVENTF_RIGHTUP  } } };
                SendInput(2, inputs, _inputSize);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"SimulateMouseRightClick error: {ex.Message}");
            }
        }

        // ── IP Address Detection ──────────────────────────────────────────────

        private static bool IsVirtualOrTunnelAdapter(System.Net.NetworkInformation.NetworkInterface nic)
        {
            if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                return true;

            string text = ((nic.Description ?? "") + " " + (nic.Name ?? "")).ToLowerInvariant();
            return text.Contains("virtual")
                || text.Contains("vmware")
                || text.Contains("vbox")
                || text.Contains("hyper-v")
                || text.Contains("wsl")
                || text.Contains("docker")
                || text.Contains("tap-")
                || text.Contains("tun")
                || text.Contains("loopback")
                || text.Contains("wi-fi direct");
        }

        private static string GetLocalIPAddress()
        {
            // Priority 1: Physical Wireless80211 / Ethernet interfaces with a valid Default Gateway
            try
            {
                string secondaryGatewayIp = null;
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                        continue;

                    var ipProps = nic.GetIPProperties();
                    if (ipProps.GatewayAddresses == null || ipProps.GatewayAddresses.Count == 0) continue;

                    bool isPhysicalLan = !IsVirtualOrTunnelAdapter(nic) &&
                        (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211 ||
                         nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Ethernet ||
                         nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.GigabitEthernet);

                    foreach (var addr in ipProps.UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string s = addr.Address.ToString();
                        if (IPAddress.IsLoopback(addr.Address) || s.StartsWith("169.254", StringComparison.Ordinal))
                            continue;

                        if (isPhysicalLan) return s;
                        if (secondaryGatewayIp == null) secondaryGatewayIp = s;
                    }
                }
                if (!string.IsNullOrEmpty(secondaryGatewayIp))
                    return secondaryGatewayIp;
            }
            catch { /* fallback below */ }

            // Priority 2: Use UDP routing trick (OS routing table lookup)
            try
            {
                using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    socket.Connect("8.8.8.8", 65530);
                    var ep = socket.LocalEndPoint as IPEndPoint;
                    if (ep != null && !IPAddress.IsLoopback(ep.Address))
                        return ep.Address.ToString();
                }
            }
            catch { /* fallback below */ }

            // Priority 3: Enumerate all IPv4 addresses from host entry
            try
            {
                var host = Dns.GetHostEntry(Dns.GetHostName());
                foreach (var ip in host.AddressList)
                {
                    if (ip.AddressFamily == AddressFamily.InterNetwork)
                    {
                        string s = ip.ToString();
                        if (!IPAddress.IsLoopback(ip)
                            && !s.StartsWith("169.254")    // link-local
                            && !s.StartsWith("192.168.56") // VirtualBox
                            && !s.StartsWith("192.168.99") // Docker
                            && !s.StartsWith("172."))      // Hyper-V / WSL
                        {
                            return s;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"GetLocalIPAddress fallback failed: {ex.Message}");
            }

            // Priority 4: Offline PC running Mobile Hotspot directly
            string hotspotFallback = GetActiveHotspotAdapterIp();
            if (!string.IsNullOrEmpty(hotspotFallback))
                return hotspotFallback;

            return "127.0.0.1";
        }

        private string BuildDiscoveryPayload(string baseUrl)
        {
            bool effectiveActive = _hotspotActive || !string.IsNullOrEmpty(GetActiveHotspotAdapterIp());
            bool effectiveCapable = _hotspotCapable || effectiveActive;
            if (!effectiveCapable)
            {
                return _hotspotConfigChecked
                    ? $"PRAYAS_TV:{baseUrl}|||0:0"
                    : $"PRAYAS_TV:{baseUrl}";
            }

            string ssid = _hotspotSsid ?? "";
            string flags = $"1:{(effectiveActive ? "1" : "0")}";
            if (string.IsNullOrEmpty(ssid))
                return $"PRAYAS_TV:{baseUrl}||{HotspotUrl}|{flags}";

            string b64Ssid = Convert.ToBase64String(Encoding.UTF8.GetBytes(ssid));
            return $"PRAYAS_TV:{baseUrl}|{b64Ssid}|{HotspotUrl}|{flags}";
        }

        public string GetPairPayload()
        {
            bool effectiveActive = _hotspotActive || !string.IsNullOrEmpty(GetActiveHotspotAdapterIp());
            bool effectiveCapable = _hotspotCapable || effectiveActive;
            if (!effectiveCapable || string.IsNullOrEmpty(_hotspotSsid))
                return ServerUrl;

            string b64Ssid = Convert.ToBase64String(Encoding.UTF8.GetBytes(_hotspotSsid));
            string b64Pass = string.IsNullOrEmpty(_hotspotPassphrase)
                ? ""
                : Convert.ToBase64String(Encoding.UTF8.GetBytes(_hotspotPassphrase));
            string flags = $"1:{(effectiveActive ? "1" : "0")}";
            return $"PRAYAS_PAIR:{ServerUrl}|{b64Ssid}|{b64Pass}|{HotspotUrl}|{flags}";
        }

        private static string GetConfiguredIcsScopeAddress()
        {
            string[] regPaths =
            {
                @"SYSTEM\CurrentControlSet\Services\icssvc\Settings",
                @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters"
            };
            foreach (string regPath in regPaths)
            {
                try
                {
                    using (var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(regPath))
                    {
                        string val = key?.GetValue("ScopeAddress") as string;
                        if (!string.IsNullOrWhiteSpace(val) && IPAddress.TryParse(val.Trim(), out IPAddress ip) && ip.AddressFamily == AddressFamily.InterNetwork)
                            return ip.ToString();
                    }
                }
                catch { }
            }
            return null;
        }

        private static string GetHotspotIPAddress()
        {
            string active = GetActiveHotspotAdapterIp();
            if (!string.IsNullOrEmpty(active)) return active;
            string configured = GetConfiguredIcsScopeAddress();
            return !string.IsNullOrEmpty(configured) ? configured : "192.168.137.1";
        }

        private static string GetActiveHotspotAdapterIp()
        {
            try
            {
                string configuredScope = GetConfiguredIcsScopeAddress();
                string subnet137Match = null;
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    string desc = ((nic.Description ?? "") + " " + (nic.Name ?? "")).ToLowerInvariant();
                    bool isHotspotDesc = desc.Contains("wi-fi direct virtual adapter")
                        || desc.Contains("hosted network")
                        || desc.Contains("mobile hotspot");

                    foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string s = addr.Address.ToString();
                        if (IPAddress.IsLoopback(addr.Address) || s.StartsWith("169.254", StringComparison.Ordinal))
                            continue;

                        if (isHotspotDesc || (!string.IsNullOrEmpty(configuredScope) && string.Equals(s, configuredScope, StringComparison.Ordinal)))
                            return s;

                        if (subnet137Match == null && s.StartsWith("192.168.137.", StringComparison.Ordinal))
                            subnet137Match = s;
                    }
                }
                return subnet137Match;
            }
            catch { }
            return null;
        }

        private static List<IPAddress> GetActiveSubnetBroadcastAddresses()
        {
            var result = new List<IPAddress>();
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Tunnel)
                        continue;

                    foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork || addr.IPv4Mask == null) continue;
                        string s = addr.Address.ToString();
                        if (IPAddress.IsLoopback(addr.Address) || s.StartsWith("169.254", StringComparison.Ordinal))
                            continue;

                        byte[] ipBytes = addr.Address.GetAddressBytes();
                        byte[] maskBytes = addr.IPv4Mask.GetAddressBytes();
                        if (ipBytes.Length != 4 || maskBytes.Length != 4) continue;

                        byte[] bcastBytes = new byte[4];
                        for (int i = 0; i < 4; i++)
                            bcastBytes[i] = (byte)(ipBytes[i] | (maskBytes[i] ^ 255));

                        var bcast = new IPAddress(bcastBytes);
                        if (!result.Contains(bcast))
                            result.Add(bcast);
                    }
                }
            }
            catch { }
            return result;
        }

        private static IPAddress GetBroadcastForIp(string targetIp)
        {
            try
            {
                foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (var addr in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (addr.Address.AddressFamily != AddressFamily.InterNetwork || addr.IPv4Mask == null) continue;
                        if (string.Equals(addr.Address.ToString(), targetIp, StringComparison.Ordinal))
                        {
                            byte[] ipBytes = addr.Address.GetAddressBytes();
                            byte[] maskBytes = addr.IPv4Mask.GetAddressBytes();
                            byte[] bcastBytes = new byte[4];
                            for (int i = 0; i < 4; i++)
                                bcastBytes[i] = (byte)(ipBytes[i] | (maskBytes[i] ^ 255));
                            return new IPAddress(bcastBytes);
                        }
                    }
                }
                int lastDot = targetIp.LastIndexOf('.');
                if (lastDot > 0 && IPAddress.TryParse(targetIp.Substring(0, lastDot) + ".255", out IPAddress fallback))
                    return fallback;
            }
            catch { }
            return null;
        }

        private static string GetPowerShellExePath()
        {
            string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            return File.Exists(ps) ? ps : "powershell.exe";
        }

        private Task RefreshHotspotConfigAsync()
        {
            lock (_hotspotRefreshLock)
            {
                if (_hotspotRefreshTask != null && !_hotspotRefreshTask.IsCompleted)
                    return _hotspotRefreshTask;

                _hotspotRefreshTask = Task.Run(() =>
                {
                    try
                    {
                        var psi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = GetPowerShellExePath(),
                            Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -Command " +
                                "\"$null=[Windows.Networking.Connectivity.NetworkInformation,Windows.Networking,ContentType=WindowsRuntime];" +
                                "$null=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager,Windows.Networking,ContentType=WindowsRuntime];" +
                                "$list=@();$inet=[Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile();" +
                                "if($inet){$list+=$inet};" +
                                "$list+=[Windows.Networking.Connectivity.NetworkInformation]::GetConnectionProfiles();" +
                                "$foundCap=0;$foundActive=0;$foundSsid='';$foundPass='';" +
                                "foreach($p in $list){if(-not $p){continue};try{" +
                                "$cap=[string][Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($p);" +
                                "if($cap -ne 'Enabled'){continue};" +
                                "$m=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($p);" +
                                "$c=$m.GetCurrentAccessPointConfiguration();" +
                                "if($c -and -not [string]::IsNullOrWhiteSpace($c.Ssid)){" +
                                "$isOn=([string]$m.TetheringOperationalState -eq 'On');" +
                                "if($foundCap -eq 0 -or $isOn){$foundCap=1;$foundActive=$(if($isOn){1}else{0});" +
                                "$foundSsid=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$c.Ssid));" +
                                "$foundPass=$(if([string]::IsNullOrEmpty($c.Passphrase)){''}else{[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes([string]$c.Passphrase))})};" +
                                "if($isOn){break}}}catch{}};" +
                                "Write-Output ($foundCap.ToString()+'|'+$foundActive.ToString()+'|'+$foundSsid+'|'+$foundPass)\"",
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true
                        };
                        using (var proc = System.Diagnostics.Process.Start(psi))
                        {
                            if (proc != null)
                            {
                                string line = (proc.StandardOutput.ReadToEnd() ?? "").Trim();
                                proc.WaitForExit(5000);
                                if (!string.IsNullOrEmpty(line))
                                {
                                    string[] parts = line.Split('|');
                                    bool cap = parts.Length > 0 && parts[0] == "1";
                                    bool active = parts.Length > 1 && parts[1] == "1";
                                    string ssid = (parts.Length > 2 && !string.IsNullOrEmpty(parts[2]))
                                        ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[2]))
                                        : "";
                                    string pass = (parts.Length > 3 && !string.IsNullOrEmpty(parts[3]))
                                        ? Encoding.UTF8.GetString(Convert.FromBase64String(parts[3]))
                                        : "";

                                    _hotspotCapable = cap;
                                    _hotspotActive = active;
                                    _hotspotSsid = cap ? ssid : "";
                                    _hotspotPassphrase = cap ? pass : "";
                                    _hotspotConfigChecked = true;
                                }
                            }
                        }
                        _lastHotspotRefreshUtc = DateTime.UtcNow;
                    }
                    catch { }
                });
                return _hotspotRefreshTask;
            }
        }
    }
}

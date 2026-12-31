using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace WifiQuickConnect
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        private const uint WM_CLOSE = 0x0010;

        [STAThread]
        private static void Main(string[] args)
        {
            if (args != null && args.Length > 0 &&
                string.Equals(args[0], "--ensure-hotspot", StringComparison.OrdinalIgnoreCase))
            {
                bool createdNew;
                using (Mutex m = new Mutex(true, @"Local\TVKK_WqcHotspotBoot", out createdNew))
                {
                    if (createdNew)
                    {
                        SystemActions.EnsureHotspotOnAtBoot();
                    }
                }
                return;
            }

            try { SetProcessDPIAware(); } catch { }

            // Single-instance takeover: close only prior GUI wqc instances (leave --ensure-hotspot worker untouched)
            try
            {
                Process current = Process.GetCurrentProcess();
                Process[] others = Process.GetProcessesByName(current.ProcessName);
                foreach (Process p in others)
                {
                    if (p.Id != current.Id)
                    {
                        try
                        {
                            uint targetPid = (uint)p.Id;
                            bool closedGuiWindow = false;
                            EnumWindows(delegate(IntPtr hWnd, IntPtr lp)
                            {
                                uint pid;
                                GetWindowThreadProcessId(hWnd, out pid);
                                if (pid == targetPid)
                                {
                                    StringBuilder sb = new StringBuilder(64);
                                    GetWindowText(hWnd, sb, sb.Capacity);
                                    if (sb.ToString() == "Wi-Fi Quick Connect")
                                    {
                                        PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                                        closedGuiWindow = true;
                                    }
                                }
                                return true;
                            }, IntPtr.Zero);

                            if (closedGuiWindow && !p.WaitForExit(450))
                                p.Kill();
                        }
                        catch { }
                    }
                    p.Dispose();
                }
            }
            catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new FlyoutForm());
        }
    }

    internal sealed class WifiNetworkEntry
    {
        public string Ssid;
        public string ProfileName;
        public int SignalQuality;
        public bool IsConnected;
        public bool HasProfile;
        public bool IsSecured;
        public int AuthAlgo;
        public int CipherAlgo;
        public bool IsEnterprise;
    }

    internal sealed class ConnectedWifiDetails
    {
        public string Ssid;
        public string ProfileName;
        public string AdapterName;
        public string AdapterDescription;
        public int SignalQuality;
        public uint RxRateKbps;
        public uint TxRateKbps;
        public bool IsSecured;
        public string AuthLabel;
        public string PhyLabel;
        public string IPv4;
        public string Gateway;
        public string Dns;
    }

    internal sealed class ConnectedEthernetDetails
    {
        public string Name;
        public string Description;
        public long SpeedMbps;
        public string IPv4;
        public string Gateway;
        public string Dns;
    }

    internal static class NativeWifi
    {
        public const int WLAN_INTF_OPCODE_RADIO_STATE = 4;
        public const int WLAN_INTF_OPCODE_INTERFACE_STATE = 6;
        public const int WLAN_INTF_OPCODE_CURRENT_CONNECTION = 7;

        public const int DOT11_RADIO_STATE_ON = 1;
        public const int DOT11_RADIO_STATE_OFF = 2;

        public const uint WLAN_AVAILABLE_NETWORK_CONNECTED = 1;
        public const uint WLAN_AVAILABLE_NETWORK_HAS_PROFILE = 2;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WLAN_INTERFACE_INFO
        {
            public Guid InterfaceGuid;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strInterfaceDescription;
            public int isState;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WLAN_PHY_RADIO_STATE
        {
            public uint dwPhyIndex;
            public int dot11SoftwareRadioState;
            public int dot11HardwareRadioState;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WLAN_AVAILABLE_NETWORK
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string strProfileName;
            public uint uSSIDLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] ucSSID;
            public int dot11BssType;
            public uint uNumberOfBssids;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bNetworkConnectable;
            public uint wlanNotConnectableReason;
            public uint uNumberOfPhyTypes;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public int[] dot11PhyTypes;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bMorePhyTypes;
            public uint wlanSignalQuality;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bSecurityEnabled;
            public int dot11DefaultAuthAlgorithm;
            public int dot11DefaultCipherAlgorithm;
            public uint dwFlags;
            public uint dwReserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WLAN_CONNECTION_PARAMETERS
        {
            public int wlanConnectionMode;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string strProfile;
            public IntPtr pDot11Ssid;
            public IntPtr pDesiredBssidList;
            public int dot11BssType;
            public uint dwFlags;
        }

        [DllImport("wlanapi.dll")]
        public static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved, out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanScan(IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pDot11Ssid, IntPtr pIeData, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanGetAvailableNetworkList(IntPtr hClientHandle, ref Guid pInterfaceGuid, uint dwFlags, IntPtr pReserved, out IntPtr ppAvailableNetworkList);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid, int OpCode, IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData, out int pWlanOpcodeValueType);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanSetInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid, int OpCode, uint dwDataSize, IntPtr pData, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanConnect(IntPtr hClientHandle, ref Guid pInterfaceGuid, ref WLAN_CONNECTION_PARAMETERS pConnectionParameters, IntPtr pReserved);

        [DllImport("wlanapi.dll")]
        public static extern uint WlanDisconnect(IntPtr hClientHandle, ref Guid pInterfaceGuid, IntPtr pReserved);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        public static extern uint WlanSetProfile(IntPtr hClientHandle, ref Guid pInterfaceGuid, uint dwFlags,
            [MarshalAs(UnmanagedType.LPWStr)] string strProfileXml,
            [MarshalAs(UnmanagedType.LPWStr)] string strAllUserProfileSecurity,
            [MarshalAs(UnmanagedType.Bool)] bool bOverwrite,
            IntPtr pReserved,
            out uint pdwReasonCode);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        public static extern uint WlanDeleteProfile(IntPtr hClientHandle, ref Guid pInterfaceGuid,
            [MarshalAs(UnmanagedType.LPWStr)] string strProfileName, IntPtr pReserved);

        [DllImport("wlanapi.dll", CharSet = CharSet.Unicode)]
        public static extern uint WlanGetProfile(IntPtr hClientHandle, ref Guid pInterfaceGuid,
            [MarshalAs(UnmanagedType.LPWStr)] string strProfileName, IntPtr pReserved,
            out IntPtr pstrProfileXml, ref uint pdwFlags, out uint pdwGrantedAccess);

        [DllImport("wlanapi.dll")]
        public static extern void WlanFreeMemory(IntPtr pMemory);

        public static bool TryGetPrimaryInterface(out Guid ifaceGuid, out string ifaceDesc, out int ifaceState)
        {
            ifaceGuid = Guid.Empty;
            ifaceDesc = "";
            ifaceState = 0;

            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0)
                return false;

            IntPtr listPtr = IntPtr.Zero;
            try
            {
                if (WlanEnumInterfaces(handle, IntPtr.Zero, out listPtr) != 0 || listPtr == IntPtr.Zero)
                    return false;

                int count = Marshal.ReadInt32(listPtr, 0);
                if (count <= 0)
                    return false;

                int itemSize = Marshal.SizeOf(typeof(WLAN_INTERFACE_INFO));
                int bestScore = int.MinValue;

                for (int i = 0; i < count; i++)
                {
                    IntPtr itemPtr = IntPtr.Add(listPtr, 8 + (i * itemSize));
                    WLAN_INTERFACE_INFO info = (WLAN_INTERFACE_INFO)Marshal.PtrToStructure(itemPtr, typeof(WLAN_INTERFACE_INFO));
                    string desc = info.strInterfaceDescription ?? "Wi-Fi";
                    string lower = desc.ToLowerInvariant();
                    bool isVirtual = lower.Contains("wi-fi direct") || lower.Contains("virtual") || lower.Contains("hosted network");

                    int score = 0;
                    if (!isVirtual) score += 100;
                    if (info.isState == 1) score += 50; // connected
                    else if (info.isState == 4) score += 20; // disconnected/ready
                    else if (info.isState == 0) score -= 20; // not ready

                    if (score > bestScore)
                    {
                        bestScore = score;
                        ifaceGuid = info.InterfaceGuid;
                        ifaceDesc = desc;
                        ifaceState = info.isState;
                    }
                }
                return ifaceGuid != Guid.Empty;
            }
            finally
            {
                if (listPtr != IntPtr.Zero) WlanFreeMemory(listPtr);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        public static bool IsWifiRadioOn(Guid ifaceGuid)
        {
            if (ifaceGuid == Guid.Empty) return false;
            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0)
                return false;

            IntPtr data = IntPtr.Zero;
            try
            {
                uint sz;
                int vt;
                if (WlanQueryInterface(handle, ref ifaceGuid, WLAN_INTF_OPCODE_RADIO_STATE, IntPtr.Zero, out sz, out data, out vt) != 0 || data == IntPtr.Zero)
                    return false;

                int numPhys = Marshal.ReadInt32(data, 0);
                for (int i = 0; i < numPhys && i < 64; i++)
                {
                    int off = 4 + (i * 12);
                    int sw = Marshal.ReadInt32(data, off + 4);
                    int hw = Marshal.ReadInt32(data, off + 8);
                    if (sw == DOT11_RADIO_STATE_ON && hw != DOT11_RADIO_STATE_OFF)
                        return true;
                }
                return false;
            }
            finally
            {
                if (data != IntPtr.Zero) WlanFreeMemory(data);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        public static bool SetWifiRadio(Guid ifaceGuid, bool turnOn, out string error)
        {
            error = null;
            if (ifaceGuid == Guid.Empty)
            {
                error = "No Wi-Fi adapter found.";
                return false;
            }

            uint neg;
            IntPtr handle;
            uint r = WlanOpenHandle(2, IntPtr.Zero, out neg, out handle);
            if (r != 0)
            {
                error = "WlanOpenHandle failed (" + r + ").";
                return false;
            }

            IntPtr data = IntPtr.Zero;
            try
            {
                uint sz;
                int vt;
                int numPhys = 1;
                if (WlanQueryInterface(handle, ref ifaceGuid, WLAN_INTF_OPCODE_RADIO_STATE, IntPtr.Zero, out sz, out data, out vt) == 0 && data != IntPtr.Zero)
                {
                    numPhys = Math.Max(1, Math.Min(64, Marshal.ReadInt32(data, 0)));
                }

                int structSize = Marshal.SizeOf(typeof(WLAN_PHY_RADIO_STATE));
                IntPtr statePtr = Marshal.AllocHGlobal(structSize);
                try
                {
                    uint lastErr = 0;
                    for (int i = 0; i < numPhys; i++)
                    {
                        WLAN_PHY_RADIO_STATE st = new WLAN_PHY_RADIO_STATE();
                        st.dwPhyIndex = (uint)i;
                        st.dot11SoftwareRadioState = turnOn ? DOT11_RADIO_STATE_ON : DOT11_RADIO_STATE_OFF;
                        st.dot11HardwareRadioState = 0;
                        Marshal.StructureToPtr(st, statePtr, false);
                        uint setRes = WlanSetInterface(handle, ref ifaceGuid, WLAN_INTF_OPCODE_RADIO_STATE, (uint)structSize, statePtr, IntPtr.Zero);
                        if (setRes != 0) lastErr = setRes;
                    }
                    if (lastErr != 0)
                    {
                        error = "Could not toggle Wi-Fi radio (error " + lastErr + ").";
                        return false;
                    }
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(statePtr);
                }
            }
            finally
            {
                if (data != IntPtr.Zero) WlanFreeMemory(data);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        public static void TriggerScan(Guid ifaceGuid)
        {
            if (ifaceGuid == Guid.Empty) return;
            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0) return;
            try { WlanScan(handle, ref ifaceGuid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }

        public static ConnectedWifiDetails GetCurrentConnection(Guid ifaceGuid, string ifaceDesc)
        {
            if (ifaceGuid == Guid.Empty) return null;
            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0) return null;

            IntPtr data = IntPtr.Zero;
            try
            {
                uint sz;
                int vt;
                if (WlanQueryInterface(handle, ref ifaceGuid, WLAN_INTF_OPCODE_CURRENT_CONNECTION, IntPtr.Zero, out sz, out data, out vt) != 0 || data == IntPtr.Zero || sz < 604)
                    return null;

                int isState = Marshal.ReadInt32(data, 0);
                if (isState != 1) return null;

                byte[] profileBytes = new byte[512];
                Marshal.Copy(IntPtr.Add(data, 8), profileBytes, 0, 512);
                string profileName = Encoding.Unicode.GetString(profileBytes).TrimEnd('\0');

                int ssidLen = Math.Max(0, Math.Min(32, Marshal.ReadInt32(data, 520)));
                byte[] ssidBytes = new byte[ssidLen];
                Marshal.Copy(IntPtr.Add(data, 524), ssidBytes, 0, ssidLen);
                string ssid = Encoding.UTF8.GetString(ssidBytes);
                if (string.IsNullOrEmpty(ssid)) ssid = profileName;

                int phyType = Marshal.ReadInt32(data, 568);
                int signal = Marshal.ReadInt32(data, 576);
                uint rxRate = (uint)Marshal.ReadInt32(data, 580);
                uint txRate = (uint)Marshal.ReadInt32(data, 584);
                bool sec = Marshal.ReadInt32(data, 588) != 0;
                int auth = Marshal.ReadInt32(data, 596);

                ConnectedWifiDetails details = new ConnectedWifiDetails();
                details.Ssid = ssid;
                details.ProfileName = profileName;
                details.AdapterDescription = ifaceDesc;
                details.SignalQuality = signal;
                details.RxRateKbps = rxRate;
                details.TxRateKbps = txRate;
                details.IsSecured = sec;
                details.AuthLabel = FormatAuth(auth, sec);
                details.PhyLabel = FormatPhy(phyType);
                PopulateIpInfo(ifaceGuid, details);
                return details;
            }
            finally
            {
                if (data != IntPtr.Zero) WlanFreeMemory(data);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        private static void PopulateIpInfo(Guid ifaceGuid, ConnectedWifiDetails details)
        {
            details.AdapterName = "Wi-Fi";
            details.IPv4 = "-";
            details.Gateway = "-";
            details.Dns = "-";
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                foreach (NetworkInterface nic in nics)
                {
                    Guid g;
                    if (!Guid.TryParse(nic.Id, out g) || g != ifaceGuid) continue;

                    details.AdapterName = nic.Name;
                    IPInterfaceProperties props = nic.GetIPProperties();
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            details.IPv4 = ua.Address.ToString();
                            break;
                        }
                    }
                    foreach (GatewayIPAddressInformation gw in props.GatewayAddresses)
                    {
                        if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            details.Gateway = gw.Address.ToString();
                            break;
                        }
                    }
                    List<string> dnsList = new List<string>();
                    foreach (var d in props.DnsAddresses)
                    {
                        if (d.AddressFamily == AddressFamily.InterNetwork)
                            dnsList.Add(d.ToString());
                    }
                    if (dnsList.Count > 0) details.Dns = string.Join(", ", dnsList.ToArray());
                    break;
                }
            }
            catch { }
        }

        public static List<WifiNetworkEntry> GetNetworks(Guid ifaceGuid)
        {
            List<WifiNetworkEntry> result = new List<WifiNetworkEntry>();
            if (ifaceGuid == Guid.Empty) return result;

            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0) return result;

            IntPtr netList = IntPtr.Zero;
            try
            {
                if (WlanGetAvailableNetworkList(handle, ref ifaceGuid, 0, IntPtr.Zero, out netList) != 0 || netList == IntPtr.Zero)
                    return result;

                int count = Marshal.ReadInt32(netList, 0);
                IntPtr itemPtr = IntPtr.Add(netList, 8);
                int sz = Marshal.SizeOf(typeof(WLAN_AVAILABLE_NETWORK));

                Dictionary<string, WifiNetworkEntry> map = new Dictionary<string, WifiNetworkEntry>(StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    WLAN_AVAILABLE_NETWORK raw = (WLAN_AVAILABLE_NETWORK)Marshal.PtrToStructure(IntPtr.Add(itemPtr, i * sz), typeof(WLAN_AVAILABLE_NETWORK));
                    int len = (int)Math.Min(32u, raw.uSSIDLength);
                    string ssid = len > 0 ? Encoding.UTF8.GetString(raw.ucSSID, 0, len) : "";
                    if (string.IsNullOrEmpty(ssid)) continue; // skip hidden empty SSIDs

                    bool isConn = (raw.dwFlags & WLAN_AVAILABLE_NETWORK_CONNECTED) != 0;
                    bool hasProf = (raw.dwFlags & WLAN_AVAILABLE_NETWORK_HAS_PROFILE) != 0;

                    WifiNetworkEntry existing;
                    if (map.TryGetValue(ssid, out existing))
                    {
                        bool replace = (isConn && !existing.IsConnected) ||
                                       (isConn == existing.IsConnected && hasProf && !existing.HasProfile) ||
                                       (isConn == existing.IsConnected && hasProf == existing.HasProfile && raw.wlanSignalQuality > existing.SignalQuality);
                        if (!replace) continue;
                    }

                    WifiNetworkEntry entry = new WifiNetworkEntry();
                    entry.Ssid = ssid;
                    entry.ProfileName = string.IsNullOrEmpty(raw.strProfileName) ? ssid : raw.strProfileName;
                    entry.SignalQuality = (int)raw.wlanSignalQuality;
                    entry.IsConnected = isConn;
                    entry.HasProfile = hasProf;
                    entry.IsSecured = raw.bSecurityEnabled;
                    entry.AuthAlgo = raw.dot11DefaultAuthAlgorithm;
                    entry.CipherAlgo = raw.dot11DefaultCipherAlgorithm;
                    entry.IsEnterprise = (raw.dot11DefaultAuthAlgorithm == 3 || raw.dot11DefaultAuthAlgorithm == 6 || raw.dot11DefaultAuthAlgorithm == 8);
                    map[ssid] = entry;
                }

                result.AddRange(map.Values);
                result.Sort(delegate(WifiNetworkEntry a, WifiNetworkEntry b)
                {
                    if (a.IsConnected != b.IsConnected) return a.IsConnected ? -1 : 1;
                    if (a.HasProfile != b.HasProfile) return a.HasProfile ? -1 : 1;
                    int sigCmp = b.SignalQuality.CompareTo(a.SignalQuality);
                    if (sigCmp != 0) return sigCmp;
                    return string.Compare(a.Ssid, b.Ssid, StringComparison.OrdinalIgnoreCase);
                });
            }
            finally
            {
                if (netList != IntPtr.Zero) WlanFreeMemory(netList);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
            return result;
        }

        public static bool IsAutoConnectProfile(Guid ifaceGuid, string profileName)
        {
            if (ifaceGuid == Guid.Empty || string.IsNullOrEmpty(profileName)) return true;
            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0) return true;

            IntPtr xmlPtr = IntPtr.Zero;
            try
            {
                uint flags = 0;
                uint access;
                if (WlanGetProfile(handle, ref ifaceGuid, profileName, IntPtr.Zero, out xmlPtr, ref flags, out access) == 0 && xmlPtr != IntPtr.Zero)
                {
                    string xml = Marshal.PtrToStringUni(xmlPtr) ?? "";
                    return xml.IndexOf("<connectionMode>manual</connectionMode>", StringComparison.OrdinalIgnoreCase) < 0;
                }
            }
            catch { }
            finally
            {
                if (xmlPtr != IntPtr.Zero) WlanFreeMemory(xmlPtr);
                WlanCloseHandle(handle, IntPtr.Zero);
            }
            return true;
        }

        public static void SetProfileConnectionMode(string profileName, bool autoConnect)
        {
            if (string.IsNullOrEmpty(profileName)) return;
            try
            {
                string mode = autoConnect ? "auto" : "manual";
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "netsh.exe"),
                    Arguments = string.Format("wlan set profileparameter name=\"{0}\" connectionmode={1}", profileName.Replace("\"", ""), mode),
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (Process p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(3000);
                }
            }
            catch { }
        }

        public static bool ConnectWithExistingProfile(Guid ifaceGuid, string profileName, bool autoConnect, out string error)
        {
            error = null;
            SetProfileConnectionMode(profileName, autoConnect);

            uint neg;
            IntPtr handle;
            uint r = WlanOpenHandle(2, IntPtr.Zero, out neg, out handle);
            if (r != 0)
            {
                error = "Could not open WLAN handle (" + r + ").";
                return false;
            }
            try
            {
                WLAN_CONNECTION_PARAMETERS cp = new WLAN_CONNECTION_PARAMETERS();
                cp.wlanConnectionMode = 0; // wlan_connection_mode_profile
                cp.strProfile = profileName;
                cp.pDot11Ssid = IntPtr.Zero;
                cp.pDesiredBssidList = IntPtr.Zero;
                cp.dot11BssType = 1; // infrastructure
                cp.dwFlags = 0;

                uint cr = WlanConnect(handle, ref ifaceGuid, ref cp, IntPtr.Zero);
                if (cr != 0)
                {
                    error = "Connection failed (error " + cr + ").";
                    return false;
                }
                return true;
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        public static bool ConnectNewProfile(Guid ifaceGuid, WifiNetworkEntry net, string passphrase, bool autoConnect, out string error)
        {
            error = null;
            if (net.IsEnterprise)
            {
                error = "Enterprise (802.1X) networks require Windows Settings.";
                return false;
            }

            string authXml;
            string encXml;
            bool needsKey = net.IsSecured;

            if (!net.IsSecured || net.AuthAlgo == 1)
            {
                authXml = "open";
                encXml = "none";
                needsKey = false;
            }
            else if (net.AuthAlgo == 10) // OWE
            {
                authXml = "OWE";
                encXml = "none";
                needsKey = false;
            }
            else if (net.AuthAlgo == 9) // WPA3-SAE
            {
                authXml = "WPA3SAE";
                encXml = "AES";
            }
            else if (net.AuthAlgo == 4) // WPA-PSK
            {
                authXml = "WPAPSK";
                encXml = (net.CipherAlgo == 2) ? "TKIP" : "AES";
            }
            else // Default WPA2-PSK (7)
            {
                authXml = "WPA2PSK";
                encXml = (net.CipherAlgo == 2) ? "TKIP" : "AES";
            }

            if (needsKey && (string.IsNullOrEmpty(passphrase) || passphrase.Length < 8))
            {
                error = "Network security key must be at least 8 characters.";
                return false;
            }

            byte[] ssidBytes = Encoding.UTF8.GetBytes(net.Ssid);
            StringBuilder hexBuilder = new StringBuilder(ssidBytes.Length * 2);
            foreach (byte b in ssidBytes) hexBuilder.AppendFormat("{0:X2}", b);

            string escapedName = SecurityElement.Escape(net.Ssid);
            string connMode = autoConnect ? "auto" : "manual";

            StringBuilder xml = new StringBuilder();
            xml.Append("<?xml version=\"1.0\"?>");
            xml.Append("<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">");
            xml.Append("<name>").Append(escapedName).Append("</name>");
            xml.Append("<SSIDConfig><SSID>");
            xml.Append("<hex>").Append(hexBuilder.ToString()).Append("</hex>");
            xml.Append("<name>").Append(escapedName).Append("</name>");
            xml.Append("</SSID></SSIDConfig>");
            xml.Append("<connectionType>ESS</connectionType>");
            xml.Append("<connectionMode>").Append(connMode).Append("</connectionMode>");
            xml.Append("<MSM><security><authEncryption>");
            xml.Append("<authentication>").Append(authXml).Append("</authentication>");
            xml.Append("<encryption>").Append(encXml).Append("</encryption>");
            xml.Append("<useOneX>false</useOneX>");
            xml.Append("</authEncryption>");
            if (needsKey)
            {
                xml.Append("<sharedKey><keyType>passPhrase</keyType><protected>false</protected>");
                xml.Append("<keyMaterial>").Append(SecurityElement.Escape(passphrase)).Append("</keyMaterial>");
                xml.Append("</sharedKey>");
            }
            xml.Append("</security></MSM></WLANProfile>");

            uint neg;
            IntPtr handle;
            uint r = WlanOpenHandle(2, IntPtr.Zero, out neg, out handle);
            if (r != 0)
            {
                error = "Could not open WLAN handle (" + r + ").";
                return false;
            }
            try
            {
                uint reason;
                uint sr = WlanSetProfile(handle, ref ifaceGuid, 0, xml.ToString(), null, true, IntPtr.Zero, out reason);
                if (sr != 0)
                {
                    error = "Could not save Wi-Fi profile (error " + sr + ", reason " + reason + ").";
                    return false;
                }

                WLAN_CONNECTION_PARAMETERS cp = new WLAN_CONNECTION_PARAMETERS();
                cp.wlanConnectionMode = 0;
                cp.strProfile = net.Ssid;
                cp.pDot11Ssid = IntPtr.Zero;
                cp.pDesiredBssidList = IntPtr.Zero;
                cp.dot11BssType = 1;
                cp.dwFlags = 0;

                uint cr = WlanConnect(handle, ref ifaceGuid, ref cp, IntPtr.Zero);
                if (cr != 0)
                {
                    WlanDeleteProfile(handle, ref ifaceGuid, net.Ssid, IntPtr.Zero);
                    error = "Connection failed (error " + cr + ").";
                    return false;
                }
                return true;
            }
            finally
            {
                WlanCloseHandle(handle, IntPtr.Zero);
            }
        }

        public static void Disconnect(Guid ifaceGuid)
        {
            if (ifaceGuid == Guid.Empty) return;
            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0) return;
            try { WlanDisconnect(handle, ref ifaceGuid, IntPtr.Zero); }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }

        public static void DeleteProfile(Guid ifaceGuid, string profileName)
        {
            if (ifaceGuid == Guid.Empty || string.IsNullOrEmpty(profileName)) return;
            uint neg;
            IntPtr handle;
            if (WlanOpenHandle(2, IntPtr.Zero, out neg, out handle) != 0) return;
            try { WlanDeleteProfile(handle, ref ifaceGuid, profileName, IntPtr.Zero); }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }

        private static string FormatAuth(int auth, bool sec)
        {
            if (!sec) return "Open";
            switch (auth)
            {
                case 1: return "Open";
                case 2: return "WEP Shared";
                case 3: return "WPA-Enterprise";
                case 4: return "WPA-Personal";
                case 6: return "WPA2-Enterprise";
                case 7: return "WPA2-Personal";
                case 8: return "WPA3-Enterprise";
                case 9: return "WPA3-Personal";
                case 10: return "Enhanced Open (OWE)";
                default: return "Secured";
            }
        }

        private static string FormatPhy(int phy)
        {
            switch (phy)
            {
                case 4: return "802.11a";
                case 5: return "802.11b";
                case 6: return "802.11g";
                case 7: return "802.11n";
                case 8: return "802.11ac";
                case 9: return "802.11ad";
                case 10: return "802.11ax";
                default: return "Wi-Fi";
            }
        }
    }

    internal static class SystemActions
    {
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

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);

        [DllImport("shell32.dll", PreserveSig = true)]
        private static extern int SHCreateShellItemArrayFromShellItem(IntPtr psi, ref Guid riid, out IntPtr ppv);

        public static bool IsAirplaneModeOn()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"System\CurrentControlSet\Control\RadioManagement\SystemRadioState"))
                {
                    if (key != null)
                    {
                        object v = key.GetValue("");
                        if (v != null && Convert.ToInt32(v) == 1)
                            return true;
                    }
                }
            }
            catch { }
            return false;
        }

        private static string GetPowerShellExePath()
        {
            string ps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            return File.Exists(ps) ? ps : "powershell.exe";
        }

        private const string TetheringProfileResolvePs =
            "$null=[Windows.Networking.Connectivity.NetworkInformation,Windows.Networking,ContentType=WindowsRuntime];" +
            "$null=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager,Windows.Networking,ContentType=WindowsRuntime];" +
            "$m=$null;$mp=$null;$mcap='';$cands=@();$inet=[Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile();if($inet){$cands+=$inet};" +
            "$cands+=[Windows.Networking.Connectivity.NetworkInformation]::GetConnectionProfiles();" +
            "foreach($p in $cands){if(-not $p){continue};try{" +
            "$cap=[string][Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($p);" +
            "$tm=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($p);" +
            "if($tm){if(-not $m){$m=$tm;$mp=$p;$mcap=$cap};if($cap -eq 'Enabled'){$m=$tm;$mp=$p;$mcap=$cap;break}}" +
            "}catch{}};";

        private static bool RunPowerShellCommand(string command, int timeoutMs, out int exitCode, out string stdOut, out string stdErr)
        {
            exitCode = -1;
            stdOut = "";
            stdErr = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = GetPowerShellExePath(),
                    Arguments = "-NoProfile -NonInteractive -WindowStyle Hidden -Command \"" + command + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process p = Process.Start(psi))
                {
                    if (p != null)
                    {
                        StringBuilder outSb = new StringBuilder();
                        StringBuilder errSb = new StringBuilder();
                        p.OutputDataReceived += (s, ev) => { if (ev.Data != null) outSb.AppendLine(ev.Data); };
                        p.ErrorDataReceived += (s, ev) => { if (ev.Data != null) errSb.AppendLine(ev.Data); };
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();

                        if (!p.WaitForExit(timeoutMs))
                        {
                            try { p.Kill(); } catch { }
                            stdOut = outSb.ToString().Trim();
                            stdErr = "Timed out waiting for mobile hotspot command.";
                            return false;
                        }
                        // Ensure async output/error handlers finish flushing
                        p.WaitForExit();
                        stdOut = outSb.ToString().Trim();
                        stdErr = errSb.ToString().Trim();
                        exitCode = p.ExitCode;
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                stdErr = ex.Message;
            }
            return false;
        }

        private const string HotspotStateProbePs =
            "$null=[Windows.Networking.Connectivity.NetworkInformation,Windows.Networking,ContentType=WindowsRuntime];" +
            "$null=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager,Windows.Networking,ContentType=WindowsRuntime];" +
            "$cands=@();$inet=[Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile();if($inet){$cands+=$inet};" +
            "$cands+=[Windows.Networking.Connectivity.NetworkInformation]::GetConnectionProfiles();" +
            "$hasEnabled=$false;$isOn=$false;$isTrans=$false;" +
            "foreach($p in $cands){if(-not $p){continue};try{" +
            "$cap=[string][Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::GetTetheringCapabilityFromConnectionProfile($p);" +
            "$tm=[Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager]::CreateFromConnectionProfile($p);" +
            "if($tm){$st=[string]$tm.TetheringOperationalState;if($st -eq 'On'){$isOn=$true;break};if($st -eq 'InTransition'){$isTrans=$true};if($cap -eq 'Enabled'){$hasEnabled=$true}}" +
            "}catch{}};" +
            "if($isOn){'On'}elseif($isTrans){'InTransition'}elseif($hasEnabled){'Off'}else{'Unsupported'}";

        public static string GetHotspotState()
        {
            int code;
            string outStr, errStr;
            if (RunPowerShellCommand(HotspotStateProbePs, 8000, out code, out outStr, out errStr) && !string.IsNullOrEmpty(outStr))
                return outStr.Trim();
            return "Unknown";
        }

        public static bool IsHotspotOn()
        {
            return GetHotspotState().Equals("On", StringComparison.OrdinalIgnoreCase);
        }

        private const string WinRtAwaitHelperPs =
            "Add-Type -AssemblyName System.Runtime.WindowsRuntime;" +
            "$asTaskGeneric=([System.WindowsRuntimeSystemExtensions].GetMethods()|Where-Object{$_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'})[0];" +
            "function Await-WinRt($op,[type]$resType){$t=$asTaskGeneric.MakeGenericMethod($resType).Invoke($null,@($op));$null=$t.Wait(12000);if($t.IsCompleted -and -not $t.IsFaulted){return $t.Result};return $null};";

        private static bool WaitForHotspotState(bool expectedOn, int maxWaitMs)
        {
            DateTime deadline = DateTime.UtcNow.AddMilliseconds(maxWaitMs);
            while (DateTime.UtcNow < deadline)
            {
                string state = GetHotspotState();
                if (expectedOn && state.Equals("On", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (!expectedOn && state.Equals("Off", StringComparison.OrdinalIgnoreCase))
                    return true;
                Thread.Sleep(400);
            }
            return IsHotspotOn() == expectedOn;
        }

        public static bool ToggleHotspot(out string error)
        {
            error = null;
            string initialState = GetHotspotState();
            if (initialState.Equals("InTransition", StringComparison.OrdinalIgnoreCase))
            {
                DateTime settleEnd = DateTime.UtcNow.AddMilliseconds(3000);
                while (DateTime.UtcNow < settleEnd)
                {
                    Thread.Sleep(400);
                    initialState = GetHotspotState();
                    if (!initialState.Equals("InTransition", StringComparison.OrdinalIgnoreCase))
                        break;
                }
            }

            bool targetOn = !initialState.Equals("On", StringComparison.OrdinalIgnoreCase);
            string actionPs = targetOn
                ? "if($m.TetheringOperationalState -eq 'On'){exit 0};$r=Await-WinRt ($m.StartTetheringAsync()) ([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult])"
                : "if($m.TetheringOperationalState -eq 'Off'){exit 0};$r=Await-WinRt ($m.StopTetheringAsync()) ([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult])";

            for (int attempt = 0; attempt < (targetOn ? 2 : 1); attempt++)
            {
                int code;
                string outStr, errStr;
                string cmd = TetheringProfileResolvePs + WinRtAwaitHelperPs +
                    "if(-not $m){exit 2};" +
                    actionPs + ";" +
                    "if(-not $r){exit 1};" +
                    "if($r.Status -ne 'Success' -and $r.Status -ne 'OperationInProgress'){exit 1}";
                if (!RunPowerShellCommand(cmd, 15000, out code, out outStr, out errStr))
                {
                    error = errStr;
                    return false;
                }
                if (code == 2)
                {
                    error = "Connect to a network first to share a mobile hotspot.";
                    return false;
                }
                if (code != 0)
                {
                    error = string.IsNullOrWhiteSpace(errStr) ? "Could not toggle mobile hotspot." : errStr;
                    return false;
                }

                if (WaitForHotspotState(targetOn, 5000))
                    return true;
            }

            error = targetOn ? "Mobile hotspot did not turn on." : "Mobile hotspot did not turn off.";
            return false;
        }

        public static void OpenWindowsSettings(string uri)
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
                return;
            }
            catch { }

            const string SettingsAumid = "windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
            IApplicationActivationManager mgr = null;
            IntPtr item = IntPtr.Zero;
            IntPtr arr = IntPtr.Zero;
            try
            {
                mgr = (IApplicationActivationManager)new ApplicationActivationManager();
                Guid gItem = new Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                Guid gArr = new Guid("b63ea76d-1f85-456f-a19c-48159efa858b");
                uint pid;
                if (SHCreateItemFromParsingName(uri, IntPtr.Zero, ref gItem, out item) == 0 && item != IntPtr.Zero &&
                    SHCreateShellItemArrayFromShellItem(item, ref gArr, out arr) == 0 && arr != IntPtr.Zero &&
                    mgr.ActivateForProtocol(SettingsAumid, arr, out pid) == 0)
                {
                    return;
                }
                if (mgr.ActivateApplication(SettingsAumid, uri, 0, out pid) == 0)
                    return;
            }
            catch { }
            finally
            {
                if (arr != IntPtr.Zero) Marshal.Release(arr);
                if (item != IntPtr.Zero) Marshal.Release(item);
                if (mgr != null) try { Marshal.ReleaseComObject(mgr); } catch { }
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "control.exe"),
                    Arguments = "/name Microsoft.NetworkAndSharingCenter",
                    UseShellExecute = false
                });
            }
            catch { }
        }

        private static bool HasActiveGatewayInterface()
        {
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                foreach (NetworkInterface nic in nics)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    IPInterfaceProperties props = nic.GetIPProperties();
                    if (props != null && props.GatewayAddresses != null && props.GatewayAddresses.Count > 0)
                        return true;
                }
            }
            catch { }
            return false;
        }

        public static ConnectedEthernetDetails GetConnectedEthernet()
        {
            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                ConnectedEthernetDetails fallback = null;
                foreach (NetworkInterface nic in nics)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType != NetworkInterfaceType.Ethernet &&
                        nic.NetworkInterfaceType != NetworkInterfaceType.GigabitEthernet &&
                        nic.NetworkInterfaceType != NetworkInterfaceType.FastEthernetT &&
                        nic.NetworkInterfaceType != NetworkInterfaceType.FastEthernetFx)
                        continue;

                    string desc = (nic.Description ?? "").ToLowerInvariant();
                    string name = (nic.Name ?? "").ToLowerInvariant();
                    if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("virtualbox") ||
                        desc.Contains("hyper-v") || desc.Contains("loopback") || desc.Contains("bluetooth") ||
                        desc.Contains("wan miniport") || desc.Contains("tap-") || name.Contains("vethernet"))
                        continue;

                    IPInterfaceProperties props = nic.GetIPProperties();
                    if (props == null) continue;

                    string ipv4 = "";
                    foreach (UnicastIPAddressInformation ua in props.UnicastAddresses)
                    {
                        if (ua.Address != null && ua.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !System.Net.IPAddress.IsLoopback(ua.Address))
                        {
                            string ipStr = ua.Address.ToString();
                            if (!ipStr.StartsWith("169.254."))
                            {
                                ipv4 = ipStr;
                                break;
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(ipv4)) continue;

                    string gw = "";
                    foreach (GatewayIPAddressInformation ga in props.GatewayAddresses)
                    {
                        if (ga.Address != null && ga.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            gw = ga.Address.ToString();
                            break;
                        }
                    }

                    string dns = "";
                    foreach (System.Net.IPAddress da in props.DnsAddresses)
                    {
                        if (da != null && da.AddressFamily == AddressFamily.InterNetwork)
                        {
                            dns = da.ToString();
                            break;
                        }
                    }

                    ConnectedEthernetDetails info = new ConnectedEthernetDetails
                    {
                        Name = string.IsNullOrEmpty(nic.Name) ? "Ethernet" : nic.Name,
                        Description = nic.Description ?? "Ethernet Adapter",
                        SpeedMbps = nic.Speed > 0 ? (nic.Speed / 1000000) : 0,
                        IPv4 = ipv4,
                        Gateway = string.IsNullOrEmpty(gw) ? "-" : gw,
                        Dns = string.IsNullOrEmpty(dns) ? "-" : dns
                    };

                    if (!string.IsNullOrEmpty(gw)) return info;
                    if (fallback == null) fallback = info;
                }
                return fallback;
            }
            catch { }
            return null;
        }

        private static int TryEnableHotspotOnce(out string statusMsg)
        {
            statusMsg = "";
            int code;
            string outStr, errStr;
            string cmd = TetheringProfileResolvePs + WinRtAwaitHelperPs +
                "if(-not $m){Write-Output 'NO_PROFILE';exit 2};" +
                "if($mcap -ne 'Enabled'){Write-Output ('UNSUPPORTED:' + $mcap);exit 3};" +
                "if($m.TetheringOperationalState -eq 'On'){Write-Output 'ALREADY_ON';exit 0};" +
                "$r=Await-WinRt ($m.StartTetheringAsync()) ([Windows.Networking.NetworkOperators.NetworkOperatorTetheringOperationResult]);" +
                "if(-not $r){Write-Output 'TIMEOUT';exit 1};" +
                "if($r.Status -eq 'Success' -or $r.Status -eq 'OperationInProgress'){Write-Output ('STARTED:' + $r.Status);exit 0};" +
                "Write-Output ('FAIL:' + $r.Status + ':' + $r.AdditionalErrorMessage);exit 1";
            if (RunPowerShellCommand(cmd, 15000, out code, out outStr, out errStr))
            {
                statusMsg = string.IsNullOrEmpty(outStr) ? errStr : outStr;
                return code;
            }
            statusMsg = errStr;
            return 1;
        }

        private static void LogBootHotspot(string msg)
        {
            try
            {
                string logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "hotspot_boot.log");
                FileInfo fi = new FileInfo(logPath);
                if (fi.Exists && fi.Length > 256 * 1024)
                    File.WriteAllText(logPath, "");
                File.AppendAllText(logPath, string.Format("[{0:yyyy-MM-dd HH:mm:ss}] {1}{2}", DateTime.Now, msg, Environment.NewLine));
            }
            catch { }
        }

        public static void EnsureHotspotOnAtBoot()
        {
            LogBootHotspot("Boot hotspot watcher started.");
            DateTime startUtc = DateTime.UtcNow;
            DateTime deadline = startUtc.AddSeconds(120);
            while (DateTime.UtcNow < deadline)
            {
                if (HasActiveGatewayInterface() || (DateTime.UtcNow - startUtc).TotalSeconds >= 10)
                {
                    string status;
                    int code = TryEnableHotspotOnce(out status);
                    if (code == 0)
                    {
                        // Verify hotspot actually settles and stays On (not stuck Off or dropping after driver init)
                        Thread.Sleep(1500);
                        if (WaitForHotspotState(true, 4500))
                        {
                            LogBootHotspot("Hotspot verified active: " + status);
                            return;
                        }
                        LogBootHotspot("Verification saw hotspot still Off after '" + status + "'; retrying...");
                    }
                    else if (code == 3)
                    {
                        LogBootHotspot("Host lacks Mobile Hotspot capability (" + status + "). Skipping.");
                        return;
                    }
                    else
                    {
                        LogBootHotspot("Retry pending: " + status);
                    }
                }
                Thread.Sleep(3000);
            }
            LogBootHotspot("Timed out after 120s waiting to enable mobile hotspot.");
        }
    }

    internal static class WifiIconDrawer
    {
        public static void DrawWifiSignal(Graphics g, Rectangle bounds, int signalQuality, bool isSecured, Color activeColor, Color inactiveColor)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int bars = 0;
            if (signalQuality >= 75) bars = 4;
            else if (signalQuality >= 50) bars = 3;
            else if (signalQuality >= 25) bars = 2;
            else if (signalQuality > 0) bars = 1;

            float cx = bounds.Left + bounds.Width * 0.52f;
            float cy = bounds.Bottom - bounds.Height * 0.20f;

            // Dot
            float dotR = Math.Max(1.6f, bounds.Width * 0.055f);
            using (Brush b = new SolidBrush(bars >= 1 ? activeColor : inactiveColor))
            {
                g.FillEllipse(b, cx - dotR, cy - dotR, dotR * 2f, dotR * 2f);
            }

            // 3 concentric arcs
            float[] radii = { bounds.Width * 0.19f, bounds.Width * 0.31f, bounds.Width * 0.43f };
            float stroke = Math.Max(1.8f, bounds.Width * 0.06f);
            for (int i = 0; i < 3; i++)
            {
                float r = radii[i];
                Color c = (bars >= i + 2) ? activeColor : inactiveColor;
                using (Pen p = new Pen(c, stroke))
                {
                    p.StartCap = LineCap.Round;
                    p.EndCap = LineCap.Round;
                    g.DrawArc(p, cx - r, cy - r, r * 2f, r * 2f, 225f, 90f);
                }
            }

            if (isSecured)
            {
                float lx = bounds.Left + 2f;
                float ly = bounds.Top + 3f;
                float lw = Math.Max(7f, bounds.Width * 0.24f);
                float lh = Math.Max(5.5f, bounds.Height * 0.19f);
                using (Pen shackle = new Pen(activeColor, 1.3f))
                {
                    g.DrawArc(shackle, lx + lw * 0.18f, ly, lw * 0.64f, lh * 0.9f, 180f, 180f);
                }
                using (Brush body = new SolidBrush(activeColor))
                {
                    g.FillRectangle(body, lx, ly + lh * 0.45f, lw, lh);
                }
            }
        }

        public static void DrawAirplane(Graphics g, Rectangle bounds, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = bounds.Left + bounds.Width / 2f;
            float cy = bounds.Top + bounds.Height / 2f;
            float s = Math.Min(bounds.Width, bounds.Height) * 0.42f;

            PointF[] plane = new PointF[]
            {
                new PointF(cx - s, cy - s * 0.15f),
                new PointF(cx - s * 0.2f, cy - s * 0.15f),
                new PointF(cx - s * 0.4f, cy - s * 0.9f),
                new PointF(cx - s * 0.1f, cy - s * 0.9f),
                new PointF(cx + s * 0.35f, cy - s * 0.15f),
                new PointF(cx + s * 0.9f, cy - s * 0.15f),
                new PointF(cx + s, cy),
                new PointF(cx + s * 0.9f, cy + s * 0.15f),
                new PointF(cx + s * 0.35f, cy + s * 0.15f),
                new PointF(cx - s * 0.1f, cy + s * 0.9f),
                new PointF(cx - s * 0.4f, cy + s * 0.9f),
                new PointF(cx - s * 0.2f, cy + s * 0.15f),
                new PointF(cx - s * 0.75f, cy + s * 0.15f),
                new PointF(cx - s * 0.9f, cy + s * 0.4f),
                new PointF(cx - s, cy + s * 0.4f),
                new PointF(cx - s * 0.85f, cy)
            };
            using (Pen p = new Pen(color, 1.3f))
            {
                p.LineJoin = LineJoin.Round;
                g.DrawPolygon(p, plane);
            }
        }

        public static void DrawHotspot(Graphics g, Rectangle bounds, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float cx = bounds.Left + bounds.Width / 2f;
            float cy = bounds.Top + bounds.Height * 0.44f;
            float s = Math.Min(bounds.Width, bounds.Height) * 0.40f;

            using (Pen p = new Pen(color, 1.5f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                g.DrawLine(p, cx, cy, cx, cy + s * 0.95f);
                g.DrawArc(p, cx - s * 0.45f, cy - s * 0.45f, s * 0.9f, s * 0.9f, 135f, 270f);
                g.DrawArc(p, cx - s * 0.85f, cy - s * 0.85f, s * 1.7f, s * 1.7f, 145f, 250f);
            }
            using (Brush b = new SolidBrush(color))
            {
                g.FillEllipse(b, cx - 2f, cy - 2f, 4f, 4f);
            }
        }

        public static void DrawEthernet(Graphics g, Rectangle bounds, Color color)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float x = bounds.Left + bounds.Width * 0.16f;
            float y = bounds.Top + bounds.Height * 0.18f;
            float w = bounds.Width * 0.68f;
            float h = bounds.Height * 0.44f;

            using (Pen p = new Pen(color, 1.8f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                // Monitor outline
                g.DrawRectangle(p, x, y, w, h);
                // Stand
                float cx = bounds.Left + bounds.Width * 0.50f;
                g.DrawLine(p, cx, y + h, cx, y + h + bounds.Height * 0.14f);
                g.DrawLine(p, cx - w * 0.28f, y + h + bounds.Height * 0.14f, cx + w * 0.28f, y + h + bounds.Height * 0.14f);
                // Network cable connector on right side
                float px = x + w * 0.72f;
                g.DrawLine(p, px, y + h, px, y + h + bounds.Height * 0.18f);
                g.DrawRectangle(p, px - 3f, y + h + bounds.Height * 0.18f, 6f, 4f);
            }
        }
    }

    internal sealed class BufferedPanel : Panel
    {
        public BufferedPanel()
        {
            this.DoubleBuffered = true;
            this.SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        }
    }

    internal sealed class FlyoutForm : Form
    {
        private static readonly Color BgDark = Color.FromArgb(31, 31, 31);
        private static readonly Color BorderColor = Color.FromArgb(62, 62, 62);
        private static readonly Color CardBlue = Color.FromArgb(0, 90, 158);
        private static readonly Color TileBlue = Color.FromArgb(0, 120, 215);
        private static readonly Color TileGray = Color.FromArgb(56, 56, 56);
        private static readonly Color RowHover = Color.FromArgb(52, 52, 52);
        private static readonly Color RowExpanded = Color.FromArgb(43, 43, 43);
        private static readonly Color TextPrimary = Color.White;
        private static readonly Color TextMuted = Color.FromArgb(182, 182, 182);
        private static readonly Color FocusRingColor = Color.FromArgb(135, 206, 255);

        private sealed class NavNode
        {
            public string Id;
            public Control VisualControl;
            public Control ScrollTarget;
            public bool DrawsOwnFocus;
            public Action Activate;
        }

        private Guid _ifaceGuid = Guid.Empty;
        private string _ifaceDesc = "Wi-Fi";
        private bool _radioOn = true;
        private bool _airplaneOn = false;
        private bool _hotspotOn = false;
        private ConnectedWifiDetails _connected;
        private ConnectedEthernetDetails _ethernet;
        private List<WifiNetworkEntry> _networks = new List<WifiNetworkEntry>();

        private string _expandedSsid = null;
        private bool _showProperties = false;
        private bool _isConnecting = false;
        private string _statusMessage = "";
        private string _errorMessage = "";
        private bool _suppressAutoClose = false;
        private DateTime _openedAtUtc = DateTime.UtcNow;

        private BufferedPanel _topBar;
        private Label _topStatusLabel;
        private Button _refreshBtn;
        private Button _closeBtn;

        private BufferedPanel _connectedContainer;
        private BufferedPanel _listPanel;
        private BufferedPanel _footerPanel;

        private BufferedPanel _tileWifi;
        private BufferedPanel _tileAirplane;
        private BufferedPanel _tileHotspot;
        private Label _footerStatusLabel;

        private TextBox _activePasswordBox;
        private CheckBox _activeAutoConnect;

        private LinkLabel _settingsLink;

        private readonly List<List<NavNode>> _navRows = new List<List<NavNode>>();
        private readonly Dictionary<string, NavNode> _navMap = new Dictionary<string, NavNode>(StringComparer.Ordinal);
        private readonly List<List<NavNode>> _networkNavRows = new List<List<NavNode>>();
        private readonly List<List<NavNode>> _connectedNavRows = new List<List<NavNode>>();
        private string _focusId = null;
        private bool _keyboardNavActive = false;

        private System.Windows.Forms.Timer _pollTimer;
        private Point _dragStart;
        private bool _dragging = false;
        private WheelMessageFilter _wheelFilter;

        private sealed class WheelMessageFilter : IMessageFilter
        {
            private readonly FlyoutForm _form;
            public WheelMessageFilter(FlyoutForm form) { _form = form; }
            public bool PreFilterMessage(ref Message m)
            {
                if (m.Msg == 0x020A && _form != null && !_form.IsDisposed && _form.Visible)
                {
                    return _form.HandleGlobalMouseWheel(m.WParam);
                }
                return false;
            }
        }

        internal bool HandleGlobalMouseWheel(IntPtr wParam)
        {
            if (_listPanel == null || !_listPanel.Visible) return false;
            Point pt = _listPanel.PointToClient(Cursor.Position);
            if (!_listPanel.ClientRectangle.Contains(pt)) return false;

            int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
            if (delta == 0) return false;

            int step = -(int)Math.Round(delta * 48.0 / 120.0);
            if (step == 0) step = delta > 0 ? -24 : 24;

            int curY = -_listPanel.AutoScrollPosition.Y;
            int maxY = Math.Max(0, _listPanel.DisplayRectangle.Height - _listPanel.ClientSize.Height);
            int nextY = Math.Max(0, Math.Min(maxY, curY + step));
            if (nextY != curY)
            {
                _listPanel.AutoScrollPosition = new Point(0, nextY);
            }
            return true;
        }

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public FlyoutForm()
        {
            this.Text = "Wi-Fi Quick Connect";
            this.FormBorderStyle = FormBorderStyle.None;
            this.StartPosition = FormStartPosition.Manual;
            this.TopMost = true;
            this.ShowInTaskbar = false;
            this.BackColor = BgDark;
            this.ForeColor = TextPrimary;
            this.Font = new Font("Segoe UI", 9.5f);
            this.KeyPreview = true;
            this.DoubleBuffered = true;

            Screen scr = Screen.FromPoint(Cursor.Position);
            Rectangle area = scr.WorkingArea;
            if (area.Width <= 0 || area.Height <= 0) area = scr.Bounds;

            int width = 372;
            int height = Math.Min(610, Math.Max(420, area.Height - 28));
            this.Size = new Size(width, height);
            this.Location = new Point(Math.Max(area.Left + 8, area.Right - width - 12),
                                      Math.Max(area.Top + 8, area.Bottom - height - 12));

            BuildLayout();
            this.Deactivate += FlyoutForm_Deactivate;
            this.Paint += FlyoutForm_Paint;

            _pollTimer = new System.Windows.Forms.Timer();
            _pollTimer.Interval = 3500;
            _pollTimer.Tick += delegate { RefreshWifiState(false); };
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _openedAtUtc = DateTime.UtcNow;
            if (_wheelFilter == null)
            {
                _wheelFilter = new WheelMessageFilter(this);
                Application.AddMessageFilter(_wheelFilter);
            }
            try { SetForegroundWindow(this.Handle); } catch { }
            this.Activate();
            RefreshWifiState(true);
            CheckHotspotAsync();
            _pollTimer.Start();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (_wheelFilter != null)
            {
                try { Application.RemoveMessageFilter(_wheelFilter); } catch { }
                _wheelFilter = null;
            }
            if (_pollTimer != null)
            {
                _pollTimer.Stop();
                _pollTimer.Dispose();
            }
            base.OnFormClosing(e);
        }

        private void FlyoutForm_Paint(object sender, PaintEventArgs e)
        {
            using (Pen p = new Pen(BorderColor, 1))
            {
                e.Graphics.DrawRectangle(p, 0, 0, this.ClientSize.Width - 1, this.ClientSize.Height - 1);
            }
        }

        private void FlyoutForm_Deactivate(object sender, EventArgs e)
        {
            if (_suppressAutoClose) return;
            if ((DateTime.UtcNow - _openedAtUtc).TotalMilliseconds < 450) return;
            this.Close();
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            bool shift = (keyData & Keys.Shift) != 0;

            if (key == Keys.Escape)
            {
                if (!string.IsNullOrEmpty(_expandedSsid))
                {
                    string prevSsid = _expandedSsid;
                    _expandedSsid = null;
                    _errorMessage = "";
                    _statusMessage = "";
                    RenderNetworkList();
                    SetFocusId("net:" + prevSsid, _keyboardNavActive);
                }
                else if (_showProperties)
                {
                    _showProperties = false;
                    RenderConnectedCard();
                    SetFocusId("conn:props", _keyboardNavActive);
                }
                else
                {
                    this.Close();
                }
                return true;
            }

            if (key == Keys.F5)
            {
                RefreshWifiState(true);
                return true;
            }

            bool typingPassword = (_activePasswordBox != null && _activePasswordBox.Focused);
            if (typingPassword)
            {
                if (key == Keys.Enter)
                {
                    ActivateCurrentFocus();
                    return true;
                }
                if (key == Keys.Up || key == Keys.Down)
                {
                    this.ActiveControl = null;
                    MoveFocusVertical(key == Keys.Down ? 1 : -1);
                    return true;
                }
                if (key == Keys.Right &&
                    _activePasswordBox.SelectionStart >= _activePasswordBox.TextLength &&
                    _activePasswordBox.SelectionLength == 0)
                {
                    this.ActiveControl = null;
                    MoveFocusHorizontal(1);
                    return true;
                }
                if (key == Keys.Tab)
                {
                    this.ActiveControl = null;
                    MoveFocusLinear(shift ? -1 : 1);
                    return true;
                }
                return base.ProcessCmdKey(ref msg, keyData);
            }

            if (key == Keys.Up)
            {
                MoveFocusVertical(-1);
                return true;
            }
            if (key == Keys.Down)
            {
                MoveFocusVertical(1);
                return true;
            }
            if (key == Keys.Left)
            {
                MoveFocusHorizontal(-1);
                return true;
            }
            if (key == Keys.Right)
            {
                MoveFocusHorizontal(1);
                return true;
            }
            if (key == Keys.Tab)
            {
                MoveFocusLinear(shift ? -1 : 1);
                return true;
            }
            if (key == Keys.Enter || key == Keys.Space)
            {
                ActivateCurrentFocus();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void RebuildNavOrder()
        {
            _navRows.Clear();
            _navMap.Clear();

            // 1. Top bar
            List<NavNode> topRow = new List<NavNode>();
            topRow.Add(new NavNode
            {
                Id = "top:refresh",
                VisualControl = _refreshBtn,
                Activate = delegate { RefreshWifiState(true); }
            });
            topRow.Add(new NavNode
            {
                Id = "top:close",
                VisualControl = _closeBtn,
                Activate = delegate { this.Close(); }
            });
            _navRows.Add(topRow);

            // 2. Connected card
            foreach (List<NavNode> r in _connectedNavRows)
                _navRows.Add(r);

            // 3. Network list (or radio-off button)
            foreach (List<NavNode> r in _networkNavRows)
                _navRows.Add(r);

            // 4. Footer settings link
            if (_settingsLink != null)
            {
                List<NavNode> linkRow = new List<NavNode>();
                linkRow.Add(new NavNode
                {
                    Id = "footer:settings",
                    VisualControl = _settingsLink,
                    Activate = delegate { OpenSettingsAndWait("ms-settings:network-wifi"); }
                });
                _navRows.Add(linkRow);
            }

            // 5. Bottom quick tiles
            List<NavNode> tilesRow = new List<NavNode>();
            tilesRow.Add(new NavNode
            {
                Id = "tile:wifi",
                VisualControl = _tileWifi,
                DrawsOwnFocus = true,
                Activate = delegate { TileWifi_Click(this, EventArgs.Empty); }
            });
            tilesRow.Add(new NavNode
            {
                Id = "tile:airplane",
                VisualControl = _tileAirplane,
                DrawsOwnFocus = true,
                Activate = delegate { TileAirplane_Click(this, EventArgs.Empty); }
            });
            tilesRow.Add(new NavNode
            {
                Id = "tile:hotspot",
                VisualControl = _tileHotspot,
                DrawsOwnFocus = true,
                Activate = delegate { TileHotspot_Click(this, EventArgs.Empty); }
            });
            _navRows.Add(tilesRow);

            foreach (List<NavNode> row in _navRows)
            {
                foreach (NavNode node in row)
                {
                    _navMap[node.Id] = node;
                }
            }

            if (string.IsNullOrEmpty(_focusId) || !_navMap.ContainsKey(_focusId))
            {
                _focusId = PickDefaultFocusId();
            }
        }

        private string PickDefaultFocusId()
        {
            foreach (List<NavNode> row in _networkNavRows)
            {
                if (row.Count > 0) return row[0].Id;
            }
            if (_connectedNavRows.Count > 0 && _connectedNavRows[0].Count > 0)
                return _connectedNavRows[0][0].Id;
            return "tile:wifi";
        }

        private bool FindFocusCoords(out int rowIdx, out int colIdx)
        {
            for (int r = 0; r < _navRows.Count; r++)
            {
                for (int c = 0; c < _navRows[r].Count; c++)
                {
                    if (string.Equals(_navRows[r][c].Id, _focusId, StringComparison.Ordinal))
                    {
                        rowIdx = r;
                        colIdx = c;
                        return true;
                    }
                }
            }
            rowIdx = -1;
            colIdx = -1;
            return false;
        }

        private void MoveFocusVertical(int delta)
        {
            if (_navRows.Count == 0) return;

            if (!_keyboardNavActive)
            {
                string initial = PickDefaultFocusId();
                SetFocusId(initial, true);
                return;
            }

            int r, c;
            if (!FindFocusCoords(out r, out c))
            {
                SetFocusId(PickDefaultFocusId(), true);
                return;
            }

            int nextR = (r + delta + _navRows.Count) % _navRows.Count;
            int nextC = Math.Min(c, _navRows[nextR].Count - 1);
            SetFocusId(_navRows[nextR][nextC].Id, true);
        }

        private void MoveFocusHorizontal(int delta)
        {
            if (_navRows.Count == 0) return;

            if (!_keyboardNavActive)
            {
                SetFocusId(PickDefaultFocusId(), true);
                return;
            }

            int r, c;
            if (!FindFocusCoords(out r, out c))
            {
                SetFocusId(PickDefaultFocusId(), true);
                return;
            }

            List<NavNode> row = _navRows[r];
            if (row.Count > 1)
            {
                int nextC = (c + delta + row.Count) % row.Count;
                SetFocusId(row[nextC].Id, true);
            }
            else
            {
                // Single-column row: Left/Right nudges cleanly to prev/next row
                MoveFocusVertical(delta);
            }
        }

        private void MoveFocusLinear(int delta)
        {
            List<NavNode> flat = new List<NavNode>();
            foreach (List<NavNode> row in _navRows)
                flat.AddRange(row);
            if (flat.Count == 0) return;

            if (!_keyboardNavActive)
            {
                SetFocusId(PickDefaultFocusId(), true);
                return;
            }

            int idx = -1;
            for (int i = 0; i < flat.Count; i++)
            {
                if (string.Equals(flat[i].Id, _focusId, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0) idx = 0;
            else idx = (idx + delta + flat.Count) % flat.Count;

            SetFocusId(flat[idx].Id, true);
        }

        private void ActivateCurrentFocus()
        {
            if (!_keyboardNavActive)
            {
                SetFocusId(PickDefaultFocusId(), true);
                return;
            }
            NavNode node;
            if (!string.IsNullOrEmpty(_focusId) && _navMap.TryGetValue(_focusId, out node) && node.Activate != null)
            {
                node.Activate();
            }
        }

        private void SetFocusId(string newId, bool fromKeyboard)
        {
            string oldId = _focusId;
            bool wasActive = _keyboardNavActive;
            if (fromKeyboard) _keyboardNavActive = true;
            _focusId = newId;

            if (!string.IsNullOrEmpty(oldId) && _navMap.ContainsKey(oldId))
            {
                InvalidateNavNode(_navMap[oldId]);
            }
            if (!string.IsNullOrEmpty(newId) && _navMap.ContainsKey(newId))
            {
                NavNode nextNode = _navMap[newId];
                InvalidateNavNode(nextNode);

                if (fromKeyboard)
                {
                    EnsureControlVisibleInList(nextNode.ScrollTarget ?? nextNode.VisualControl);
                    if (string.Equals(newId, "exp:pwd", StringComparison.Ordinal) && _activePasswordBox != null && !_activePasswordBox.IsDisposed)
                    {
                        _activePasswordBox.Focus();
                        _activePasswordBox.SelectionStart = _activePasswordBox.TextLength;
                    }
                    else if (_activePasswordBox != null && _activePasswordBox.Focused)
                    {
                        this.ActiveControl = null;
                    }
                }
            }
            else if (fromKeyboard && !wasActive)
            {
                this.Invalidate(true);
            }
        }

        private static void InvalidateNavNode(NavNode node)
        {
            if (node == null || node.VisualControl == null || node.VisualControl.IsDisposed) return;
            node.VisualControl.Invalidate();
            if (!node.DrawsOwnFocus && node.VisualControl.Parent != null && !node.VisualControl.Parent.IsDisposed)
            {
                Rectangle r = node.VisualControl.Bounds;
                r.Inflate(4, 4);
                node.VisualControl.Parent.Invalidate(r);
            }
        }

        private void EnsureControlVisibleInList(Control target)
        {
            if (target == null || !_listPanel.AutoScroll) return;
            int top = 0;
            Control cur = target;
            while (cur != null && cur != _listPanel)
            {
                top += cur.Top;
                cur = cur.Parent;
            }
            if (cur != _listPanel) return;

            int curScroll = -_listPanel.AutoScrollPosition.Y;
            int absTop = top + curScroll;
            int absBottom = absTop + target.Height;
            int viewH = _listPanel.ClientSize.Height;

            int newScroll = curScroll;
            if (absTop - 4 < curScroll)
                newScroll = Math.Max(0, absTop - 4);
            else if (absBottom + 6 > curScroll + viewH)
                newScroll = Math.Max(0, absBottom + 6 - viewH);

            if (newScroll != curScroll)
                _listPanel.AutoScrollPosition = new Point(0, newScroll);
        }

        private void PaintChildFocusRing(Control container, Graphics g)
        {
            if (!_keyboardNavActive || string.IsNullOrEmpty(_focusId)) return;
            NavNode node;
            if (!_navMap.TryGetValue(_focusId, out node)) return;
            if (node.DrawsOwnFocus || node.VisualControl == null || node.VisualControl.Parent != container) return;

            Rectangle r = node.VisualControl.Bounds;
            r.Inflate(2, 2);
            using (Pen p = new Pen(FocusRingColor, 2f))
            {
                g.DrawRectangle(p, r.X, r.Y, r.Width - 1, r.Height - 1);
            }
        }

        private void BuildLayout()
        {
            // Slim top bar (drag + scan + close)
            _topBar = new BufferedPanel();
            _topBar.Bounds = new Rectangle(1, 1, this.ClientSize.Width - 2, 28);
            _topBar.BackColor = BgDark;
            _topBar.MouseDown += Drag_MouseDown;
            _topBar.MouseMove += Drag_MouseMove;
            _topBar.MouseUp += Drag_MouseUp;
            _topBar.Paint += delegate(object s, PaintEventArgs pe) { PaintChildFocusRing(_topBar, pe.Graphics); };

            _topStatusLabel = new Label();
            _topStatusLabel.Text = "Wi-Fi";
            _topStatusLabel.ForeColor = TextMuted;
            _topStatusLabel.Font = new Font("Segoe UI", 8.5f);
            _topStatusLabel.Location = new Point(12, 6);
            _topStatusLabel.Size = new Size(260, 18);
            _topStatusLabel.MouseDown += Drag_MouseDown;
            _topStatusLabel.MouseMove += Drag_MouseMove;
            _topStatusLabel.MouseUp += Drag_MouseUp;
            _topBar.Controls.Add(_topStatusLabel);

            _refreshBtn = CreateTopIconButton("\u21BB", this.ClientSize.Width - 62);
            _refreshBtn.Click += delegate { RefreshWifiState(true); };
            _topBar.Controls.Add(_refreshBtn);

            _closeBtn = CreateTopIconButton("\u2715", this.ClientSize.Width - 32);
            _closeBtn.Click += delegate { this.Close(); };
            _topBar.Controls.Add(_closeBtn);

            this.Controls.Add(_topBar);

            // Connected card container (auto-sized height)
            _connectedContainer = new BufferedPanel();
            _connectedContainer.Location = new Point(1, 29);
            _connectedContainer.Size = new Size(this.ClientSize.Width - 2, 0);
            _connectedContainer.BackColor = CardBlue;
            _connectedContainer.Paint += delegate(object s, PaintEventArgs pe) { PaintChildFocusRing(_connectedContainer, pe.Graphics); };
            this.Controls.Add(_connectedContainer);

            // Footer panel (pinned bottom)
            _footerPanel = new BufferedPanel();
            int footerH = 158;
            _footerPanel.Bounds = new Rectangle(1, this.ClientSize.Height - footerH - 1, this.ClientSize.Width - 2, footerH);
            _footerPanel.BackColor = BgDark;
            _footerPanel.Paint += delegate(object s, PaintEventArgs pe) { PaintChildFocusRing(_footerPanel, pe.Graphics); };
            BuildFooter();
            this.Controls.Add(_footerPanel);

            // Scrollable list panel (middle)
            _listPanel = new BufferedPanel();
            _listPanel.BackColor = BgDark;
            _listPanel.AutoScroll = true;
            _listPanel.HorizontalScroll.Enabled = false;
            _listPanel.HorizontalScroll.Visible = false;
            this.Controls.Add(_listPanel);

            UpdatePanelBounds();
        }

        private Button CreateTopIconButton(string text, int x)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Bounds = new Rectangle(x, 2, 28, 24);
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 0;
            btn.FlatAppearance.MouseOverBackColor = RowHover;
            btn.BackColor = BgDark;
            btn.ForeColor = TextMuted;
            btn.Font = new Font("Segoe UI", 10f);
            btn.TabStop = false;
            return btn;
        }

        private void BuildFooter()
        {
            _footerPanel.Controls.Clear();

            LinkLabel settingsLink = new LinkLabel();
            settingsLink.Text = "Network & Internet settings";
            settingsLink.LinkColor = TextPrimary;
            settingsLink.ActiveLinkColor = Color.FromArgb(130, 195, 255);
            settingsLink.VisitedLinkColor = TextPrimary;
            settingsLink.LinkBehavior = LinkBehavior.HoverUnderline;
            settingsLink.Font = new Font("Segoe UI", 10.5f);
            settingsLink.Location = new Point(14, 8);
            settingsLink.AutoSize = true;
            settingsLink.TabStop = false;
            settingsLink.Click += delegate
            {
                OpenSettingsAndWait("ms-settings:network-wifi");
            };
            _settingsLink = settingsLink;
            _footerPanel.Controls.Add(settingsLink);

            Label settingsSub = new Label();
            settingsSub.Text = "Change settings, such as making a connection metered.";
            settingsSub.ForeColor = TextMuted;
            settingsSub.Font = new Font("Segoe UI", 8.5f);
            settingsSub.Location = new Point(14, 31);
            settingsSub.Size = new Size(_footerPanel.Width - 28, 18);
            _footerPanel.Controls.Add(settingsSub);

            _footerStatusLabel = new Label();
            _footerStatusLabel.Text = "";
            _footerStatusLabel.ForeColor = TextMuted;
            _footerStatusLabel.Font = new Font("Segoe UI", 8.2f);
            _footerStatusLabel.Location = new Point(14, 51);
            _footerStatusLabel.Size = new Size(_footerPanel.Width - 28, 16);
            _footerPanel.Controls.Add(_footerStatusLabel);

            int tileTop = 72;
            int tileW = 114;
            int tileH = 74;
            int gap = 4;

            _tileWifi = CreateQuickTile(10, tileTop, tileW, tileH, "Wi-Fi", "wifi");
            _tileWifi.Click += TileWifi_Click;
            _footerPanel.Controls.Add(_tileWifi);

            _tileAirplane = CreateQuickTile(10 + tileW + gap, tileTop, tileW, tileH, "Airplane mode", "airplane");
            _tileAirplane.Click += TileAirplane_Click;
            _footerPanel.Controls.Add(_tileAirplane);

            _tileHotspot = CreateQuickTile(10 + (tileW + gap) * 2, tileTop, tileW, tileH, "Mobile\nhotspot", "hotspot");
            _tileHotspot.Click += TileHotspot_Click;
            _footerPanel.Controls.Add(_tileHotspot);
        }

        private BufferedPanel CreateQuickTile(int x, int y, int w, int h, string caption, string iconKind)
        {
            BufferedPanel tile = new BufferedPanel();
            tile.Bounds = new Rectangle(x, y, w, h);
            tile.BackColor = TileGray;
            tile.Tag = iconKind;
            tile.Cursor = Cursors.Hand;

            bool hovered = false;
            tile.MouseEnter += delegate { hovered = true; tile.Invalidate(); };
            tile.MouseLeave += delegate { hovered = false; tile.Invalidate(); };

            tile.Paint += delegate(object s, PaintEventArgs pe)
            {
                bool active = false;
                if (iconKind == "wifi") active = _radioOn;
                else if (iconKind == "airplane") active = _airplaneOn;
                else if (iconKind == "hotspot") active = _hotspotOn;

                Color bg = active ? TileBlue : TileGray;
                if (hovered)
                {
                    bg = active ? Color.FromArgb(26, 136, 224) : Color.FromArgb(74, 74, 74);
                }
                using (Brush b = new SolidBrush(bg))
                    pe.Graphics.FillRectangle(b, tile.ClientRectangle);

                Rectangle iconRect = new Rectangle(8, 8, 22, 22);
                if (iconKind == "wifi")
                    WifiIconDrawer.DrawWifiSignal(pe.Graphics, iconRect, 100, false, Color.White, Color.FromArgb(140, 255, 255, 255));
                else if (iconKind == "airplane")
                    WifiIconDrawer.DrawAirplane(pe.Graphics, iconRect, Color.White);
                else
                    WifiIconDrawer.DrawHotspot(pe.Graphics, iconRect, Color.White);

                Rectangle textRect = new Rectangle(7, 36, tile.Width - 12, tile.Height - 40);
                TextRenderer.DrawText(pe.Graphics, caption, new Font("Segoe UI", 8.5f), textRect, Color.White,
                    TextFormatFlags.Left | TextFormatFlags.Bottom | TextFormatFlags.WordBreak);

                if (_keyboardNavActive && string.Equals(_focusId, "tile:" + iconKind, StringComparison.Ordinal))
                {
                    using (Pen fp = new Pen(FocusRingColor, 2f))
                        pe.Graphics.DrawRectangle(fp, 1, 1, tile.Width - 3, tile.Height - 3);
                }
            };
            return tile;
        }

        private void UpdatePanelBounds()
        {
            int topY = _topBar.Bottom + _connectedContainer.Height;
            int listH = Math.Max(80, _footerPanel.Top - topY);
            _listPanel.Bounds = new Rectangle(1, topY, this.ClientSize.Width - 2, listH);
        }

        private void Drag_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                _dragging = true;
                _dragStart = Cursor.Position;
            }
        }

        private void Drag_MouseMove(object sender, MouseEventArgs e)
        {
            if (_dragging)
            {
                Point now = Cursor.Position;
                this.Location = new Point(this.Left + (now.X - _dragStart.X), this.Top + (now.Y - _dragStart.Y));
                _dragStart = now;
            }
        }

        private void Drag_MouseUp(object sender, MouseEventArgs e)
        {
            _dragging = false;
        }

        private void RefreshWifiState(bool triggerScan)
        {
            if (_isConnecting) return;

            ThreadPool.QueueUserWorkItem(delegate
            {
                Guid guid;
                string desc;
                int state;
                bool hasIface = NativeWifi.TryGetPrimaryInterface(out guid, out desc, out state);
                bool radioOn = hasIface && NativeWifi.IsWifiRadioOn(guid);
                bool airplaneOn = SystemActions.IsAirplaneModeOn();

                if (hasIface && radioOn && triggerScan)
                {
                    NativeWifi.TriggerScan(guid);
                }

                ConnectedWifiDetails conn = (hasIface && radioOn) ? NativeWifi.GetCurrentConnection(guid, desc) : null;
                ConnectedEthernetDetails eth = SystemActions.GetConnectedEthernet();
                List<WifiNetworkEntry> nets = (hasIface && radioOn) ? NativeWifi.GetNetworks(guid) : new List<WifiNetworkEntry>();

                if (!this.IsDisposed && this.IsHandleCreated)
                {
                    try
                    {
                        this.BeginInvoke((Action)delegate
                        {
                            _ifaceGuid = guid;
                            _ifaceDesc = desc;
                            _radioOn = radioOn;
                            _airplaneOn = airplaneOn;
                            _connected = conn;
                            _ethernet = eth;
                            _networks = nets;
                            if (triggerScan && radioOn)
                                _topStatusLabel.Text = "Scanning nearby networks...";
                            else if (hasIface)
                                _topStatusLabel.Text = eth != null ? "Wi-Fi  •  Ethernet connected" : "Wi-Fi";
                            else
                                _topStatusLabel.Text = eth != null ? "Ethernet connected" : "No Wi-Fi adapter found";

                            RenderConnectedCard();
                            RenderNetworkList();
                            _tileWifi.Invalidate();
                            _tileAirplane.Invalidate();

                            if (triggerScan && radioOn)
                            {
                                System.Windows.Forms.Timer doneTimer = new System.Windows.Forms.Timer();
                                doneTimer.Interval = 1800;
                                doneTimer.Tick += delegate
                                {
                                    doneTimer.Stop();
                                    doneTimer.Dispose();
                                    if (!this.IsDisposed) RefreshWifiState(false);
                                };
                                doneTimer.Start();
                            }
                        });
                    }
                    catch { }
                }
            });
        }

        private void CheckHotspotAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool on = SystemActions.IsHotspotOn();
                if (!this.IsDisposed && this.IsHandleCreated)
                {
                    try
                    {
                        this.BeginInvoke((Action)delegate
                        {
                            _hotspotOn = on;
                            _tileHotspot.Invalidate();
                        });
                    }
                    catch { }
                }
            });
        }

        private void RenderConnectedCard()
        {
            _connectedContainer.SuspendLayout();
            _connectedContainer.Controls.Clear();
            _connectedNavRows.Clear();

            bool hasWifiConn = (_connected != null && _radioOn);
            bool hasEthConn = (_ethernet != null);

            if (!hasWifiConn && !hasEthConn)
            {
                _connectedContainer.Height = 0;
                _connectedContainer.ResumeLayout();
                UpdatePanelBounds();
                RebuildNavOrder();
                return;
            }

            int w = _connectedContainer.Width;
            int y = 12;

            if (hasEthConn && !hasWifiConn)
            {
                BufferedPanel ethIcon = new BufferedPanel();
                ethIcon.Bounds = new Rectangle(14, y, 36, 36);
                ethIcon.BackColor = CardBlue;
                ethIcon.Paint += delegate(object s, PaintEventArgs pe)
                {
                    WifiIconDrawer.DrawEthernet(pe.Graphics, new Rectangle(2, 2, 32, 32), Color.White);
                };
                _connectedContainer.Controls.Add(ethIcon);

                Label ethTitle = new Label();
                ethTitle.Text = _ethernet.Name;
                ethTitle.ForeColor = Color.White;
                ethTitle.Font = new Font("Segoe UI", 10.5f, FontStyle.Regular);
                ethTitle.Location = new Point(58, y - 1);
                ethTitle.Size = new Size(w - 72, 22);
                ethTitle.AutoEllipsis = true;
                _connectedContainer.Controls.Add(ethTitle);

                Label ethSub = new Label();
                ethSub.Text = _ethernet.SpeedMbps > 0
                    ? string.Format("Ethernet • Connected ({0} Mbps)", _ethernet.SpeedMbps)
                    : "Ethernet • Connected";
                ethSub.ForeColor = Color.FromArgb(215, 232, 248);
                ethSub.Font = new Font("Segoe UI", 9.5f);
                ethSub.Location = new Point(58, y + 21);
                ethSub.Size = new Size(w - 72, 20);
                _connectedContainer.Controls.Add(ethSub);

                LinkLabel ethPropLink = new LinkLabel();
                ethPropLink.Text = _showProperties ? "Hide properties" : "Properties";
                ethPropLink.LinkColor = Color.FromArgb(220, 238, 255);
                ethPropLink.ActiveLinkColor = Color.White;
                ethPropLink.VisitedLinkColor = Color.FromArgb(220, 238, 255);
                ethPropLink.Font = new Font("Segoe UI", 9.5f);
                ethPropLink.Location = new Point(58, y + 48);
                ethPropLink.AutoSize = true;
                ethPropLink.TabStop = false;
                Action toggleEthProps = delegate
                {
                    _showProperties = !_showProperties;
                    RenderConnectedCard();
                    if (_keyboardNavActive) SetFocusId("conn:props", true);
                };
                ethPropLink.Click += delegate { toggleEthProps(); };
                _connectedContainer.Controls.Add(ethPropLink);

                _connectedNavRows.Add(new List<NavNode>
                {
                    new NavNode { Id = "conn:props", VisualControl = ethPropLink, Activate = toggleEthProps }
                });

                int ethCardH = y + 84;
                if (_showProperties)
                {
                    BufferedPanel propBox = new BufferedPanel();
                    propBox.BackColor = Color.FromArgb(0, 72, 128);
                    propBox.Bounds = new Rectangle(12, ethCardH, w - 24, 102);

                    Label propText = new Label();
                    propText.ForeColor = Color.FromArgb(230, 242, 255);
                    propText.Font = new Font("Segoe UI", 8.5f);
                    propText.Location = new Point(10, 8);
                    propText.Size = new Size(propBox.Width - 20, 86);
                    propText.Text = string.Format(
                        "Adapter:   {0}\r\nLink Speed:   {1}\r\nIPv4 address:   {2}\r\nGateway:   {3}\r\nDNS server:   {4}",
                        _ethernet.Description,
                        _ethernet.SpeedMbps > 0 ? (_ethernet.SpeedMbps + " Mbps") : "-",
                        _ethernet.IPv4,
                        _ethernet.Gateway,
                        _ethernet.Dns);
                    propBox.Controls.Add(propText);
                    _connectedContainer.Controls.Add(propBox);
                    ethCardH += 112;
                }

                _connectedContainer.Height = ethCardH;
                _connectedContainer.ResumeLayout();
                UpdatePanelBounds();
                RebuildNavOrder();
                return;
            }

            if (hasEthConn)
            {
                BufferedPanel ethBanner = new BufferedPanel();
                ethBanner.Bounds = new Rectangle(0, 0, w, 34);
                ethBanner.BackColor = Color.FromArgb(0, 74, 132);

                BufferedPanel ethSmallIcon = new BufferedPanel();
                ethSmallIcon.Bounds = new Rectangle(16, 5, 24, 24);
                ethSmallIcon.BackColor = ethBanner.BackColor;
                ethSmallIcon.Paint += delegate(object s, PaintEventArgs pe)
                {
                    WifiIconDrawer.DrawEthernet(pe.Graphics, new Rectangle(1, 1, 22, 22), Color.White);
                };
                ethBanner.Controls.Add(ethSmallIcon);

                Label ethLine = new Label();
                ethLine.Text = string.Format("Ethernet ({0}) • Connected ({1})", _ethernet.Name, _ethernet.IPv4);
                ethLine.ForeColor = Color.FromArgb(225, 240, 255);
                ethLine.Font = new Font("Segoe UI", 8.8f);
                ethLine.Location = new Point(48, 8);
                ethLine.Size = new Size(w - 60, 18);
                ethLine.AutoEllipsis = true;
                ethBanner.Controls.Add(ethLine);
                _connectedContainer.Controls.Add(ethBanner);

                y += 34;
            }

            BufferedPanel iconBox = new BufferedPanel();
            iconBox.Bounds = new Rectangle(14, y, 36, 36);
            iconBox.BackColor = CardBlue;
            int sig = _connected.SignalQuality;
            bool sec = _connected.IsSecured;
            iconBox.Paint += delegate(object s, PaintEventArgs pe)
            {
                WifiIconDrawer.DrawWifiSignal(pe.Graphics, new Rectangle(2, 2, 32, 32), sig, sec, Color.White, Color.FromArgb(110, 255, 255, 255));
            };
            _connectedContainer.Controls.Add(iconBox);

            Label ssidLbl = new Label();
            ssidLbl.Text = _connected.Ssid;
            ssidLbl.ForeColor = Color.White;
            ssidLbl.Font = new Font("Segoe UI", 10.5f, FontStyle.Regular);
            ssidLbl.Location = new Point(58, y - 1);
            ssidLbl.Size = new Size(w - 72, 22);
            ssidLbl.AutoEllipsis = true;
            _connectedContainer.Controls.Add(ssidLbl);

            Label subLbl = new Label();
            subLbl.Text = _connected.IsSecured ? "Connected, secured" : "Connected, open";
            subLbl.ForeColor = Color.FromArgb(215, 232, 248);
            subLbl.Font = new Font("Segoe UI", 9.5f);
            subLbl.Location = new Point(58, y + 21);
            subLbl.Size = new Size(w - 72, 20);
            _connectedContainer.Controls.Add(subLbl);

            LinkLabel propLink = new LinkLabel();
            propLink.Text = _showProperties ? "Hide properties" : "Properties";
            propLink.LinkColor = Color.FromArgb(220, 238, 255);
            propLink.ActiveLinkColor = Color.White;
            propLink.VisitedLinkColor = Color.FromArgb(220, 238, 255);
            propLink.Font = new Font("Segoe UI", 9.5f);
            propLink.Location = new Point(58, y + 48);
            propLink.AutoSize = true;
            propLink.TabStop = false;
            Action toggleProps = delegate
            {
                _showProperties = !_showProperties;
                RenderConnectedCard();
                if (_keyboardNavActive) SetFocusId("conn:props", true);
            };
            propLink.Click += delegate { toggleProps(); };
            _connectedContainer.Controls.Add(propLink);

            Button discBtn = new Button();
            discBtn.Text = "Disconnect";
            discBtn.Bounds = new Rectangle(w - 132, y + 74, 118, 32);
            discBtn.FlatStyle = FlatStyle.Flat;
            discBtn.FlatAppearance.BorderSize = 0;
            discBtn.BackColor = Color.FromArgb(51, 125, 181);
            discBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(72, 146, 204);
            discBtn.ForeColor = Color.White;
            discBtn.Font = new Font("Segoe UI", 9.5f);
            discBtn.Cursor = Cursors.Hand;
            discBtn.TabStop = false;
            Action doDisconnect = delegate
            {
                NativeWifi.Disconnect(_ifaceGuid);
                _showProperties = false;
                RefreshWifiState(false);
            };
            discBtn.Click += delegate { doDisconnect(); };
            _connectedContainer.Controls.Add(discBtn);

            _connectedNavRows.Add(new List<NavNode>
            {
                new NavNode { Id = "conn:props", VisualControl = propLink, Activate = toggleProps }
            });

            int cardH = y + 118;

            if (_showProperties)
            {
                BufferedPanel propBox = new BufferedPanel();
                propBox.BackColor = Color.FromArgb(0, 72, 128);
                propBox.Bounds = new Rectangle(12, cardH, w - 24, 118);
                propBox.Paint += delegate(object s, PaintEventArgs pe) { PaintChildFocusRing(propBox, pe.Graphics); };

                string infoText = string.Format(
                    "Protocol: {0}   |   Security: {1}\nSignal: {2}%   |   Link: {3}/{4} Mbps\nIPv4: {5}\nGateway: {6}   |   DNS: {7}",
                    _connected.PhyLabel, _connected.AuthLabel, _connected.SignalQuality,
                    _connected.RxRateKbps / 1000, _connected.TxRateKbps / 1000,
                    _connected.IPv4, _connected.Gateway, _connected.Dns);

                Label infoLbl = new Label();
                infoLbl.Text = infoText;
                infoLbl.ForeColor = Color.FromArgb(230, 242, 255);
                infoLbl.Font = new Font("Segoe UI", 8.2f);
                infoLbl.Location = new Point(10, 8);
                infoLbl.Size = new Size(propBox.Width - 20, 72);
                propBox.Controls.Add(infoLbl);

                Button forgetBtn = new Button();
                forgetBtn.Text = "Forget";
                forgetBtn.Bounds = new Rectangle(10, 82, 82, 26);
                forgetBtn.FlatStyle = FlatStyle.Flat;
                forgetBtn.FlatAppearance.BorderSize = 0;
                forgetBtn.BackColor = Color.FromArgb(40, 108, 162);
                forgetBtn.ForeColor = Color.White;
                forgetBtn.Font = new Font("Segoe UI", 8.5f);
                forgetBtn.TabStop = false;
                Action doForget = delegate
                {
                    NativeWifi.DeleteProfile(_ifaceGuid, _connected.ProfileName);
                    _showProperties = false;
                    RefreshWifiState(false);
                };
                forgetBtn.Click += delegate { doForget(); };
                propBox.Controls.Add(forgetBtn);

                _connectedContainer.Controls.Add(propBox);
                cardH += propBox.Height + 10;

                _connectedNavRows.Add(new List<NavNode>
                {
                    new NavNode { Id = "conn:forget", VisualControl = forgetBtn, Activate = doForget }
                });
            }

            _connectedNavRows.Add(new List<NavNode>
            {
                new NavNode { Id = "conn:disc", VisualControl = discBtn, Activate = doDisconnect }
            });

            _connectedContainer.Height = cardH;
            _connectedContainer.ResumeLayout();
            UpdatePanelBounds();
            RebuildNavOrder();
        }

        private void RenderNetworkList()
        {
            // Avoid blowing away user's active password typing during periodic poll
            if (_activePasswordBox != null && _activePasswordBox.Focused)
                return;

            string previousTypedKey = _activePasswordBox != null ? _activePasswordBox.Text : "";
            Point prevScroll = new Point(-_listPanel.AutoScrollPosition.X, -_listPanel.AutoScrollPosition.Y);
            _activePasswordBox = null;
            _activeAutoConnect = null;
            _networkNavRows.Clear();

            _listPanel.SuspendLayout();
            _listPanel.Controls.Clear();

            int w = _listPanel.ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
            if (w < 200) w = _listPanel.Width - SystemInformation.VerticalScrollBarWidth;
            int y = 4;

            if (_ifaceGuid == Guid.Empty)
            {
                Label noneLbl = new Label();
                noneLbl.Text = "No Wi-Fi adapter detected.";
                noneLbl.ForeColor = TextMuted;
                noneLbl.Location = new Point(16, 20);
                noneLbl.Size = new Size(w - 32, 24);
                _listPanel.Controls.Add(noneLbl);
                _listPanel.ResumeLayout();
                RebuildNavOrder();
                return;
            }

            if (!_radioOn)
            {
                Label offLbl = new Label();
                offLbl.Text = "Wi-Fi is turned off";
                offLbl.ForeColor = TextPrimary;
                offLbl.Font = new Font("Segoe UI", 10.5f);
                offLbl.Location = new Point(16, 18);
                offLbl.Size = new Size(w - 32, 24);
                _listPanel.Controls.Add(offLbl);

                Label offSub = new Label();
                offSub.Text = "Turn Wi-Fi back on to view and connect to available networks.";
                offSub.ForeColor = TextMuted;
                offSub.Font = new Font("Segoe UI", 8.8f);
                offSub.Location = new Point(16, 44);
                offSub.Size = new Size(w - 32, 36);
                _listPanel.Controls.Add(offSub);

                Button turnOnBtn = new Button();
                turnOnBtn.Text = "Turn Wi-Fi on";
                turnOnBtn.Bounds = new Rectangle(16, 88, 128, 32);
                turnOnBtn.FlatStyle = FlatStyle.Flat;
                turnOnBtn.FlatAppearance.BorderSize = 0;
                turnOnBtn.BackColor = TileBlue;
                turnOnBtn.ForeColor = Color.White;
                turnOnBtn.TabStop = false;
                turnOnBtn.Click += TileWifi_Click;
                _listPanel.Controls.Add(turnOnBtn);

                _networkNavRows.Add(new List<NavNode>
                {
                    new NavNode
                    {
                        Id = "off:turnon",
                        VisualControl = turnOnBtn,
                        Activate = delegate { TileWifi_Click(this, EventArgs.Empty); }
                    }
                });

                _listPanel.ResumeLayout();
                RebuildNavOrder();
                return;
            }

            int shown = 0;
            foreach (WifiNetworkEntry net in _networks)
            {
                if (net.IsConnected) continue; // shown in top blue card
                shown++;

                bool isExpanded = string.Equals(_expandedSsid, net.Ssid, StringComparison.Ordinal);
                BufferedPanel row = BuildNetworkRow(net, w, isExpanded, previousTypedKey);
                row.Location = new Point(0, y);
                _listPanel.Controls.Add(row);
                y += row.Height;
            }

            if (shown == 0 && _connected == null && _ethernet == null)
            {
                Label emptyLbl = new Label();
                emptyLbl.Text = "No Wi-Fi networks found nearby.";
                emptyLbl.ForeColor = TextMuted;
                emptyLbl.Location = new Point(16, 20);
                emptyLbl.Size = new Size(w - 32, 24);
                _listPanel.Controls.Add(emptyLbl);
            }

            _listPanel.AutoScrollMinSize = new Size(0, y + 6);
            _listPanel.ResumeLayout();
            if (prevScroll.Y > 0)
                _listPanel.AutoScrollPosition = prevScroll;
            RebuildNavOrder();
        }

        private BufferedPanel BuildNetworkRow(WifiNetworkEntry net, int width, bool isExpanded, string previousTypedKey)
        {
            string rowNodeId = "net:" + net.Ssid;
            BufferedPanel row = new BufferedPanel();
            row.Width = width;
            row.BackColor = isExpanded ? RowExpanded : BgDark;
            row.Cursor = Cursors.Hand;

            row.Paint += delegate(object s, PaintEventArgs pe)
            {
                if (_keyboardNavActive && string.Equals(_focusId, rowNodeId, StringComparison.Ordinal))
                {
                    using (Pen fp = new Pen(FocusRingColor, 2f))
                        pe.Graphics.DrawRectangle(fp, 1, 1, row.Width - 3, 47);
                }
                PaintChildFocusRing(row, pe.Graphics);
            };

            BufferedPanel iconBox = new BufferedPanel();
            iconBox.Bounds = new Rectangle(14, 9, 32, 32);
            iconBox.BackColor = Color.Transparent;
            iconBox.Paint += delegate(object s, PaintEventArgs pe)
            {
                pe.Graphics.Clear(row.BackColor);
                WifiIconDrawer.DrawWifiSignal(pe.Graphics, new Rectangle(2, 2, 28, 28), net.SignalQuality, net.IsSecured, Color.White, Color.FromArgb(95, 95, 95));
            };
            row.Controls.Add(iconBox);

            Label nameLbl = new Label();
            nameLbl.Text = net.Ssid;
            nameLbl.ForeColor = TextPrimary;
            nameLbl.Font = new Font("Segoe UI", 10.5f);
            nameLbl.Location = new Point(54, 14);
            nameLbl.Size = new Size(width - 70, 22);
            nameLbl.AutoEllipsis = true;
            nameLbl.BackColor = Color.Transparent;
            row.Controls.Add(nameLbl);

            if (!isExpanded)
            {
                EventHandler enterHandler = delegate
                {
                    row.BackColor = RowHover;
                    iconBox.Invalidate();
                };
                EventHandler leaveHandler = delegate
                {
                    Point p = row.PointToClient(Cursor.Position);
                    if (!row.ClientRectangle.Contains(p))
                    {
                        row.BackColor = BgDark;
                        iconBox.Invalidate();
                    }
                };
                row.MouseEnter += enterHandler;
                iconBox.MouseEnter += enterHandler;
                nameLbl.MouseEnter += enterHandler;
                row.MouseLeave += leaveHandler;
                iconBox.MouseLeave += leaveHandler;
                nameLbl.MouseLeave += leaveHandler;
            }

            Action toggleExpandAction = delegate
            {
                if (_isConnecting) return;
                _errorMessage = "";
                _statusMessage = "";
                bool opening = !isExpanded;
                _expandedSsid = opening ? net.Ssid : null;
                RenderNetworkList();

                if (_keyboardNavActive)
                {
                    if (opening)
                    {
                        if (_navMap.ContainsKey("exp:pwd"))
                            SetFocusId("exp:pwd", true);
                        else if (_navMap.ContainsKey("exp:connect"))
                            SetFocusId("exp:connect", true);
                    }
                    else
                    {
                        SetFocusId(rowNodeId, true);
                    }
                }
            };

            EventHandler toggleExpand = delegate { toggleExpandAction(); };

            row.Click += toggleExpand;
            iconBox.Click += toggleExpand;
            nameLbl.Click += toggleExpand;

            _networkNavRows.Add(new List<NavNode>
            {
                new NavNode
                {
                    Id = rowNodeId,
                    VisualControl = row,
                    ScrollTarget = row,
                    DrawsOwnFocus = true,
                    Activate = toggleExpandAction
                }
            });

            if (!isExpanded)
            {
                row.Height = 50;
                return row;
            }

            // Expanded card controls
            int cy = 44;

            Label metaLbl = new Label();
            metaLbl.Text = (net.IsSecured ? "Secured" : "Open") + (net.HasProfile ? "  \u2022  Saved" : "") + string.Format("  \u2022  {0}%", net.SignalQuality);
            metaLbl.ForeColor = TextMuted;
            metaLbl.Font = new Font("Segoe UI", 8.5f);
            metaLbl.Location = new Point(54, cy);
            metaLbl.Size = new Size(width - 70, 18);
            row.Controls.Add(metaLbl);
            cy += 24;

            CheckBox autoChk = new CheckBox();
            autoChk.Text = "Connect automatically";
            autoChk.Checked = net.HasProfile ? NativeWifi.IsAutoConnectProfile(_ifaceGuid, net.ProfileName) : true;
            autoChk.ForeColor = TextPrimary;
            autoChk.Font = new Font("Segoe UI", 9.2f);
            autoChk.Location = new Point(54, cy);
            autoChk.Size = new Size(width - 70, 22);
            autoChk.TabStop = false;
            row.Controls.Add(autoChk);
            _activeAutoConnect = autoChk;
            cy += 28;

            _networkNavRows.Add(new List<NavNode>
            {
                new NavNode
                {
                    Id = "exp:auto",
                    VisualControl = autoChk,
                    ScrollTarget = autoChk,
                    Activate = delegate { autoChk.Checked = !autoChk.Checked; }
                }
            });

            bool needsPasswordInput = net.IsSecured && !net.HasProfile && !net.IsEnterprise;
            TextBox pwdBox = null;

            if (needsPasswordInput)
            {
                Label keyLbl = new Label();
                keyLbl.Text = "Enter the network security key";
                keyLbl.ForeColor = TextMuted;
                keyLbl.Font = new Font("Segoe UI", 8.5f);
                keyLbl.Location = new Point(54, cy);
                keyLbl.Size = new Size(width - 70, 18);
                row.Controls.Add(keyLbl);
                cy += 20;

                pwdBox = new TextBox();
                pwdBox.Location = new Point(54, cy);
                pwdBox.Size = new Size(width - 122, 24);
                pwdBox.BackColor = Color.FromArgb(24, 24, 24);
                pwdBox.ForeColor = Color.White;
                pwdBox.BorderStyle = BorderStyle.FixedSingle;
                pwdBox.Font = new Font("Segoe UI", 9.5f);
                pwdBox.UseSystemPasswordChar = true;
                pwdBox.Text = previousTypedKey;
                pwdBox.TabStop = false;
                pwdBox.GotFocus += delegate { SetFocusId("exp:pwd", false); };
                row.Controls.Add(pwdBox);
                _activePasswordBox = pwdBox;

                Button eyeBtn = new Button();
                eyeBtn.Text = "Show";
                eyeBtn.Bounds = new Rectangle(width - 64, cy, 48, 25);
                eyeBtn.FlatStyle = FlatStyle.Flat;
                eyeBtn.FlatAppearance.BorderSize = 0;
                eyeBtn.BackColor = TileGray;
                eyeBtn.ForeColor = Color.White;
                eyeBtn.Font = new Font("Segoe UI", 8f);
                eyeBtn.TabStop = false;
                Action toggleEye = delegate
                {
                    pwdBox.UseSystemPasswordChar = !pwdBox.UseSystemPasswordChar;
                    eyeBtn.Text = pwdBox.UseSystemPasswordChar ? "Show" : "Hide";
                };
                eyeBtn.Click += delegate
                {
                    toggleEye();
                    pwdBox.Focus();
                };
                row.Controls.Add(eyeBtn);

                _networkNavRows.Add(new List<NavNode>
                {
                    new NavNode
                    {
                        Id = "exp:pwd",
                        VisualControl = pwdBox,
                        ScrollTarget = pwdBox,
                        Activate = delegate { BeginConnect(net, pwdBox.Text, autoChk.Checked); }
                    },
                    new NavNode
                    {
                        Id = "exp:eye",
                        VisualControl = eyeBtn,
                        ScrollTarget = eyeBtn,
                        Activate = toggleEye
                    }
                });

                cy += 34;
            }

            if (!string.IsNullOrEmpty(_errorMessage))
            {
                Label errLbl = new Label();
                errLbl.Text = _errorMessage;
                errLbl.ForeColor = Color.FromArgb(255, 130, 130);
                errLbl.Font = new Font("Segoe UI", 8.5f);
                errLbl.Location = new Point(54, cy);
                errLbl.Size = new Size(width - 70, 32);
                row.Controls.Add(errLbl);
                cy += 34;
            }
            else if (!string.IsNullOrEmpty(_statusMessage))
            {
                Label stLbl = new Label();
                stLbl.Text = _statusMessage;
                stLbl.ForeColor = Color.FromArgb(145, 205, 255);
                stLbl.Font = new Font("Segoe UI", 8.5f);
                stLbl.Location = new Point(54, cy);
                stLbl.Size = new Size(width - 70, 20);
                row.Controls.Add(stLbl);
                cy += 24;
            }

            List<NavNode> actionRow = new List<NavNode>();

            if (net.HasProfile)
            {
                Button forgetBtn = new Button();
                forgetBtn.Text = "Forget";
                forgetBtn.Bounds = new Rectangle(54, cy, 82, 32);
                forgetBtn.FlatStyle = FlatStyle.Flat;
                forgetBtn.FlatAppearance.BorderSize = 0;
                forgetBtn.BackColor = TileGray;
                forgetBtn.ForeColor = Color.White;
                forgetBtn.Font = new Font("Segoe UI", 9.2f);
                forgetBtn.TabStop = false;
                Action doForgetNet = delegate
                {
                    NativeWifi.DeleteProfile(_ifaceGuid, net.ProfileName);
                    _expandedSsid = null;
                    RefreshWifiState(false);
                };
                forgetBtn.Click += delegate { doForgetNet(); };
                row.Controls.Add(forgetBtn);

                actionRow.Add(new NavNode
                {
                    Id = "exp:forget",
                    VisualControl = forgetBtn,
                    ScrollTarget = forgetBtn,
                    Activate = doForgetNet
                });
            }

            Button connBtn = new Button();
            connBtn.Text = _isConnecting ? "Connecting..." : "Connect";
            connBtn.Enabled = !_isConnecting;
            connBtn.Bounds = new Rectangle(width - 132, cy, 116, 32);
            connBtn.FlatStyle = FlatStyle.Flat;
            connBtn.FlatAppearance.BorderSize = 0;
            connBtn.BackColor = TileBlue;
            connBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(26, 136, 224);
            connBtn.ForeColor = Color.White;
            connBtn.Font = new Font("Segoe UI", 9.5f);
            connBtn.TabStop = false;
            Action doConnect = delegate
            {
                string key = pwdBox != null ? pwdBox.Text : "";
                BeginConnect(net, key, autoChk.Checked);
            };
            connBtn.Click += delegate { doConnect(); };
            row.Controls.Add(connBtn);

            actionRow.Add(new NavNode
            {
                Id = "exp:connect",
                VisualControl = connBtn,
                ScrollTarget = connBtn,
                Activate = doConnect
            });

            _networkNavRows.Add(actionRow);

            row.Height = cy + 44;

            if (pwdBox != null && !_keyboardNavActive)
            {
                this.BeginInvoke((Action)delegate { if (!pwdBox.IsDisposed) pwdBox.Focus(); });
            }

            return row;
        }

        private void BeginConnect(WifiNetworkEntry net, string passphrase, bool autoConnect)
        {
            if (_isConnecting) return;
            _isConnecting = true;
            _errorMessage = "";
            _statusMessage = "Connecting to " + net.Ssid + "...";
            RenderNetworkList();

            ThreadPool.QueueUserWorkItem(delegate
            {
                string err;
                bool isNew = !net.HasProfile;
                bool ok = isNew
                    ? NativeWifi.ConnectNewProfile(_ifaceGuid, net, passphrase, autoConnect, out err)
                    : NativeWifi.ConnectWithExistingProfile(_ifaceGuid, net.ProfileName, autoConnect, out err);

                bool connected = false;
                if (ok)
                {
                    for (int i = 0; i < 24; i++)
                    {
                        Thread.Sleep(500);
                        ConnectedWifiDetails c = NativeWifi.GetCurrentConnection(_ifaceGuid, _ifaceDesc);
                        if (c != null && string.Equals(c.Ssid, net.Ssid, StringComparison.Ordinal))
                        {
                            connected = true;
                            break;
                        }
                    }
                    if (!connected)
                    {
                        if (isNew && net.IsSecured)
                            NativeWifi.DeleteProfile(_ifaceGuid, net.Ssid);
                        err = "Can't connect to this network. Check the security key and try again.";
                    }
                }

                if (!this.IsDisposed && this.IsHandleCreated)
                {
                    try
                    {
                        this.BeginInvoke((Action)delegate
                        {
                            _isConnecting = false;
                            _statusMessage = "";
                            if (connected)
                            {
                                _expandedSsid = null;
                                _errorMessage = "";
                            }
                            else
                            {
                                _errorMessage = err ?? "Connection failed.";
                            }
                            RefreshWifiState(false);
                        });
                    }
                    catch { }
                }
            });
        }

        private void TileWifi_Click(object sender, EventArgs e)
        {
            _footerStatusLabel.Text = "";
            bool targetState = !_radioOn;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err;
                bool ok = NativeWifi.SetWifiRadio(_ifaceGuid, targetState, out err);
                Thread.Sleep(450);
                if (!this.IsDisposed && this.IsHandleCreated)
                {
                    try
                    {
                        this.BeginInvoke((Action)delegate
                        {
                            if (!ok && !string.IsNullOrEmpty(err))
                                _footerStatusLabel.Text = err;
                            RefreshWifiState(targetState);
                        });
                    }
                    catch { }
                }
            });
        }

        private void TileAirplane_Click(object sender, EventArgs e)
        {
            OpenSettingsAndWait("ms-settings:network-airplanemode");
        }

        private void OpenSettingsAndWait(string uri)
        {
            _suppressAutoClose = true;
            if (_pollTimer != null) _pollTimer.Stop();
            this.Hide();

            ThreadPool.QueueUserWorkItem(delegate
            {
                SystemActions.OpenWindowsSettings(uri);
                // Keep process alive briefly while Settings is open so TVKK doesn't immediately steal focus
                IntPtr settingsHwnd = IntPtr.Zero;
                for (int i = 0; i < 25; i++)
                {
                    Thread.Sleep(150);
                    settingsHwnd = FindSettingsWindow();
                    if (settingsHwnd != IntPtr.Zero) break;
                }
                while (settingsHwnd != IntPtr.Zero && IsWindowVisible(settingsHwnd))
                {
                    int cloaked;
                    if (DwmGetWindowAttribute(settingsHwnd, 14, out cloaked, 4) == 0 && cloaked != 0)
                        break;
                    Thread.Sleep(300);
                }

                if (!this.IsDisposed)
                {
                    try { this.BeginInvoke((Action)delegate { this.Close(); }); }
                    catch { }
                }
            });
        }

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWinProc lpEnumFunc, IntPtr lParam);
        private delegate bool EnumWinProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string cls, string title);

        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        private static string GetProcessName(IntPtr hWnd)
        {
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid == 0) return "";
            IntPtr hp = OpenProcess(0x1000, false, pid);
            if (hp == IntPtr.Zero) return "";
            try
            {
                StringBuilder sb = new StringBuilder(512);
                int cap = sb.Capacity;
                if (QueryFullProcessImageName(hp, 0, sb, ref cap))
                    return Path.GetFileNameWithoutExtension(sb.ToString());
            }
            catch { }
            finally { CloseHandle(hp); }
            return "";
        }

        private static IntPtr FindSettingsWindow()
        {
            IntPtr found = IntPtr.Zero;
            EnumWindows(delegate(IntPtr hWnd, IntPtr lp)
            {
                if (!IsWindowVisible(hWnd)) return true;
                int cloaked;
                if (DwmGetWindowAttribute(hWnd, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                if (GetProcessName(hWnd).Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))
                {
                    found = hWnd;
                    return false;
                }
                StringBuilder cls = new StringBuilder(64);
                if (GetClassName(hWnd, cls, cls.Capacity) > 0 && cls.ToString() == "ApplicationFrameWindow")
                {
                    IntPtr core = FindWindowEx(hWnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
                    if (core != IntPtr.Zero && GetProcessName(core).Equals("SystemSettings", StringComparison.OrdinalIgnoreCase))
                    {
                        found = hWnd;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private void TileHotspot_Click(object sender, EventArgs e)
        {
            _footerStatusLabel.ForeColor = TextMuted;
            _footerStatusLabel.Text = _hotspotOn ? "Turning off mobile hotspot..." : "Turning on mobile hotspot...";
            ThreadPool.QueueUserWorkItem(delegate
            {
                string err;
                bool ok = SystemActions.ToggleHotspot(out err);
                bool nowOn = SystemActions.IsHotspotOn();
                if (!this.IsDisposed && this.IsHandleCreated)
                {
                    try
                    {
                        this.BeginInvoke((Action)delegate
                        {
                            _hotspotOn = nowOn;
                            _footerStatusLabel.ForeColor = TextMuted;
                            _footerStatusLabel.Text = "";
                            _tileHotspot.Invalidate();
                        });
                    }
                    catch { }
                }
            });
        }
    }
}

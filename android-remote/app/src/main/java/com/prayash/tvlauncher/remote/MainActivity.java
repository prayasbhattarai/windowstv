package com.prayash.tvlauncher.remote;

import android.app.AlertDialog;
import android.content.Context;
import android.content.Intent;
import android.content.SharedPreferences;
import android.graphics.Bitmap;
import android.media.AudioAttributes;
import android.net.ConnectivityManager;
import android.net.LinkAddress;
import android.net.LinkProperties;
import android.net.Network;
import android.net.NetworkCapabilities;
import android.net.NetworkRequest;
import android.net.RouteInfo;
import android.net.Uri;
import android.net.wifi.WifiManager;
import android.net.wifi.WifiNetworkSuggestion;
import android.os.AsyncTask;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.VibrationEffect;
import android.os.Vibrator;
import android.os.VibratorManager;
import android.provider.Settings;
import android.text.InputType;
import android.util.Base64;
import android.view.HapticFeedbackConstants;
import android.view.MotionEvent;
import android.view.View;
import android.util.Log;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.JavascriptInterface;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.Button;
import android.widget.EditText;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;
import android.widget.VideoView;

import androidx.activity.result.ActivityResultLauncher;
import androidx.activity.result.contract.ActivityResultContracts;
import androidx.annotation.NonNull;
import androidx.appcompat.app.AppCompatActivity;

import com.journeyapps.barcodescanner.ScanContract;
import com.journeyapps.barcodescanner.ScanOptions;

import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.HttpURLConnection;
import java.net.Inet4Address;
import java.net.InetAddress;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;

public class MainActivity extends AppCompatActivity {

    private static final String PREFS_NAME            = "PrayasTVPrefs";
    private static final String KEY_TV_URL            = "saved_tv_url";
    private static final String KEY_LAN_URL           = "saved_lan_url";
    private static final String KEY_HOTSPOT_CAPABLE   = "hotspot_capable";
    private static final String KEY_HOTSPOT_SSID      = "hotspot_ssid";
    private static final String KEY_HOTSPOT_PASS      = "hotspot_pass";
    private static final String KEY_HOTSPOT_HOST      = "hotspot_pc_url";
    private static final String KEY_ADDED_HOTSPOT_SSID = "added_hotspot_ssid";
    private static final int    UDP_LISTEN_PORT       = 8764;
    private static final String UDP_PREFIX            = "PRAYAS_TV:";
    private static final String DEFAULT_HOTSPOT_URL   = "http://192.168.137.1:8765";

    private static final int PANEL_NONE    = 0;
    private static final int PANEL_HOTSPOT = 1;
    private static final int PANEL_WIFI    = 2;

    private WebView       webView;
    private FrameLayout   videoContainer;
    private VideoView     videoOffline;
    private TextView      tvStatus;
    private Button        btnSwitchWifi;
    private Button        btnScanQr;
    private LinearLayout  loadingOverlay;
    private TextView      tvLoadingStatus;

    private SharedPreferences preferences;
    private String currentConnectedUrl = "";

    private ConnectivityManager connectivityManager;
    private ConnectivityManager.NetworkCallback wifiObserverCallback;
    private ActivityResultLauncher<Intent> wifiAddNetworksLauncher;
    private ActivityResultLauncher<ScanOptions> qrScanLauncher;
    private String pendingAddHotspotSsid = "";
    private volatile boolean hostHotspotCapable = true;
    private volatile boolean hostHotspotActive = false;
    private volatile boolean preferWifiMode = false;
    private boolean hotspotSwitchAttemptedThisLaunch = false;
    private int pendingWifiPanelMode = PANEL_NONE;

    private final Handler uiHandler = new Handler(Looper.getMainLooper());
    private Runnable delayedHotspotRecheckRunnable;

    private Thread           udpThread;
    private volatile DatagramSocket udpListenerSocket;
    private final AtomicBoolean udpRunning = new AtomicBoolean(false);

    // Direct High-Speed UDP Command Sender
    private DatagramSocket udpSenderSocket;
    private InetAddress tvServerAddress;
    private int tvServerPort = 8765;
    private final ExecutorService udpExecutor = Executors.newSingleThreadExecutor();

    // ── Lifecycle ──────────────────────────────────────────────────────────────

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        setContentView(R.layout.activity_main);

        webView           = findViewById(R.id.webview);
        videoContainer    = findViewById(R.id.video_container);
        videoOffline      = findViewById(R.id.video_offline);
        tvStatus          = findViewById(R.id.tv_status);
        btnScanQr         = findViewById(R.id.btn_scan_qr);
        btnSwitchWifi     = findViewById(R.id.btn_switch_wifi);
        loadingOverlay    = findViewById(R.id.loading_overlay);
        tvLoadingStatus   = findViewById(R.id.tv_loading_status);

        preferences = getSharedPreferences(PREFS_NAME, Context.MODE_PRIVATE);
        hostHotspotCapable = preferences.getBoolean(KEY_HOTSPOT_CAPABLE, true);
        connectivityManager = (ConnectivityManager) getSystemService(Context.CONNECTIVITY_SERVICE);

        // Clear any leftover process network binding so OS handles full internet & Wi-Fi icon
        if (connectivityManager != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
            try { connectivityManager.bindProcessToNetwork(null); } catch (Exception ignored) {}
        }

        wifiAddNetworksLauncher = registerForActivityResult(
                new ActivityResultContracts.StartActivityForResult(),
                result -> {
                    String targetSsid = pendingAddHotspotSsid;
                    pendingAddHotspotSsid = "";
                    if (!targetSsid.isEmpty() && result.getResultCode() == RESULT_OK) {
                        preferences.edit().putString(KEY_ADDED_HOTSPOT_SSID, targetSsid).apply();
                    }
                    if (isOsNetworkOnHotspot()) {
                        preferWifiMode = false;
                        updateOfflineSwitchButton();
                        new PingTvTask(true, targetSsid.isEmpty() ? "PC Hotspot" : targetSsid, true, this::tryLanThenDiscovery, 4)
                                .execute(getEffectiveHotspotUrl());
                    } else if (!targetSsid.isEmpty()) {
                        openAndroidWifiPanel(PANEL_HOTSPOT, "Tap \"" + targetSsid + "\" in Wi-Fi to connect with internet");
                    }
                });

        qrScanLauncher = registerForActivityResult(
                new ScanContract(),
                result -> {
                    if (result != null && result.getContents() != null) {
                        handleScannedQrPayload(result.getContents());
                    }
                });

        if (btnScanQr != null) {
            btnScanQr.setOnClickListener(v -> {
                triggerHaptic(50, "medium");
                launchQrScanner();
            });
        }

        // Ensure system haptics are active on views
        try {
            getWindow().getDecorView().setHapticFeedbackEnabled(true);
            webView.setHapticFeedbackEnabled(true);
        } catch (Exception ignored) {}

        setupOfflineVideo();
        playOfflineVideo();

        // Tap screen while offline to manually trigger a fresh UDP scan
        if (videoContainer != null) {
            videoContainer.setOnClickListener(v -> {
                triggerHaptic(50, "light");
                startUdpDiscovery();
            });
        }

        if (btnSwitchWifi != null) {
            btnSwitchWifi.setOnClickListener(v -> {
                triggerHaptic(50, "medium");
                if (preferWifiMode && hostHotspotCapable) {
                    preferWifiMode = false;
                    updateOfflineSwitchButton();
                    onConnectHotspotTapped(false);
                } else {
                    switchToWifi();
                }
            });
            btnSwitchWifi.setOnLongClickListener(v -> {
                if (!hostHotspotCapable) return false;
                triggerHaptic(60, "medium");
                onConnectHotspotTapped(true);
                return true;
            });
        }

        updateOfflineSwitchButton();
        configureWebView();
        registerWifiObserver();

        // Prefer hotspot first if supported; otherwise stick with router Wi-Fi / UDP discovery
        checkSavedConnection();
        AppUpdater.checkOnLaunch(this);
    }

    @Override
    protected void onResume() {
        super.onResume();
        AppUpdater.resumePendingInstallIfPermitted(this);
        if (pendingWifiPanelMode != PANEL_NONE) {
            int mode = pendingWifiPanelMode;
            pendingWifiPanelMode = PANEL_NONE;
            if (mode == PANEL_WIFI) {
                preferWifiMode = true;
                updateOfflineSwitchButton();
                tryLanThenDiscovery();
            } else {
                preferWifiMode = false;
                updateOfflineSwitchButton();
                String hsSsid = preferences.getString(KEY_HOTSPOT_SSID, "").trim();
                String targetHost = getEffectiveHotspotUrl();
                new PingTvTask(true, hsSsid.isEmpty() ? "PC Hotspot" : hsSsid, true, this::tryLanThenDiscovery, 4)
                        .execute(targetHost);
            }
            return;
        }
        if (webView.getVisibility() != View.VISIBLE) {
            playOfflineVideo();
            startHotspotPreferredConnection();
        } else {
            if (isOsNetworkOnHotspot() && !isUrlOnHotspotHost(currentConnectedUrl)) {
                connectToTv(getEffectiveHotspotUrl());
            } else {
                webView.evaluateJavascript("if (window.ensureWebSocketConnected) window.ensureWebSocketConnected();", null);
                updateRemoteHotspotBadge();
            }
        }
    }

    @Override
    protected void onPause() {
        super.onPause();
        cancelDelayedHotspotRecheck();
        pauseOfflineVideo();
        stopUdpDiscovery();
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        cancelDelayedHotspotRecheck();
        unregisterWifiObserver();
        stopOfflineVideo();
        stopUdpDiscovery();
        try { if (udpSenderSocket != null) udpSenderSocket.close(); } catch (Exception ignored) {}
        udpExecutor.shutdown();
    }

    // ── Offline Video Loop ─────────────────────────────────────────────────────

    private void setupOfflineVideo() {
        if (videoOffline == null) return;
        try {
            Uri uri = Uri.parse("android.resource://" + getPackageName() + "/" + R.raw.offline_video);
            videoOffline.setVideoURI(uri);
            videoOffline.setOnPreparedListener(mp -> {
                try {
                    mp.setLooping(true);
                    mp.setVolume(0f, 0f);
                    videoOffline.start();
                } catch (Exception ignored) {}
            });
            videoOffline.setOnErrorListener((mp, what, extra) -> true);
        } catch (Exception ignored) {}
    }

    private void updateOfflineSwitchButton() {
        boolean isWebVisible = (webView != null && webView.getVisibility() == View.VISIBLE);
        if (btnScanQr != null) {
            btnScanQr.setVisibility(isWebVisible ? View.GONE : View.VISIBLE);
        }
        if (btnSwitchWifi != null) {
            btnSwitchWifi.setVisibility(View.GONE);
        }
    }

    private void playOfflineVideo() {
        try {
            if (videoContainer != null) videoContainer.setVisibility(View.VISIBLE);
            updateOfflineSwitchButton();
            if (videoOffline != null) {
                if (!videoOffline.isPlaying()) {
                    setupOfflineVideo();
                    videoOffline.start();
                }
            }
        } catch (Exception ignored) {}
    }

    private void pauseOfflineVideo() {
        try {
            if (videoOffline != null && videoOffline.isPlaying()) {
                videoOffline.pause();
            }
        } catch (Exception ignored) {}
    }

    private void stopOfflineVideo() {
        try {
            if (videoOffline != null) {
                videoOffline.stopPlayback();
            }
            if (videoContainer != null) {
                videoContainer.setVisibility(View.GONE);
            }
        } catch (Exception ignored) {}
    }

    // ── WebView ────────────────────────────────────────────────────────────────

    private void configureWebView() {
        WebSettings ws = webView.getSettings();
        ws.setJavaScriptEnabled(true);
        ws.setDomStorageEnabled(true);
        ws.setDatabaseEnabled(true);
        ws.setLoadWithOverviewMode(true);
        ws.setUseWideViewPort(true);
        ws.setMediaPlaybackRequiresUserGesture(false);

        // Bridge for Javascript to trigger native device vibration
        WebAppInterface hapticsBridge = new WebAppInterface(this);
        webView.addJavascriptInterface(hapticsBridge, "AndroidHaptics");
        webView.addJavascriptInterface(hapticsBridge, "Android");

        webView.setWebViewClient(new WebViewClient() {
            @Override
            public void onPageStarted(WebView view, String url, Bitmap favicon) {
                if ("about:blank".equals(url)) return;
                showLoading(true);
            }

            @Override
            public void onPageFinished(WebView view, String url) {
                if ("about:blank".equals(url)) return;
                showLoading(false);
                stopUdpDiscovery();
                stopOfflineVideo();
                if (btnScanQr != null) btnScanQr.setVisibility(View.GONE);
                if (btnSwitchWifi != null) btnSwitchWifi.setVisibility(View.GONE);
                webView.setVisibility(View.VISIBLE);
                updateRemoteHotspotBadge();
                webView.evaluateJavascript("if (window.ensureWebSocketConnected) window.ensureWebSocketConnected();", null);
                if (url != null && (url.startsWith("http://") || url.startsWith("https://"))) {
                    fetchHotspotInfoFromServer(url);
                }
            }

            @SuppressWarnings("deprecation")
            @Override
            public void onReceivedError(WebView view, int errorCode, String description, String failingUrl) {
                handleLoadError("Connection failed: " + description);
            }

            @Override
            public void onReceivedError(WebView view, WebResourceRequest request, WebResourceError error) {
                if (request.isForMainFrame()) {
                    handleLoadError("Connection failed: " + error.getDescription());
                }
            }
        });
    }

    // ── Saved Connection (Hotspot Preferred) ──────────────────────────────────

    private void checkSavedConnection() {
        preferWifiMode = false;
        hotspotSwitchAttemptedThisLaunch = false;
        startHotspotPreferredConnection();
    }

    private void startHotspotPreferredConnection() {
        final String hsUrl = getEffectiveHotspotUrl();
        final String hsSsid = preferences.getString(KEY_HOTSPOT_SSID, "").trim();
        final String hsPass = preferences.getString(KEY_HOTSPOT_PASS, "");
        final String lanUrl = getSavedLanUrl();

        if (hostHotspotCapable && !hsSsid.isEmpty() && !hsPass.isEmpty()) {
            syncHotspotSuggestion(true, hsSsid, hsPass);
        }

        setStatusText("Connecting via PC Hotspot...");

        new Thread(() -> {
            // 1. Direct probe on hotspot subnet (primary connection every launch)
            int hsAttempts = isOsNetworkOnHotspot() ? 3 : 1;
            for (int i = 0; i < hsAttempts; i++) {
                if (probeServerUrl(hsUrl, 1200)) {
                    runOnUiThread(() -> connectToTv(hsUrl));
                    return;
                }
                if (i + 1 < hsAttempts) {
                    try { Thread.sleep(350); } catch (InterruptedException ignored) { break; }
                }
            }

            // 2. If router LAN URL responds, inspect live hotspot capability & prompt to switch to hotspot
            if (!lanUrl.isEmpty()) {
                HostHotspotInfo liveInfo = fetchHotspotInfoSync(lanUrl, 1500);
                if (liveInfo != null) {
                    runOnUiThread(() -> {
                        updateOfflineSwitchButton();
                        if (!liveInfo.capable) {
                            connectToTv(lanUrl);
                            return;
                        }
                        if (!liveInfo.ssid.isEmpty() && !liveInfo.pass.isEmpty()) {
                            syncHotspotSuggestion(true, liveInfo.ssid, liveInfo.pass);
                        }
                        if (liveInfo.active && !hotspotSwitchAttemptedThisLaunch
                                && !isOsNetworkOnHotspot() && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                            if (promptHotspotSwitch(liveInfo.ssid, liveInfo.pass)) {
                                return;
                            }
                        }
                        connectToTv(lanUrl);
                    });
                    return;
                }
            }

            // 3. Not on same Wi-Fi: prompt saved hotspot SSID in Wi-Fi panel & listen for UDP broadcasts
            runOnUiThread(() -> {
                showLoading(false);
                updateOfflineSwitchButton();
                if (!preferWifiMode && hostHotspotCapable && !hsSsid.isEmpty()
                        && !isOsNetworkOnHotspot() && !hotspotSwitchAttemptedThisLaunch
                        && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                    setStatusText("Connect to PC Hotspot \"" + hsSsid + "\"...");
                    startUdpDiscovery();
                    promptHotspotSwitch(hsSsid, hsPass);
                    return;
                }
                setStatusText((preferWifiMode || !hostHotspotCapable)
                        ? "Searching for TV Launcher on Wi-Fi..."
                        : "Connecting via PC Hotspot...");
                startUdpDiscovery();
            });
        }).start();
    }

    private boolean promptHotspotSwitch(String ssid, String pass) {
        if (ssid == null || ssid.trim().isEmpty() || Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            return false;
        }
        String cleanSsid = ssid.trim();
        hotspotSwitchAttemptedThisLaunch = true;
        String alreadyAdded = preferences.getString(KEY_ADDED_HOTSPOT_SSID, "");
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R
                && pass != null && !pass.isEmpty()
                && !cleanSsid.equals(alreadyAdded)) {
            if (launchAddHotspotNetwork(cleanSsid, pass)) {
                return true;
            }
        }
        showLoading(false);
        openAndroidWifiPanel(PANEL_HOTSPOT, "Select PC Hotspot \"" + cleanSsid + "\" in Wi-Fi");
        return true;
    }

    private void tryLanThenDiscovery() {
        String lanUrl = getSavedLanUrl();
        updateOfflineSwitchButton();
        if (!lanUrl.isEmpty()) {
            new PingTvTask(false, null, true, () -> {
                showOfflineForSwitch("Searching for TV Launcher on Wi-Fi...");
            }, 2).execute(lanUrl);
        } else {
            showOfflineForSwitch("Searching for TV Launcher on Wi-Fi...");
        }
    }

    private boolean probeServerUrl(String baseUrl, int timeoutMs) {
        if (baseUrl == null || baseUrl.trim().isEmpty()) return false;
        HttpURLConnection conn = null;
        try {
            URL url = new URL(baseUrl.trim() + "/api/apps");
            conn = (HttpURLConnection) url.openConnection();
            conn.setConnectTimeout(timeoutMs);
            conn.setReadTimeout(timeoutMs);
            conn.setRequestMethod("GET");
            return conn.getResponseCode() == HttpURLConnection.HTTP_OK;
        } catch (Exception ignored) {
            return false;
        } finally {
            if (conn != null) conn.disconnect();
        }
    }

    // ── UDP Auto-Discovery ─────────────────────────────────────────────────────

    private void startUdpDiscovery() {
        if (udpRunning.getAndSet(true)) return; // already running

        udpThread = new Thread(() -> {
            try (DatagramSocket socket = new DatagramSocket(UDP_LISTEN_PORT)) {
                udpListenerSocket = socket;
                socket.setSoTimeout(0); // block indefinitely
                byte[] buf = new byte[1024];
                DatagramPacket packet = new DatagramPacket(buf, buf.length);

                while (udpRunning.get()) {
                    try {
                        socket.receive(packet);
                        String msg = new String(packet.getData(), 0, packet.getLength(), "UTF-8").trim();
                        if (msg.startsWith(UDP_PREFIX)) {
                            String payload = msg.substring(UDP_PREFIX.length()).trim();
                            String[] parts = payload.split("\\|", 4);
                            String url = parts[0].trim();
                            String discoveredSsid = "";
                            String discoveredHsUrl = "";
                            boolean discoveredCapable = hostHotspotCapable;
                            boolean discoveredActive = false;

                            if (parts.length >= 3) {
                                try {
                                    if (!parts[1].isEmpty()) {
                                        discoveredSsid = new String(Base64.decode(parts[1], Base64.DEFAULT), StandardCharsets.UTF_8).trim();
                                    }
                                    discoveredHsUrl = parts[2].trim();
                                } catch (Exception ignored) {}
                            }
                            if (parts.length >= 4) {
                                String flags = parts[3].trim();
                                discoveredCapable = flags.startsWith("1");
                                discoveredActive = flags.endsWith(":1");
                                applyHostCapabilityState(discoveredCapable, discoveredActive);
                                runOnUiThread(this::updateOfflineSwitchButton);
                            }
                            if (discoveredCapable && !discoveredSsid.isEmpty()) {
                                saveHotspotConfig(discoveredSsid, discoveredHsUrl);
                            }
                            if (!isUrlOnHotspotHost(url)) {
                                saveLanUrl(url);
                            }
                            if (url.startsWith("http://") || url.startsWith("https://")) {
                                if (preferWifiMode && isUrlOnHotspotHost(url)) {
                                    continue; // User explicitly chose Wi-Fi; keep listening for router Wi-Fi broadcast
                                }
                                final String finalUrl = url;
                                runOnUiThread(() -> autoConnectToDiscoveredTv(finalUrl));
                                break; // Stop after first matching discovery
                            }
                        }
                    } catch (Exception ignored) {}
                }
            } catch (Exception e) {
                // Could not bind UDP port — silently fail
            } finally {
                udpListenerSocket = null;
            }
            udpRunning.set(false);
        });
        udpThread.setDaemon(true);
        udpThread.start();
    }

    private void stopUdpDiscovery() {
        udpRunning.set(false);
        try { if (udpListenerSocket != null) udpListenerSocket.close(); } catch (Exception ignored) {}
        if (udpThread != null) {
            udpThread.interrupt();
            udpThread = null;
        }
    }

    private void autoConnectToDiscoveredTv(String url) {
        if (webView.getVisibility() == View.VISIBLE) return;
        if (preferWifiMode && isUrlOnHotspotHost(url)) {
            startUdpDiscovery();
            return;
        }
        triggerHaptic(60, "medium");
        connectToTv(url);
    }

    // ── PC Mobile Hotspot Preference & Wi-Fi Switch ───────────────────────────

    private static final class HostHotspotInfo {
        boolean capable;
        boolean active;
        String ssid = "";
        String pass = "";
        String hotspotUrl = "";
        String lanUrl = "";
    }

    private void applyHostCapabilityState(boolean capable, boolean active) {
        hostHotspotCapable = capable;
        hostHotspotActive = active;
        preferences.edit().putBoolean(KEY_HOTSPOT_CAPABLE, capable).apply();
        if (!capable) {
            preferences.edit()
                    .remove(KEY_HOTSPOT_SSID)
                    .remove(KEY_HOTSPOT_PASS)
                    .remove(KEY_HOTSPOT_HOST)
                    .apply();
            syncHotspotSuggestion(false, null, null);
        }
    }

    private void saveHotspotConfig(String ssid, String hostUrl) {
        if (ssid == null || ssid.trim().isEmpty()) return;
        SharedPreferences.Editor ed = preferences.edit()
                .putString(KEY_HOTSPOT_SSID, ssid.trim());
        if (hostUrl != null && !hostUrl.trim().isEmpty()) {
            ed.putString(KEY_HOTSPOT_HOST, hostUrl.trim());
        }
        ed.apply();
    }

    private WifiNetworkSuggestion buildHotspotSuggestion(String ssid, String pass) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q || ssid == null || ssid.trim().isEmpty()) {
            return null;
        }
        WifiNetworkSuggestion.Builder b = new WifiNetworkSuggestion.Builder()
                .setSsid(ssid.trim())
                .setIsAppInteractionRequired(false)
                .setIsMetered(false)
                .setUntrusted(false)
                .setPriority(100);
        if (pass != null && !pass.isEmpty()) {
            b.setWpa2Passphrase(pass);
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            b.setIsInitialAutojoinEnabled(true);
            b.setCredentialSharedWithUser(true);
        }
        return b.build();
    }

    private void syncHotspotSuggestion(boolean enable, String ssid, String pass) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) return;
        try {
            WifiManager wifiManager = (WifiManager) getApplicationContext().getSystemService(Context.WIFI_SERVICE);
            if (wifiManager == null) return;
            wifiManager.removeNetworkSuggestions(Collections.emptyList());
            if (!enable || ssid == null || ssid.trim().isEmpty()) return;
            WifiNetworkSuggestion suggestion = buildHotspotSuggestion(ssid, pass);
            if (suggestion != null) {
                wifiManager.addNetworkSuggestions(Collections.singletonList(suggestion));
            }
        } catch (Exception ignored) {}
    }

    private boolean launchAddHotspotNetwork(String ssid, String pass) {
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R || ssid == null || ssid.trim().isEmpty()) {
            return false;
        }
        try {
            WifiNetworkSuggestion suggestion = buildHotspotSuggestion(ssid, pass);
            if (suggestion == null) return false;
            ArrayList<WifiNetworkSuggestion> list = new ArrayList<>();
            list.add(suggestion);
            Intent intent = new Intent(Settings.ACTION_WIFI_ADD_NETWORKS);
            intent.putParcelableArrayListExtra(Settings.EXTRA_WIFI_NETWORK_LIST, list);
            pendingAddHotspotSsid = ssid.trim();
            wifiAddNetworksLauncher.launch(intent);
            return true;
        } catch (Exception ignored) {
            pendingAddHotspotSsid = "";
            return false;
        }
    }

    private void registerWifiObserver() {
        if (connectivityManager == null || Build.VERSION.SDK_INT < Build.VERSION_CODES.N) return;
        try {
            NetworkRequest req = new NetworkRequest.Builder()
                    .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                    .build();
            wifiObserverCallback = new ConnectivityManager.NetworkCallback() {
                @Override
                public void onAvailable(@NonNull Network network) {
                    handleOsWifiChanged(network);
                }

                @Override
                public void onLinkPropertiesChanged(@NonNull Network network, @NonNull LinkProperties linkProperties) {
                    handleOsWifiChanged(network);
                }
            };
            connectivityManager.registerNetworkCallback(req, wifiObserverCallback);
        } catch (Exception ignored) {}
    }

    private void unregisterWifiObserver() {
        if (connectivityManager != null && wifiObserverCallback != null) {
            try { connectivityManager.unregisterNetworkCallback(wifiObserverCallback); } catch (Exception ignored) {}
            wifiObserverCallback = null;
        }
    }

    private void handleOsWifiChanged(Network network) {
        if (network == null || isFinishing()) return;
        final boolean netOnHotspot = isNetworkOnHotspot(network);
        runOnUiThread(() -> {
            if (netOnHotspot) {
                preferWifiMode = false;
                updateOfflineSwitchButton();
                updateRemoteHotspotBadge();
                if (!isUrlOnHotspotHost(currentConnectedUrl)) {
                    final String hsUrl = getEffectiveHotspotUrl();
                    new Thread(() -> {
                        for (int i = 0; i < 3; i++) {
                            if (probeServerUrl(hsUrl, 1200)) {
                                runOnUiThread(() -> {
                                    if (!isUrlOnHotspotHost(currentConnectedUrl) && !isFinishing()) {
                                        connectToTv(hsUrl);
                                    }
                                });
                                return;
                            }
                            if (i < 2) {
                                try { Thread.sleep(350); } catch (InterruptedException ignored) { break; }
                            }
                        }
                    }).start();
                }
            } else {
                updateOfflineSwitchButton();
                updateRemoteHotspotBadge();
                if (isUrlOnHotspotHost(currentConnectedUrl)) {
                    String lanUrl = getSavedLanUrl();
                    if (!lanUrl.isEmpty()) {
                        new PingTvTask(false, null, true, this::tryLanThenDiscovery, 2).execute(lanUrl);
                    } else {
                        tryLanThenDiscovery();
                    }
                }
            }
        });
    }

    private void saveLanUrl(String url) {
        if (url == null) return;
        String trimmed = url.trim();
        if (trimmed.isEmpty() || isUrlOnHotspotHost(trimmed)) return;
        try {
            String host = new URL(trimmed).getHost();
            if (host == null || host.isEmpty() || "127.0.0.1".equals(host) || "localhost".equalsIgnoreCase(host)) {
                return;
            }
            preferences.edit().putString(KEY_LAN_URL, trimmed).apply();
        } catch (Exception ignored) {}
    }

    private String getSavedLanUrl() {
        String lan = preferences.getString(KEY_LAN_URL, "").trim();
        if (!lan.isEmpty() && !isUrlOnHotspotHost(lan)) return lan;
        String tv = preferences.getString(KEY_TV_URL, "").trim();
        if (!tv.isEmpty() && !isUrlOnHotspotHost(tv)) return tv;
        return "";
    }

    private String getEffectiveHotspotUrl() {
        String configured = preferences != null ? preferences.getString(KEY_HOTSPOT_HOST, "").trim() : "";
        return configured.isEmpty() ? DEFAULT_HOTSPOT_URL : configured;
    }

    private String getConfiguredHotspotIp() {
        try {
            return new URL(getEffectiveHotspotUrl()).getHost();
        } catch (Exception ignored) {
            return "192.168.137.1";
        }
    }

    private boolean isUrlOnHotspotHost(String url) {
        if (url == null || url.trim().isEmpty()) return false;
        try {
            String host = new URL(url.trim()).getHost();
            if (host == null || host.isEmpty()) return false;
            if (host.startsWith("192.168.137.")) return true;
            String configured = preferences != null ? preferences.getString(KEY_HOTSPOT_HOST, "").trim() : "";
            if (!configured.isEmpty()) {
                try {
                    String hsHost = new URL(configured).getHost();
                    if (host.equalsIgnoreCase(hsHost)) return true;
                } catch (Exception ignored) {}
            }
        } catch (Exception ignored) {}
        return false;
    }

    private boolean isNetworkOnHotspot(Network net) {
        if (net == null || connectivityManager == null) return false;
        try {
            LinkProperties lp = connectivityManager.getLinkProperties(net);
            if (lp != null) {
                String hsIp = getConfiguredHotspotIp();
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    InetAddress dhcp = lp.getDhcpServerAddress();
                    if (dhcp instanceof Inet4Address) {
                        String addr = dhcp.getHostAddress();
                        if (addr != null && (addr.startsWith("192.168.137.") || addr.equals(hsIp))) return true;
                    }
                }
                for (RouteInfo route : lp.getRoutes()) {
                    InetAddress gw = route.getGateway();
                    if (gw instanceof Inet4Address) {
                        String addr = gw.getHostAddress();
                        if (addr != null && (addr.startsWith("192.168.137.") || addr.equals(hsIp))) return true;
                    }
                }
                for (LinkAddress la : lp.getLinkAddresses()) {
                    InetAddress local = la.getAddress();
                    if (local instanceof Inet4Address) {
                        String addr = local.getHostAddress();
                        if (addr != null && addr.startsWith("192.168.137.")) return true;
                    }
                }
            }
        } catch (Exception ignored) {}
        return false;
    }

    private boolean isOsNetworkOnHotspot() {
        try {
            if (connectivityManager != null && Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                return isNetworkOnHotspot(connectivityManager.getActiveNetwork());
            }
        } catch (Exception ignored) {}
        return false;
    }

    private boolean isUsingHotspotConnection() {
        if (!hostHotspotCapable) return false;
        return isUrlOnHotspotHost(currentConnectedUrl) || isOsNetworkOnHotspot();
    }

    private HostHotspotInfo fetchHotspotInfoSync(String pageUrl, int timeoutMs) {
        HttpURLConnection conn = null;
        try {
            URL parsed = new URL(pageUrl);
            String base = parsed.getProtocol() + "://" + parsed.getHost() + (parsed.getPort() > 0 ? ":" + parsed.getPort() : "");
            URL infoUrl = new URL(base + "/api/info");
            conn = (HttpURLConnection) infoUrl.openConnection();
            conn.setConnectTimeout(timeoutMs);
            conn.setReadTimeout(timeoutMs);
            conn.setRequestMethod("GET");
            if (conn.getResponseCode() == HttpURLConnection.HTTP_OK) {
                StringBuilder sb = new StringBuilder();
                try (BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream(), StandardCharsets.UTF_8))) {
                    String line;
                    while ((line = br.readLine()) != null) sb.append(line);
                }
                JSONObject obj = new JSONObject(sb.toString());
                HostHotspotInfo info = new HostHotspotInfo();

                String lanIp = obj.optString("ip", "").trim();
                int lanPort = obj.optInt("port", 8765);
                if (!lanIp.isEmpty() && !"127.0.0.1".equals(lanIp)) {
                    String lan = "http://" + lanIp + ":" + lanPort;
                    if (!isUrlOnHotspotHost(lan)) {
                        info.lanUrl = lan;
                        saveLanUrl(lan);
                    }
                }

                info.ssid = obj.optString("hotspotSsid", "").trim();
                info.pass = obj.optString("hotspotPass", "");
                info.hotspotUrl = obj.optString("hotspotUrl", "").trim();
                info.capable = obj.optBoolean("hotspotCapable", !info.ssid.isEmpty());
                info.active = obj.optBoolean("hotspotActive", false);

                applyHostCapabilityState(info.capable, info.active);
                if (info.capable && !info.ssid.isEmpty()) {
                    SharedPreferences.Editor ed = preferences.edit()
                            .putString(KEY_HOTSPOT_SSID, info.ssid);
                    if (!info.pass.isEmpty()) {
                        ed.putString(KEY_HOTSPOT_PASS, info.pass);
                    }
                    if (!info.hotspotUrl.isEmpty()) {
                        ed.putString(KEY_HOTSPOT_HOST, info.hotspotUrl);
                    }
                    ed.apply();
                }
                return info;
            }
        } catch (Exception ignored) {
        } finally {
            if (conn != null) conn.disconnect();
        }
        return null;
    }

    private void cancelDelayedHotspotRecheck() {
        if (delayedHotspotRecheckRunnable != null) {
            uiHandler.removeCallbacks(delayedHotspotRecheckRunnable);
            delayedHotspotRecheckRunnable = null;
        }
    }

    private void scheduleDelayedHotspotCheck(String pageUrl, int retriesLeft) {
        if (retriesLeft <= 0) return;
        cancelDelayedHotspotRecheck();
        delayedHotspotRecheckRunnable = () -> {
            delayedHotspotRecheckRunnable = null;
            if (preferWifiMode || isUsingHotspotConnection() || isFinishing()) return;
            fetchHotspotInfoFromServer(pageUrl, retriesLeft - 1);
        };
        uiHandler.postDelayed(delayedHotspotRecheckRunnable, 3500);
    }

    private void fetchHotspotInfoFromServer(String pageUrl) {
        fetchHotspotInfoFromServer(pageUrl, 3);
    }

    private void fetchHotspotInfoFromServer(String pageUrl, int retriesLeft) {
        new Thread(() -> {
            HostHotspotInfo info = fetchHotspotInfoSync(pageUrl, 3000);
            if (info == null) return;
            runOnUiThread(() -> {
                updateOfflineSwitchButton();
                updateRemoteHotspotBadge();
                if (!info.capable) {
                    cancelDelayedHotspotRecheck();
                    return;
                }

                if (!preferWifiMode && !info.ssid.isEmpty() && !info.pass.isEmpty()) {
                    syncHotspotSuggestion(true, info.ssid, info.pass);
                }

                if (!preferWifiMode && !isUsingHotspotConnection() && Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && !isFinishing()) {
                    if (info.active && !hotspotSwitchAttemptedThisLaunch) {
                        hotspotSwitchAttemptedThisLaunch = true;
                        String alreadyAdded = preferences.getString(KEY_ADDED_HOTSPOT_SSID, "");
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R
                                && !info.ssid.isEmpty() && !info.pass.isEmpty()
                                && !info.ssid.equals(alreadyAdded)) {
                            if (launchAddHotspotNetwork(info.ssid, info.pass)) {
                                return;
                            }
                        }
                        if (!info.ssid.isEmpty()) {
                            openAndroidWifiPanel(PANEL_HOTSPOT, "Select PC Hotspot \"" + info.ssid + "\" in Wi-Fi");
                        }
                    } else if (!info.active && retriesLeft > 0) {
                        scheduleDelayedHotspotCheck(pageUrl, retriesLeft);
                    }
                }
            });
        }).start();
    }

    private void launchQrScanner() {
        ScanOptions options = new ScanOptions();
        options.setDesiredBarcodeFormats(ScanOptions.QR_CODE);
        options.setPrompt("Scan the QR code shown on WindowsTV");
        options.setBeepEnabled(false);
        options.setOrientationLocked(true);
        qrScanLauncher.launch(options);
    }

    private void handleScannedQrPayload(String raw) {
        if (raw == null) return;
        String trimmed = raw.trim();
        if (trimmed.isEmpty()) return;

        if (trimmed.startsWith("PRAYAS_PAIR:")) {
            String body = trimmed.substring("PRAYAS_PAIR:".length());
            String[] parts = body.split("\\|", -1);
            String serverUrl = parts.length > 0 ? parts[0].trim() : "";
            String ssid = parts.length > 1 ? decodeBase64Utf8(parts[1].trim()) : "";
            String pass = parts.length > 2 ? decodeBase64Utf8(parts[2].trim()) : "";
            String hotspotUrl = parts.length > 3 ? parts[3].trim() : "";
            String flags = parts.length > 4 ? parts[4].trim() : "";

            boolean hotspotCapable = !ssid.isEmpty();
            boolean hotspotActive = "1".equals(flags) || flags.toLowerCase().contains("active");

            applyHostCapabilityState(hotspotCapable, hotspotActive);
            if (!serverUrl.isEmpty()) {
                saveLanUrl(serverUrl);
            }

            if (hotspotCapable) {
                saveHotspotConfig(ssid, hotspotUrl);
                syncHotspotSuggestion(true, ssid, pass);
                String targetHotspotUrl = !hotspotUrl.isEmpty() ? hotspotUrl : getEffectiveHotspotUrl();
                if (isOsNetworkOnHotspot() && !targetHotspotUrl.isEmpty()) {
                    connectToTv(targetHotspotUrl);
                } else if (!launchAddHotspotNetwork(ssid, pass)) {
                    openAndroidWifiPanel(PANEL_HOTSPOT, "Select " + ssid + " in Wi-Fi settings");
                }
            } else if (!serverUrl.isEmpty()) {
                connectToTv(serverUrl);
            } else {
                Toast.makeText(this, "QR code did not contain a valid server URL", Toast.LENGTH_SHORT).show();
            }
            return;
        }

        if (trimmed.startsWith("WIFI:")) {
            String ssid = extractWifiQrField(trimmed, "S");
            String pass = extractWifiQrField(trimmed, "P");
            if (!ssid.isEmpty()) {
                applyHostCapabilityState(true, true);
                saveHotspotConfig(ssid, getEffectiveHotspotUrl());
                syncHotspotSuggestion(true, ssid, pass);
                if (!launchAddHotspotNetwork(ssid, pass)) {
                    openAndroidWifiPanel(PANEL_HOTSPOT, "Select " + ssid + " in Wi-Fi settings");
                }
            } else {
                Toast.makeText(this, "Wi-Fi QR missing network name", Toast.LENGTH_SHORT).show();
            }
            return;
        }

        if (trimmed.startsWith("http://") || trimmed.startsWith("https://")) {
            saveLanUrl(trimmed);
            connectToTv(trimmed);
            return;
        }

        Toast.makeText(this, "Unrecognized QR code", Toast.LENGTH_SHORT).show();
    }

    private static String decodeBase64Utf8(String b64) {
        if (b64 == null || b64.isEmpty()) return "";
        try {
            byte[] decoded = android.util.Base64.decode(b64, android.util.Base64.DEFAULT);
            return new String(decoded, java.nio.charset.StandardCharsets.UTF_8);
        } catch (Exception e) {
            return "";
        }
    }

    private static String extractWifiQrField(String src, String key) {
        String prefix = key + ":";
        int idx = src.indexOf(";" + prefix);
        int start;
        if (idx >= 0) {
            start = idx + 1 + prefix.length();
        } else if (src.startsWith("WIFI:" + prefix)) {
            start = ("WIFI:" + prefix).length();
        } else {
            return "";
        }
        StringBuilder sb = new StringBuilder();
        boolean escaped = false;
        for (int i = start; i < src.length(); i++) {
            char c = src.charAt(i);
            if (escaped) {
                sb.append(c);
                escaped = false;
            } else if (c == '\\') {
                escaped = true;
            } else if (c == ';') {
                break;
            } else {
                sb.append(c);
            }
        }
        return sb.toString();
    }

    private void openAndroidWifiPanel(int mode, String toastHint) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            try {
                pendingWifiPanelMode = mode;
                if (toastHint != null && !toastHint.isEmpty()) {
                    Toast.makeText(this, toastHint, Toast.LENGTH_LONG).show();
                }
                startActivity(new Intent(Settings.Panel.ACTION_WIFI));
            } catch (Exception e) {
                pendingWifiPanelMode = PANEL_NONE;
                Toast.makeText(this, "Could not open Wi-Fi Panel", Toast.LENGTH_SHORT).show();
            }
        }
    }

    private void onConnectHotspotTapped(boolean forceEdit) {
        String savedSsid = preferences.getString(KEY_HOTSPOT_SSID, "").trim();
        String savedPass = preferences.getString(KEY_HOTSPOT_PASS, "");
        String savedHost = preferences.getString(KEY_HOTSPOT_HOST, "").trim();

        if (forceEdit) {
            showHotspotConfigDialog(savedSsid, savedPass, savedHost);
            return;
        }

        if (!hostHotspotCapable) {
            Toast.makeText(this, "Host device does not support Mobile Hotspot — using Wi-Fi", Toast.LENGTH_SHORT).show();
            tryLanThenDiscovery();
            return;
        }

        preferWifiMode = false;
        updateOfflineSwitchButton();

        if (isUsingHotspotConnection()) {
            updateRemoteHotspotBadge();
            if (webView.getVisibility() == View.VISIBLE) {
                Toast.makeText(this, "Connected via PC Hotspot", Toast.LENGTH_SHORT).show();
            } else {
                new PingTvTask(true, savedSsid.isEmpty() ? "PC Hotspot" : savedSsid, true, this::tryLanThenDiscovery, 4)
                        .execute(getEffectiveHotspotUrl());
            }
            return;
        }

        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.Q) {
            setStatusText("PC Hotspot API requires Android 10+; searching network...");
            startUdpDiscovery();
            return;
        }

        final String hsTarget = getEffectiveHotspotUrl();
        showLoading(true, "Checking PC Hotspot...");
        new Thread(() -> {
            if (probeServerUrl(hsTarget, 900)) {
                runOnUiThread(() -> connectToTv(hsTarget));
                return;
            }
            String lanUrl = getSavedLanUrl();
            if (!lanUrl.isEmpty()) {
                fetchHotspotInfoSync(lanUrl, 1200);
            }
            final String freshSsid = preferences.getString(KEY_HOTSPOT_SSID, "").trim();
            final String freshPass = preferences.getString(KEY_HOTSPOT_PASS, "");
            runOnUiThread(() -> {
                showLoading(false);
                if (!hostHotspotCapable) {
                    updateOfflineSwitchButton();
                    tryLanThenDiscovery();
                    return;
                }
                if (!freshSsid.isEmpty() && !freshPass.isEmpty()) {
                    syncHotspotSuggestion(true, freshSsid, freshPass);
                    String alreadyAdded = preferences.getString(KEY_ADDED_HOTSPOT_SSID, "");
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R && !freshSsid.equals(alreadyAdded)) {
                        if (launchAddHotspotNetwork(freshSsid, freshPass)) {
                            return;
                        }
                    }
                    openAndroidWifiPanel(PANEL_HOTSPOT, "Select PC Hotspot \"" + freshSsid + "\" in Wi-Fi");
                } else {
                    String hint = freshSsid.isEmpty()
                            ? "Select your PC Mobile Hotspot in Wi-Fi"
                            : "Select PC Hotspot \"" + freshSsid + "\" in Wi-Fi";
                    openAndroidWifiPanel(PANEL_HOTSPOT, hint);
                }
            });
        }).start();
    }

    private void switchToWifi() {
        preferWifiMode = true;
        cancelDelayedHotspotRecheck();
        syncHotspotSuggestion(false, null, null);
        updateOfflineSwitchButton();
        updateRemoteHotspotBadge();

        if (isOsNetworkOnHotspot()) {
            showOfflineForSwitch("Select your router Wi-Fi to switch");
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                openAndroidWifiPanel(PANEL_WIFI, "Select your router Wi-Fi");
            }
            return;
        }

        String lanUrl = getSavedLanUrl();
        if (!lanUrl.isEmpty()) {
            new PingTvTask(false, null, true, () ->
                    showOfflineForSwitch("Searching for TV Launcher on Wi-Fi..."),
                    2).execute(lanUrl);
        } else {
            showOfflineForSwitch("Searching for TV Launcher on Wi-Fi...");
        }
    }

    private void showOfflineForSwitch(String status) {
        try {
            if (webView != null) {
                webView.stopLoading();
                webView.loadUrl("about:blank");
                webView.setVisibility(View.GONE);
            }
        } catch (Exception ignored) {}
        currentConnectedUrl = "";
        playOfflineVideo();
        updateOfflineSwitchButton();
        showLoading(false);
        setStatusText(status);
        stopUdpDiscovery();
        startUdpDiscovery();
    }

    private void showHotspotConfigDialog(String currentSsid, String currentPass, String currentHost) {
        LinearLayout container = new LinearLayout(this);
        container.setOrientation(LinearLayout.VERTICAL);
        int pad = (int) (20 * getResources().getDisplayMetrics().density);
        container.setPadding(pad, pad / 2, pad, 0);

        final EditText etSsid = new EditText(this);
        etSsid.setHint("Windows Hotspot Name (SSID)");
        etSsid.setSingleLine(true);
        etSsid.setText(currentSsid);
        container.addView(etSsid);

        final EditText etPass = new EditText(this);
        etPass.setHint("Hotspot Password (optional if open)");
        etPass.setSingleLine(true);
        etPass.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        etPass.setText(currentPass);
        container.addView(etPass);

        final EditText etHost = new EditText(this);
        etHost.setHint("PC URL (blank = auto, e.g. " + DEFAULT_HOTSPOT_URL + ")");
        etHost.setSingleLine(true);
        etHost.setText(currentHost);
        container.addView(etHost);

        new AlertDialog.Builder(this)
                .setTitle("PC Hotspot Settings")
                .setMessage("Saved only on this device so Wi-Fi keeps full internet access.")
                .setView(container)
                .setPositiveButton("Save & Connect", (dialog, which) -> {
                    String ssid = etSsid.getText().toString().trim();
                    String pass = etPass.getText().toString();
                    String host = etHost.getText().toString().trim();
                    if (ssid.isEmpty()) {
                        Toast.makeText(this, "Hotspot SSID is required", Toast.LENGTH_SHORT).show();
                        return;
                    }
                    if (!host.isEmpty() && !host.startsWith("http://") && !host.startsWith("https://")) {
                        host = "http://" + host;
                    }
                    preferences.edit()
                            .putString(KEY_HOTSPOT_SSID, ssid)
                            .putString(KEY_HOTSPOT_PASS, pass)
                            .putString(KEY_HOTSPOT_HOST, host)
                            .remove(KEY_ADDED_HOTSPOT_SSID)
                            .apply();
                    preferWifiMode = false;
                    syncHotspotSuggestion(true, ssid, pass);
                    onConnectHotspotTapped(false);
                })
                .setNegativeButton("Cancel", null)
                .show();
    }

    private void updateRemoteHotspotBadge() {
        if (webView != null && webView.getVisibility() == View.VISIBLE) {
            boolean onHotspot = isUsingHotspotConnection();
            String ssid = preferences.getString(KEY_HOTSPOT_SSID, "");
            String js = "if (window.updateHotspotUI) window.updateHotspotUI("
                    + onHotspot + ", "
                    + JSONObject.quote(ssid != null ? ssid : "") + ", "
                    + hostHotspotCapable + ");";
            webView.evaluateJavascript(js, null);
        }
    }

    // ── Connection ─────────────────────────────────────────────────────────────

    private void connectToTv(String url) {
        if (webView != null && webView.getVisibility() == View.VISIBLE && url != null && url.equals(currentConnectedUrl)) {
            webView.evaluateJavascript("if (window.ensureWebSocketConnected) window.ensureWebSocketConnected();", null);
            updateRemoteHotspotBadge();
            return;
        }
        currentConnectedUrl = url;
        if (webView == null || webView.getVisibility() != View.VISIBLE) {
            setStatusText("Linking to WindowsTV...");
        }

        // Resolve target IP for instant raw UDP transmission (< 1ms)
        udpExecutor.execute(() -> {
            try {
                URL parsedUrl = new URL(url);
                tvServerAddress = InetAddress.getByName(parsedUrl.getHost());
                tvServerPort = parsedUrl.getPort() > 0 ? parsedUrl.getPort() : 8765;
                if (udpSenderSocket == null || udpSenderSocket.isClosed()) {
                    udpSenderSocket = new DatagramSocket();
                }
            } catch (Exception ignored) {}
        });

        // Persist for future launches — next time we open app, it reconnects instantly
        SharedPreferences.Editor editor = preferences.edit();
        editor.putString(KEY_TV_URL, url);
        editor.apply();
        saveLanUrl(url);

        runOnUiThread(() -> webView.loadUrl(url));
    }

    public void sendUdpCommand(String msg) {
        if (msg == null || msg.isEmpty() || tvServerAddress == null) return;
        udpExecutor.execute(() -> {
            try {
                if (udpSenderSocket == null || udpSenderSocket.isClosed()) {
                    udpSenderSocket = new DatagramSocket();
                }
                byte[] data = msg.getBytes(StandardCharsets.UTF_8);
                DatagramPacket packet = new DatagramPacket(data, data.length, tvServerAddress, tvServerPort);
                udpSenderSocket.send(packet);
            } catch (Exception ignored) {}
        });
    }

    /** Clears saved pairing so the user can switch to a different TV. */
    private void forgetAndReset() {
        triggerHaptic(80, "heavy");
        preferences.edit().remove(KEY_TV_URL).remove(KEY_LAN_URL).apply();

        webView.stopLoading();
        webView.loadUrl("about:blank");
        webView.setVisibility(View.GONE);
        playOfflineVideo();
        showLoading(false);
        currentConnectedUrl = "";
        setStatusText(preferWifiMode
                ? "Searching for TV Launcher on Wi-Fi..."
                : "Connecting via PC Hotspot...");

        stopUdpDiscovery();
        startUdpDiscovery();
    }

    private void handleLoadError(String message) {
        showLoading(false);
        webView.setVisibility(View.GONE);
        playOfflineVideo();
        if (message != null && !message.isEmpty()) {
            setStatusText(message);
        }
        startUdpDiscovery(); // Retry discovery after error
    }

    // ── UI Helpers ─────────────────────────────────────────────────────────────

    private void setStatusText(String text) {
        if (tvStatus != null && text != null) {
            tvStatus.setText(text);
        }
    }

    private void showLoading(boolean show) {
        showLoading(show, "Linking to WindowsTV...");
    }

    private void showLoading(boolean show, String message) {
        if (tvLoadingStatus != null && message != null) {
            tvLoadingStatus.setText(message);
        }
        loadingOverlay.setVisibility(show ? View.VISIBLE : View.GONE);
    }

    private void triggerHaptic(int durationMs) {
        triggerHaptic(durationMs, "medium");
    }

    public void triggerHaptic(int durationMs, String style) {
        int ms = durationMs > 0 ? durationMs : 70;
        if ("heavy".equalsIgnoreCase(style)) {
            ms = 130;
        } else if ("medium".equalsIgnoreCase(style)) {
            ms = 90;
        } else if ("light".equalsIgnoreCase(style) || "tick".equalsIgnoreCase(style)) {
            ms = 70;
        } else if ("double".equalsIgnoreCase(style)) {
            ms = 80;
        }

        final int finalMs = ms;

        runOnUiThread(() -> {
            try {
                // 1. Hardware View feedback
                if (webView != null) {
                    webView.performHapticFeedback(
                            HapticFeedbackConstants.KEYBOARD_TAP,
                            HapticFeedbackConstants.FLAG_IGNORE_GLOBAL_SETTING | HapticFeedbackConstants.FLAG_IGNORE_VIEW_SETTING
                    );
                }

                // 2. Physical Vibrator Motor
                Vibrator vibrator = null;
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.S) {
                    VibratorManager vm = (VibratorManager) getSystemService(Context.VIBRATOR_MANAGER_SERVICE);
                    if (vm != null) {
                        vibrator = vm.getDefaultVibrator();
                    }
                }
                if (vibrator == null) {
                    vibrator = (Vibrator) getSystemService(Context.VIBRATOR_SERVICE);
                }

                if (vibrator != null && vibrator.hasVibrator()) {
                    if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                        AudioAttributes audioAttributes = new AudioAttributes.Builder()
                                .setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION)
                                .setUsage(AudioAttributes.USAGE_ALARM)
                                .build();
                        VibrationEffect effect = VibrationEffect.createOneShot(finalMs, VibrationEffect.DEFAULT_AMPLITUDE);
                        vibrator.vibrate(effect, audioAttributes);
                    } else {
                        vibrator.vibrate(finalMs);
                    }
                }
            } catch (Exception e) {
                Log.e("Haptics", "Vibration failed: " + e.getMessage(), e);
            }
        });
    }

    @Override
    public void onBackPressed() {
        if (webView.getVisibility() == View.VISIBLE && webView.canGoBack()) {
            webView.goBack();
        } else {
            super.onBackPressed();
        }
    }

    // ── Background Ping Task ──────────────────────────────────────────────────

    private class PingTvTask extends AsyncTask<String, Void, Boolean> {
        private String targetUrl;
        private final boolean isHotspotAttempt;
        private final String hotspotSsid;
        private final boolean silentOnFailure;
        private final Runnable onFailureAction;
        private final int maxAttempts;

        PingTvTask() {
            this(false, null, true, null, 1);
        }

        PingTvTask(boolean isHotspotAttempt, String hotspotSsid, boolean silentOnFailure, Runnable onFailureAction, int maxAttempts) {
            this.isHotspotAttempt = isHotspotAttempt;
            this.hotspotSsid = hotspotSsid;
            this.silentOnFailure = silentOnFailure;
            this.onFailureAction = onFailureAction;
            this.maxAttempts = Math.max(1, maxAttempts);
        }

        @Override
        protected void onPreExecute() {
            if (webView == null || webView.getVisibility() != View.VISIBLE) {
                setStatusText(isHotspotAttempt
                        ? "Connecting via PC Hotspot..."
                        : (preferWifiMode ? "Switching to Wi-Fi..." : "Linking to WindowsTV..."));
            }
        }

        @Override
        protected Boolean doInBackground(String... urls) {
            targetUrl = urls[0];
            for (int i = 0; i < maxAttempts; i++) {
                if (probeServerUrl(targetUrl, isHotspotAttempt ? 2500 : 1800)) {
                    return true;
                }
                if (i + 1 < maxAttempts) {
                    try { Thread.sleep(500); } catch (InterruptedException ignored) { break; }
                }
            }
            return false;
        }

        @Override
        protected void onPostExecute(Boolean success) {
            showLoading(false);
            if (success) {
                connectToTv(targetUrl);
            } else {
                if (isHotspotAttempt && !silentOnFailure) {
                    setStatusText("Connected to " + hotspotSsid + " — waiting for PC server...");
                    Toast.makeText(MainActivity.this,
                            "Joined \"" + hotspotSsid + "\", but PC remote server at " + targetUrl + " did not respond yet.",
                            Toast.LENGTH_LONG).show();
                }
                if (onFailureAction != null) {
                    onFailureAction.run();
                } else {
                    startUdpDiscovery();
                }
            }
        }
    }

    // ── JavaScript Interface for Android Haptics & Network Switching ───────────
    public class WebAppInterface {
        Context mContext;

        WebAppInterface(Context c) {
            mContext = c;
        }

        @JavascriptInterface
        public void haptic(String type) {
            final int duration;
            if ("heavy".equalsIgnoreCase(type)) {
                duration = 100;
            } else if ("medium".equalsIgnoreCase(type)) {
                duration = 65;
            } else if ("tick".equalsIgnoreCase(type) || "light".equalsIgnoreCase(type)) {
                duration = 50;
            } else if ("double".equalsIgnoreCase(type)) {
                duration = 60;
            } else {
                duration = 50;
            }
            // Run vibration on UI thread to avoid threading issues
            runOnUiThread(() -> triggerHaptic(duration, type));
        }

        @JavascriptInterface
        public void vibrate(int dur) {
            runOnUiThread(() -> triggerHaptic(dur > 0 ? dur : 50, "medium"));
        }

        @JavascriptInterface
        public void onHotspotInfoFromWs(String jsonPayload) {
            if (jsonPayload == null || jsonPayload.trim().isEmpty()) return;
            try {
                JSONObject obj = new JSONObject(jsonPayload);
                boolean cap = obj.optBoolean("hotspotCapable", false);
                boolean act = obj.optBoolean("hotspotActive", false);
                String ssid = obj.optString("hotspotSsid", "").trim();
                String pass = obj.optString("hotspotPass", "");
                String hsUrl = obj.optString("hotspotUrl", "").trim();
                String lanIp = obj.optString("ip", "").trim();
                int lanPort = obj.optInt("port", 8765);

                runOnUiThread(() -> {
                    if (!lanIp.isEmpty() && !"127.0.0.1".equals(lanIp)) {
                        String lan = "http://" + lanIp + ":" + lanPort;
                        if (!isUrlOnHotspotHost(lan)) {
                            saveLanUrl(lan);
                        }
                    }
                    applyHostCapabilityState(cap || act, act);
                    if (cap && !ssid.isEmpty()) {
                        saveHotspotConfig(ssid, hsUrl);
                        if (!pass.isEmpty()) {
                            preferences.edit().putString(KEY_HOTSPOT_PASS, pass).apply();
                            if (!preferWifiMode) {
                                syncHotspotSuggestion(true, ssid, pass);
                            }
                        }
                    }
                    updateRemoteHotspotBadge();
                });
            } catch (Exception ignored) {}
        }

        @JavascriptInterface
        public void vibrate() {
            runOnUiThread(() -> triggerHaptic(50, "click"));
        }

        @JavascriptInterface
        public void sendFastCommand(String cmd) {
            if (cmd != null && !cmd.isEmpty()) {
                if (!cmd.startsWith("cmd:") && !cmd.startsWith("mousemove:") && !cmd.startsWith("type:")) {
                    sendUdpCommand("cmd:" + cmd);
                } else {
                    sendUdpCommand(cmd);
                }
            }
        }

        @JavascriptInterface
        public void connectToHotspot() {
            runOnUiThread(() -> {
                preferWifiMode = false;
                onConnectHotspotTapped(false);
            });
        }

        @JavascriptInterface
        public void switchToWifi() {
            runOnUiThread(() -> MainActivity.this.switchToWifi());
        }

        @JavascriptInterface
        public boolean isUsingHotspot() {
            return isUsingHotspotConnection();
        }

        @JavascriptInterface
        public boolean isHotspotCapable() {
            return hostHotspotCapable;
        }

        @JavascriptInterface
        public String getHotspotSsid() {
            return preferences.getString(KEY_HOTSPOT_SSID, "");
        }
    }
}

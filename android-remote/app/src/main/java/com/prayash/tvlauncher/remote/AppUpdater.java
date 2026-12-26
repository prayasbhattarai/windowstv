package com.prayash.tvlauncher.remote;

import android.app.Activity;
import android.app.AlertDialog;
import android.app.ProgressDialog;
import android.content.Intent;
import android.content.pm.PackageInfo;
import android.net.Uri;
import android.os.Build;
import android.os.Handler;
import android.os.Looper;
import android.provider.Settings;
import android.widget.Toast;

import androidx.core.content.FileProvider;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.net.HttpURLConnection;
import java.net.URL;

public final class AppUpdater {

    private static final String LATEST_RELEASE_API =
            "https://api.github.com/repos/prayasbhattarai/websocket-roRemote/releases/latest";

    private static boolean checkedThisSession = false;
    private static File pendingInstallApk = null;

    private AppUpdater() {}

    public static void checkOnLaunch(final Activity activity) {
        if (activity == null || checkedThisSession) return;
        checkedThisSession = true;

        new Handler(Looper.getMainLooper()).postDelayed(() -> {
            if (activity.isFinishing()) return;
            checkNow(activity, true);
        }, 3000);
    }

    public static void resumePendingInstallIfPermitted(final Activity activity) {
        if (activity == null || pendingInstallApk == null || !pendingInstallApk.exists()) return;
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O &&
                !activity.getPackageManager().canRequestPackageInstalls()) {
            return;
        }
        File apk = pendingInstallApk;
        pendingInstallApk = null;
        launchApkInstaller(activity, apk);
    }

    public static void checkNow(final Activity activity, final boolean silentIfUpToDate) {
        new Thread(() -> {
            HttpURLConnection conn = null;
            try {
                URL url = new URL(LATEST_RELEASE_API);
                conn = (HttpURLConnection) url.openConnection();
                conn.setRequestMethod("GET");
                conn.setConnectTimeout(8000);
                conn.setReadTimeout(8000);
                conn.setRequestProperty("Accept", "application/vnd.github+json");
                conn.setRequestProperty("User-Agent", "WindowsTV-Remote-Android");

                if (conn.getResponseCode() != 200) return;

                StringBuilder sb = new StringBuilder();
                try (BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream()))) {
                    String line;
                    while ((line = br.readLine()) != null) sb.append(line);
                }

                JSONObject json = new JSONObject(sb.toString());
                if (json.optBoolean("draft", false) || json.optBoolean("prerelease", false)) return;

                String tag = json.optString("tag_name", "").trim();
                String latestVer = normalizeVersion(tag);
                String currentVer = getCurrentVersionName(activity);

                if (latestVer.isEmpty() || compareVersions(latestVer, currentVer) <= 0) {
                    if (!silentIfUpToDate) {
                        runOnUi(activity, () -> Toast.makeText(
                                activity, "Windows TV Remote is up to date (v" + currentVer + ")", Toast.LENGTH_SHORT).show());
                    }
                    return;
                }

                String apkUrl = null;
                JSONArray assets = json.optJSONArray("assets");
                if (assets != null) {
                    for (int i = 0; i < assets.length(); i++) {
                        JSONObject asset = assets.optJSONObject(i);
                        if (asset == null) continue;
                        String name = asset.optString("name", "");
                        if (name.toLowerCase().endsWith(".apk")) {
                            apkUrl = asset.optString("browser_download_url", "");
                            break;
                        }
                    }
                }
                if (apkUrl == null || apkUrl.isEmpty()) return;

                final String finalApkUrl = apkUrl;
                final String notes = json.optString("body", "").trim();

                runOnUi(activity, () -> showUpdatePrompt(activity, currentVer, latestVer, notes, finalApkUrl));
            } catch (Exception ignored) {
                // Silent fail when offline or on PC hotspot without internet
            } finally {
                if (conn != null) conn.disconnect();
            }
        }).start();
    }

    private static void showUpdatePrompt(
            final Activity activity,
            final String currentVer,
            final String latestVer,
            final String notes,
            final String apkUrl) {
        if (activity.isFinishing()) return;

        String message = "A new version of Windows TV Remote is available.\n\n"
                + "Installed: v" + currentVer + "\n"
                + "Latest: v" + latestVer;
        if (!notes.isEmpty()) {
            message += "\n\n" + notes;
        }

        new AlertDialog.Builder(activity)
                .setTitle("Update Available")
                .setMessage(message)
                .setPositiveButton("Update Now", (dialog, which) -> downloadAndInstall(activity, latestVer, apkUrl))
                .setNegativeButton("Later", null)
                .show();
    }

    private static void downloadAndInstall(final Activity activity, final String latestVer, final String apkUrl) {
        final ProgressDialog progress = new ProgressDialog(activity);
        progress.setTitle("Updating Windows TV Remote");
        progress.setMessage("Downloading v" + latestVer + "...");
        progress.setProgressStyle(ProgressDialog.STYLE_HORIZONTAL);
        progress.setMax(100);
        progress.setProgress(0);
        progress.setCancelable(false);
        progress.show();

        new Thread(() -> {
            HttpURLConnection conn = null;
            try {
                URL url = new URL(apkUrl);
                conn = (HttpURLConnection) url.openConnection();
                conn.setInstanceFollowRedirects(true);
                conn.setConnectTimeout(15000);
                conn.setReadTimeout(30000);
                conn.setRequestProperty("User-Agent", "WindowsTV-Remote-Android");

                int code = conn.getResponseCode();
                if (code < 200 || code >= 300) {
                    throw new RuntimeException("HTTP " + code);
                }

                int totalLen = conn.getContentLength();
                File updateDir = new File(activity.getCacheDir(), "updates");
                if (!updateDir.exists()) updateDir.mkdirs();
                File apkFile = new File(updateDir, "remote-update.apk");

                try (InputStream in = conn.getInputStream();
                     FileOutputStream out = new FileOutputStream(apkFile)) {
                    byte[] buf = new byte[16384];
                    long downloaded = 0;
                    int read;
                    int lastPct = -1;
                    while ((read = in.read(buf)) != -1) {
                        out.write(buf, 0, read);
                        downloaded += read;
                        if (totalLen > 0) {
                            int pct = (int) Math.min(100, (downloaded * 100L) / totalLen);
                            if (pct != lastPct) {
                                lastPct = pct;
                                runOnUi(activity, () -> progress.setProgress(pct));
                            }
                        }
                    }
                    out.flush();
                }

                runOnUi(activity, () -> {
                    if (progress.isShowing()) progress.dismiss();
                    installApkOrRequestPermission(activity, apkFile);
                });
            } catch (Exception e) {
                runOnUi(activity, () -> {
                    if (progress.isShowing()) progress.dismiss();
                    Toast.makeText(activity, "Update download failed: " + e.getMessage(), Toast.LENGTH_LONG).show();
                });
            } finally {
                if (conn != null) conn.disconnect();
            }
        }).start();
    }

    private static void installApkOrRequestPermission(final Activity activity, final File apkFile) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O &&
                !activity.getPackageManager().canRequestPackageInstalls()) {
            pendingInstallApk = apkFile;
            new AlertDialog.Builder(activity)
                    .setTitle("Allow App Installs")
                    .setMessage("To install updates automatically, allow Windows TV Remote to install unknown apps, then press Back.")
                    .setPositiveButton("Open Settings", (d, w) -> {
                        Intent intent = new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                                Uri.parse("package:" + activity.getPackageName()));
                        activity.startActivity(intent);
                    })
                    .setNegativeButton("Cancel", (d, w) -> pendingInstallApk = null)
                    .show();
            return;
        }
        launchApkInstaller(activity, apkFile);
    }

    private static void launchApkInstaller(final Activity activity, final File apkFile) {
        try {
            Uri apkUri = FileProvider.getUriForFile(
                    activity,
                    activity.getPackageName() + ".fileprovider",
                    apkFile);
            Intent installIntent = new Intent(Intent.ACTION_VIEW);
            installIntent.setDataAndType(apkUri, "application/vnd.android.package-archive");
            installIntent.addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION | Intent.FLAG_ACTIVITY_NEW_TASK);
            activity.startActivity(installIntent);
        } catch (Exception e) {
            Toast.makeText(activity, "Unable to open installer: " + e.getMessage(), Toast.LENGTH_LONG).show();
        }
    }

    private static String getCurrentVersionName(Activity activity) {
        try {
            PackageInfo pi = activity.getPackageManager().getPackageInfo(activity.getPackageName(), 0);
            return normalizeVersion(pi.versionName != null ? pi.versionName : "1.0");
        } catch (Exception e) {
            return "1.0";
        }
    }

    private static String normalizeVersion(String v) {
        if (v == null) return "";
        v = v.trim();
        if (v.startsWith("v") || v.startsWith("V")) v = v.substring(1);
        int dash = v.indexOf('-');
        if (dash > 0) v = v.substring(0, dash);
        return v;
    }

    private static int compareVersions(String a, String b) {
        String[] pa = a.split("\\.");
        String[] pb = b.split("\\.");
        int len = Math.max(pa.length, pb.length);
        for (int i = 0; i < len; i++) {
            int va = i < pa.length ? parseIntSafe(pa[i]) : 0;
            int vb = i < pb.length ? parseIntSafe(pb[i]) : 0;
            if (va != vb) return Integer.compare(va, vb);
        }
        return 0;
    }

    private static int parseIntSafe(String s) {
        try {
            return Integer.parseInt(s.replaceAll("[^0-9]", ""));
        } catch (Exception e) {
            return 0;
        }
    }

    private static void runOnUi(Activity activity, Runnable r) {
        if (activity == null || activity.isFinishing()) return;
        activity.runOnUiThread(() -> {
            if (!activity.isFinishing()) r.run();
        });
    }
}

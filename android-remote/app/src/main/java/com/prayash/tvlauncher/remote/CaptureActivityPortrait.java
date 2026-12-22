package com.prayash.tvlauncher.remote;

import android.content.pm.ActivityInfo;
import android.os.Bundle;

import com.journeyapps.barcodescanner.CaptureActivity;

/**
 * Portrait-mode QR scanner activity.
 *
 * In zxing-android-embedded 4.3.0, the built-in CaptureActivity runs in landscape
 * and its camera preview is rotated 90° when the phone is held upright — causing
 * the decode engine to see rotated images that don't match the QR pattern.
 *
 * This subclass forces portrait orientation so:
 *  • The camera preview aligns with the phone's natural upright position
 *  • QR codes displayed vertically on a TV screen decode correctly
 *  • No awkward landscape-only rotation is required from the user
 *
 * Usage (in MainActivity):
 *   integrator.setCaptureActivity(CaptureActivityPortrait.class);
 *
 * Must be declared in AndroidManifest.xml with:
 *   android:screenOrientation="portrait"
 */
public class CaptureActivityPortrait extends CaptureActivity {
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        // Lock to portrait before the activity fully creates,
        // so the camera preview initialises in the correct orientation.
        setRequestedOrientation(ActivityInfo.SCREEN_ORIENTATION_PORTRAIT);
        super.onCreate(savedInstanceState);
    }
}

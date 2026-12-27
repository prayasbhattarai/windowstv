# Privacy Policy for WindowsTV

**Effective Date:** December 27, 2026  
**Developer:** Prayas Bhattarai  
**Contact:** prayasqwertt@gmail.com  
**Repository:** https://github.com/prayasbhattarai/windowstv

---

## 1. Overview
**WindowsTV** (and its companion **Windows TV Remote** app) is a desktop TV-style launcher and local remote-control utility for Windows. We respect your privacy and collect only the minimum information needed to provide core features.

## 2. Information Stored Locally on Your Device
WindowsTV stores the following data **locally** on your PC (in `%LocalAppData%\WindowsTV\UserData\`):
- **Profiles & Preferences:** Profile names, profile pictures, custom wallpapers, pinned/recent apps, theme, zoom, and launcher settings.
- **Profile Lock Passwords:** Stored locally as salted SHA-256 hashes (never in plain text).
- **Logs:** Local launch and crash diagnostic logs (`tvkk_launch.log`, `crash.log`) used solely for troubleshooting on your device.

This local data never leaves your PC unless you explicitly export or delete it.

## 3. Google Sign-In (Firebase Authentication)
WindowsTV offers an optional **WindowsTV Account** sign-in via **Google / Firebase Authentication** for profile password recovery:
- When you sign in with Google, we receive your **Google user ID (`uid`)**, **email address**, **display name**, and **profile photo URL** from Google/Firebase.
- This information is stored locally in `firebase_account.json` and used **only** to display your signed-in account and verify your identity if you use **Forgot Password** to reset a locked profile.
- We do **not** sell, rent, or share your Google account information with third parties, and we do **not** access your Gmail messages, contacts, Drive, or other Google services.

## 4. Network & Local Remote Control
- **Local Network / Hotspot:** WindowsTV runs a local HTTP, WebSocket, and UDP discovery server on your local Wi-Fi or PC Mobile Hotspot so **Windows TV Remote** can control your PC. All remote commands stay on your local network.
- **Software Updates & Game Mode:** WindowsTV connects to **GitHub Releases** (`github.com`) to check for and download WindowsTV updates (via Velopack) and, if you choose **Add Game Mode**, to download Playnite from its official GitHub repository.

## 5. Third-Party Services
- **Google / Firebase Authentication:** Governed by [Google's Privacy Policy](https://policies.google.com/privacy).
- **GitHub Releases:** Used to host application updates. Governed by [GitHub's Privacy Statement](https://docs.github.com/en/site-privacy/privacy-statement).

## 6. Analytics, Ads, and Tracking
WindowsTV does **not** include third-party advertising, behavioral tracking, or usage analytics.

## 7. Data Deletion & Your Choices
- You can sign out of your WindowsTV Google Account at any time from **Profile → Sign Out**, which deletes the local `firebase_account.json` session.
- You can remove any custom profile, password, or wallpaper directly in the app, or use **Factory Reset** / uninstall WindowsTV and delete `%LocalAppData%\WindowsTV\`.

## 8. Children's Privacy
WindowsTV is a general-purpose utility and is not directed at children under 13.

## 9. Changes to This Policy
We may update this Privacy Policy from time to time. Updates will be posted in this document with a revised effective date.

## 10. Contact
If you have questions about this Privacy Policy, contact **prayasqwertt@gmail.com** or open an issue at https://github.com/prayasbhattarai/windowstv.

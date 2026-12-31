# GFC TV Display (Android TV / Google TV Kiosk)

Free, lightweight fullscreen kiosk app for **onn 4K Pro / Google TV / Android TV**.

## Features
- **Guaranteed 24/7 awake:** Uses native Android `FLAG_KEEP_SCREEN_ON` (no hidden video/audio hack needed).
- **Auto-starts on boot:** Automatically relaunches your `/display` board after any power outage or reboot.
- **True fullscreen:** No browser bars, tabs, popups, or "press OK to unmute" prompt.
- **Auto-recovers:** Retries every 10 seconds if the server restarts or the network blips.
- **Remote shortcut:** Press **Menu** or **hold Back (~1.5s)** to change the URL or reload.

## 1. Build the APK
From `apps\GFC-TV-Display`:
```powershell
.\gradlew.bat assembleDebug
```
The APK will be generated at:
`apps\GFC-TV-Display\app\build\outputs\apk\debug\app-debug.apk`

## 2. Prep the onn 4K Pro (one time)
1. Plug into the TV and connect to your LAN (Ethernet recommended).
2. Go to **Settings → System → About → Android TV OS build** and press **OK** 7 times to enable **Developer Options**.
3. Go to **Settings → System → Developer options** and turn ON:
   - **Stay awake** (optional extra safety)
   - **USB debugging** / **Network debugging**
4. Also make sure the **TV's own Eco / Auto Power Off / Sleep Timer** is turned OFF.

## 3. Sideload the APK (one time)
From your PC on the same network:
```powershell
adb connect <onn-ip>
adb install "apps\GFC-TV-Display\app\build\outputs\apk\debug\app-debug.apk"
```

*(Optional extra insurance against Android screensaver):*
```powershell
adb shell settings put system screen_off_timeout 2147483647
adb shell settings put secure sleep_timeout 0
```

## 4. Set the TV URL (no remote typing needed)
Copy your TV link from `/admin/signage` on your PC and run:
```powershell
adb shell am start -n com.gfc.tvdisplay/.MainActivity --es url "http://YOUR_SERVER/display?token=YOUR_TOKEN"
```
The app saves that URL permanently and opens it fullscreen right away.

*(Recommended)* Turn **USB/Wireless debugging OFF** in Developer Options when setup is finished.

# Manual test script

## Before you start

1. Publish, then run `publish\win-x64\ZedClip.exe`.
2. Open the log: tray menu → **Open logs folder** → the newest `zedclip-*.log`. To follow it:

```powershell
Get-Content (Get-ChildItem "$env:LOCALAPPDATA\ZedClip\logs\*.log" | Sort-Object LastWriteTime | Select-Object -Last 1) -Wait -Tail 20
```

Log lines below are quoted as fragments. State changes read `Connection state "From" -> "To"`.
Record **Pass**, **Fail** or **Skipped** for each test, and keep the log for any failure.

## 1. Tray, menu and windows

1. Check the tray icon and tooltip. Open the menu and the Device submenu.
2. Left-click the icon, then click elsewhere. Left-click twice. Try it with the taskbar's dark and light themes.
3. Open **Connect device…** and **Settings…**; minimise each, then choose it again.
4. Start a second copy of the exe.

**Expect:** a green dot when connected; the panel opens beside the icon and closes when you click elsewhere or on the
icon again; it shows a QR code when disconnected and **Sync mobile screenshot** when connected; minimised windows hide and come back;
closing a window leaves the app running; the second copy shows "ZedClip is already running" and exits.

## 2. Screenshot, notification and pasting

1. Take a screenshot on the phone.
2. Click the notification, then take another and use its **Open folder** button.
3. Paste into Claude Code, then into ChatGPT.
4. Tray → **Copy latest screenshot again**, then paste.

**Expect:** arrival within about 3 seconds, a toast with file name, "Copied to clipboard" and a thumbnail; both
apps receive the full-resolution image.
**Log:** `Downloaded /sdcard/…`, `Copied … to the clipboard`.

## 2a. Sync button

1. Exit the app, take a screenshot on the phone, start the app and open the panel.
2. Press **Sync mobile screenshot**, paste, then press it again.

**Expect:** the screenshot taken while the app was closed is copied; the second press creates no duplicate file.
**Log:** `Latest screenshot requested`.

## 3. First-time QR pairing

1. On the phone, forget this PC: **Wireless debugging → Paired devices → (this PC) → Forget**.
2. Open **Connect device…** and scan the code with **Pair device with QR code**.

**Expect:** Waiting for you to scan → Phone found → Pairing → Connecting → Connected. The code disappears.
**Log:** `Pairing session ended: "Connected"`. Search the log for the word `WIFI:` and for any pairing password:
neither appears; commands show `******`.

## 4. First-time pairing by code

1. Forget the PC again. Use the **Manual** tab with the popup's address and code, and the connection address.

**Expect:** Connected. The code field is cleared. **Log:** `Pairing session ended: "Connected"`.

## 5. Wrong code and expired session

1. Manual tab: type a wrong 6-digit code.
2. QR tab: do not scan for 2 minutes. Then press **Retry**.

**Expect:** (1) "Pairing was rejected…". (2) "Pairing session expired" with a reason; Retry shows a **different** code.
**Log:** `Pairing session ended: "Failed" ("PairingRejected")`, then `"Expired"`.

## 6. Cancel, and exit during pairing

1. Open the QR tab and press **Cancel**.
2. Open it again and choose tray → **Exit** while it waits.

**Expect:** the previous connection returns after (1). After (2) the icon disappears at once and Task Manager shows
no `ZedClip.exe`; one `adb.exe` (the server) may remain.
**Log:** `Pairing session ended: "Cancelled"`, then `ZedClip exited`.

## 7. Already-paired reconnect

1. Exit and start the app again with the phone ready.
2. Turn Wireless debugging off, wait 20 s, turn it on.

**Expect:** no pairing window; "Connection lost" appears once, then "Phone reconnected". If the port changed and
discovery is silent, it stays disconnected: note that, and connect from the Manual tab.
**Log:** `"Connected" -> "Reconnecting"`, one `Reconnect attempt N … failed` line (repeats are summarised, not
logged each time), `Reconnect to …`, `-> "Connected"`.

## 8. Phone Wi-Fi off and on

1. Turn the phone's Wi-Fi off. Take a screenshot. Wait 30 s. Turn Wi-Fi on.

**Expect:** reconnect without pairing; the screenshot taken while offline arrives. **Log:** as test 7, then `Downloaded`.

## 9. PC network disconnected and reconnected

1. Disconnect the PC's network (or switch off the Mobile Hotspot) for 30 s, then restore it. Rejoin the phone.

**Expect:** reconnect within about a minute. **Log:** `Network changed; re-verifying the device`.

## 10. Phone restart

1. Restart the phone, unlock it and turn Wireless debugging on.

**Expect:** reconnect to the **new port** if discovery answers; otherwise a clear message and a manual connection
works. Old screenshots are not downloaded again. **Log:** `Reconnect to <ip>:<new port>`.

## 11. Windows sleep and resume

1. Sleep the PC for at least 2 minutes, then wake it.

**Expect:** reconnects and monitors without restarting the app.
**Log:** `Windows is going to sleep`, `-> "Suspended"`, `Windows resumed`, `-> "Connected"`.

## 12. PC restart with Start with Windows

1. Enable **Start with Windows** from the published exe. Restart the PC.
2. Move the exe, run it once from the new place, and check the registry value.

**Expect:** the app starts in the tray and connects. The `Run` value follows the new path. Turning the option off
removes it. **Log:** `ZedClip … starting`.

## 13. Android Studio running at the same time

1. Note the `adb.exe` process ID. Start Android Studio and run an app on the phone.
2. Take screenshots.

**Expect:** both work; the server's process ID is unchanged. **Log:** no `Cannot use` and one `Using adb` line.

## 14. Different adb versions

1. With a server running, set **Settings → adb.exe** to a copy of another version, such as an older
`platform-tools` folder. Mark **Skipped** if only one version is installed.

**Expect:** Save is refused with an explanation; the server's process ID is unchanged.

## 15. VPN on the PC

1. Enable a VPN, then turn Wireless debugging off to force a failure.

**Expect:** the status tooltip or message names the VPN adapter. Mark **Skipped** if you have no VPN.

## 16. Multiple devices

1. Connect a second Android device. Switch between them in the Device submenu, then restart the app.

**Expect:** only the chosen device is monitored and the choice is remembered. **Log:** `Monitoring <serial>`.
Mark **Skipped** without a second device.

## 17. Pause, Disconnect and USB

1. **Pause**, take a screenshot, **Resume**, take another.
2. **Disconnect**, wait 1 minute, then click the status line.
3. Connect by USB cable with USB debugging on; unplug and replug.

**Expect:** only the screenshot after Resume arrives; no reconnect while disconnected; USB connects without pairing.
**Log:** `Monitoring paused`, `Monitoring resumed`.

## 18. Long run

Leave the app running for several days across sleeps. In Task Manager add the **Handles** column.

**Expect:** memory and handles stay level; log files older than 7 days disappear.

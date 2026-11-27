# ZedPhoneShot

A Windows tray app that copies every new screenshot from your Android phone to your PC over ADB and puts it on the
clipboard, ready to paste.

## What it does

- Watches the phone's screenshot folders while the phone is connected (wireless or USB).
- Downloads each new screenshot to `Pictures\ZedPhoneShot` as an exact copy, never overwriting a file.
- Puts the newest one on the clipboard (bitmap and PNG formats) and shows a notification.
- Reconnects by itself after Wi-Fi drops, sleep/resume and phone restarts, without pairing again.
- Never changes or deletes anything on the phone, and never starts, stops or restarts the ADB server on purpose.

## Requirements

| Need | Detail |
|---|---|
| Windows | Windows 10 (19041 or later) or Windows 11. No administrator rights. |
| To build | .NET 8 SDK |
| ADB | Android platform-tools, 30.0.0 or later for wireless pairing. Not bundled. |
| Phone | Android 11 or later for wireless debugging; any Android with USB debugging over a cable |
| Network | Phone and PC on the same network. A phone on this PC's Mobile Hotspot also works. |

## Build, run and test

```powershell
dotnet build ZedPhoneShot.sln
```

```powershell
dotnet run --project src/ZedPhoneShot.App
```

```powershell
dotnet test ZedPhoneShot.sln
```

One test (`LiveNetworkTests`) reads this PC's real network adapters.

## Publish

A self-contained, single-file, x64 Release build:

```powershell
dotnet publish src/ZedPhoneShot.App -c Release -p:PublishProfile=win-x64
```

Output: `publish\win-x64\ZedPhoneShot.exe` (about 75 MB). It needs no .NET installation. Move it wherever you want
to keep it, then start it from there.

## First-time setup

On the phone, enable **Developer options**, then turn on **Wireless debugging**. Start ZedPhoneShot, right-click its
tray icon and choose **Connect device…**.

### QR code

1. Keep the **Pair with QR code** tab open.
2. On the phone: **Wireless debugging → Pair device with QR code**, and scan the code.
3. The window shows *Waiting for scan → Phone found → Pairing → Connecting → Connected*.

A session expires after two minutes; **Retry** creates a new code.

### Manual (pairing code)

1. Open the **Manual** tab.
2. On the phone: **Wireless debugging → Pair device with pairing code**.
3. Type the popup's address into **Pairing IP:PORT** and its 6 digits into **Pairing code**.
4. Type the address on the main **Wireless debugging** screen into **Connection IP:PORT**. Its port differs.
5. Press **Connect**.

For a phone that is already paired, leave the two pairing fields empty.

### USB

Plug the phone in with USB debugging on and accept the prompt on the phone. No pairing is needed.

## Daily use

Take a screenshot, then paste. The tray menu:

| Item | Does |
|---|---|
| Status | Shows the state. Click it when disconnected to reconnect now. |
| Device | Chooses which connected phone to watch. The choice is remembered. |
| Connect device… | Pairs or connects a phone |
| Disconnect | Stops watching and reconnecting until you reconnect or restart the app |
| Pause / Resume monitoring | Screenshots taken while paused are **not** downloaded |
| Open screenshots folder | Same as double-clicking the icon |
| Copy latest screenshot again | Puts the last download back on the clipboard |
| Start with Windows | Off by default |
| Settings… / Open logs folder / Exit | Only **Exit** quits the app |

Icon dot: green connected, orange connecting, grey disconnected or paused, red needs attention.

Which screenshots are downloaded: those that appear after the app first connects in this run, including ones taken
while the phone was briefly disconnected. Screenshots taken while the app was closed are skipped.

## Finding a changed port

Android gives wireless debugging a new port after a restart or toggle, and normally announces it. When nothing is
announced and the phone refuses the old port, ZedPhoneShot tries the ports of **that one remembered address**
(30000–61000), connects to the open ones and keeps a connection only if the phone's serial number matches. It
searches at once, again after 1 minute and 5 minutes, then every 15 minutes; clicking the status line searches
again immediately. It never searches a public address. It cannot help if the phone's IP address changed. Turn it
off with **Find the phone's new port if it is not announced**.

You also never need to type anything if another tool, such as VS Code or Android Studio, has already connected the
phone: ZedPhoneShot uses that connection.

## Settings

Change them in **Settings…**; they apply immediately. The file is `%APPDATA%\ZedPhoneShot\settings.json`.

| Setting | Default |
|---|---|
| `SaveFolder` | empty, meaning `Pictures\ZedPhoneShot` |
| `PhoneFolders` | `/sdcard/DCIM/Screenshots`, `/sdcard/Pictures/Screenshots` |
| `PollIntervalSeconds` | 1 (minimum 1) |
| `AutoCopyToClipboard` | true |
| `NotificationsEnabled` | true |
| `DownloadExistingOnFirstConnect` | false. Applies only to a phone never seen before. |
| `AdbPathOverride` | empty, meaning detect |
| `StartWithWindows` | false |
| `FindChangedPort` | true. See *Finding a changed port* below. |
| `Advanced` | timeouts, reconnect delays (2, 5, 10, 30, then every 60 s), pairing and discovery timing, ADB server port |

An invalid value is replaced by its default and logged. A corrupt file is renamed to `*.corrupt-<time>` and defaults
are used.

## Where things live

| What | Where |
|---|---|
| Screenshots | `%USERPROFILE%\Pictures\ZedPhoneShot` |
| Settings | `%APPDATA%\ZedPhoneShot\settings.json` |
| Already-handled files | `%APPDATA%\ZedPhoneShot\processed.json` |
| Logs (7 days, 10 MB per file) | `%LOCALAPPDATA%\ZedPhoneShot\logs` |
| Start with Windows | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, value `ZedPhoneShot` |

To remove the app: turn off **Start with Windows**, exit, then delete the exe and the folders above.

## Which adb.exe is used

1. If an ADB server is running, the `adb.exe` of that process. A different version would restart the shared server.
2. Otherwise the one in Settings.
3. Otherwise an Android SDK `platform-tools` copy, then `PATH` and other known locations; the newest in each group.

If no server is running, the first normal command (such as listing devices) starts one.

## Troubleshooting

| Message or symptom | What to do |
|---|---|
| **ADB not found** | Open **Connect device…** to download platform-tools or browse to `adb.exe`. |
| **Cannot use …adb.exe (version …)** | A server of another version is running. Keep the server's adb, or close the tools using it and restart the server yourself. |
| **Discovery (mDNS) sees no devices** | Turn the phone's screen on and open Wireless debugging. Check router client isolation, firewall and VPN. Restarting the ADB server (`adb kill-server`, `adb start-server`; this disconnects other ADB tools) can repair ADB's discovery. Manual connection always works. |
| **Pairing service not found / session expired** | Scan the code with *Pair device with QR code*; check both are on the same network; press **Retry**. |
| **Pairing was rejected** | Re-check the 6-digit code, or reopen the pairing popup for a new one. |
| **Connection refused** | Turn Wireless debugging on. After a phone restart the port changes; enter the new one on the Manual tab. |
| **No answer, same network** | The phone may be asleep or off Wi-Fi. Guest Wi-Fi often isolates devices. Check the firewall. |
| **Different network** | Put phone and PC on the same Wi-Fi, or use the PC's Mobile Hotspot. Turn off the VPN if one is named. |
| **Accept the debugging prompt** | Unlock the phone and allow this computer. |
| **Public network** warning | Windows Firewall may block adb there. Change the network to Private, or allow adb in the firewall. |
| Firewall rules look right but still blocked | An older **Block** rule for the same `adb.exe` overrides an Allow rule. Disable it. |
| Nothing arrives | Check **Pause monitoring**, and that `PhoneFolders` matches where your phone saves screenshots. |
| Clipboard unavailable | Another app held the clipboard. Use **Copy latest screenshot again**. |

ZedPhoneShot never changes firewall or network settings for you.

## Known limitations

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#known-limitations). The manual test script is in
[docs/MANUAL_TESTS.md](docs/MANUAL_TESTS.md). What has been tested so far is in
[docs/TEST_REPORT.md](docs/TEST_REPORT.md).

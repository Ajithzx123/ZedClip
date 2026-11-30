# Test report

Test machine: Windows 10 22H2, .NET 8, adb 37.0.0. Phone: Realme RMX2170, Android 12, wireless debugging over the
PC's Mobile Hotspot. Last updated 27 November 2026.

## Automated checks

| # | Check | Result | Evidence |
|---|---|---|---|
| 1 | New screenshot arrives within about 3 s | Pass (26 Nov) | 1.2–2.0 s after capture; byte-exact on the files compared |
| 2 | Existing screenshots not downloaded | Pass (26 Nov) | 435 ignored |
| 3 | No file pulled twice, also after restart | Pass | 62 downloads of 62 files in the final run; `processed.json` |
| 4 | Collision produces ` (1)` | Pass (26 Nov) | Existing file untouched |
| 5 | Clipboard holds the image | Pass | 1080×2400 read back by Windows PowerShell after the clipboard fix |
| 6 | Reconnect after `adb disconnect`, no restart | Pass | 55 of 55, 3.7–7.6 s (average 4.0 s); 10 of 10 after the fix |
| 6 | Screenshot taken while disconnected is pulled | Pass | 11 of 11, then 2 of 2 after the fix |
| 7 | ADB server unchanged | Pass | Same process ID before and after each run. No second device or tool connected |
| 8 | Memory flat over many screenshots | **Failed, fixed, passed** | See below |
| 8 | Handles over 55+ cycles and 60 screenshots | Pass | 620–740, no upward trend; GDI objects constant at 61 after the fix |
| 8 | Idle CPU, connected | 2.7–2.8% of one core | About 0.35% of an 8-thread CPU; excludes adb processes |
| 8 | Idle CPU, phone unavailable | 0.4% of one core | 3 minutes of reconnect attempts, before the port search was added |
| 9 | Unit tests | Pass | 165 of 165 |

### Memory

| Point | Before the fix | After the fix |
|---|---|---|
| Idle, connected | 76 MB | 75 MB |
| After the reconnect cycles | 217 MB (55 cycles) | 129 MB (10 cycles) |
| After 60 screenshots | 786 MB | 149 MB |
| 90 s later | 783 MB | 149 MB |

Private memory. After the fix it peaked at 176 MB, settled at about 149 MB by the 30th screenshot and stayed there.
It does not return to the idle figure within 90 seconds.

## Port search and connecting

| Check | Result |
|---|---|
| Five searches while connected | Connection unaffected; about 4 s each |
| Wrong saved port, discovery silenced | Found the new port and reconnected in about 7 s, 3 of 3 |
| Wrong saved port, normal discovery | Reconnected in 6.2 s through the app's own mDNS query |
| Connection made by VS Code | Picked up with nothing typed |
| Pairing by code | Pairing succeeded once; the connection afterwards failed because the phone refused the port it displayed |

Also checked: exit in 0.15–0.35 s with no adb client left; a second copy exits; reconnect delays of 2, 5, 10, 30 and
60 s; a refused connection reported as such.

## Tray panel and sync button (30 November 2026)

167 unit tests pass. The panel was rendered in light and dark themes, with a stand-in phone for the connected view.
Clicking the real tray icon, scanning its QR code and syncing from a real phone have not been verified.

The earlier live runs were started from a packaged desktop app, which kept ZedClip's `AppData` files in a private
folder. Start with Windows has therefore not been verified on a normally started copy.

## Not tested

Everything in [MANUAL_TESTS.md](MANUAL_TESTS.md) that needs a person, including **QR pairing**, a complete code
pairing, sleep and resume, network changes, phone and PC restarts, notifications, the tray menu, pasting into Claude
Code and ChatGPT, Android Studio alongside, a VPN, USB, several devices and a second adb version. No run has lasted
longer than about 15 minutes. The app's mDNS parser tests use a constructed packet.

## Problems found and fixed

| Problem | Fix |
|---|---|
| About 10 MB and one GDI object leaked per screenshot copied | Put `CF_DIB` and PNG on the clipboard instead of a `Bitmap` object |
| ADB retried a searched, non-debugging port several times a second | Every searched port that is not the phone is disconnected |
| Exit took 30 s | Abandon the pending `track-devices` read; do not resume the worker on the blocked UI thread |
| Windows network profile lookup threw | Typed COM interfaces instead of late binding |
| adb 37 reports a closed pairing port as "protocol fault" | Treated as connection refused |
| Settings window had a horizontal scrollbar | Resized |
| Every reconnect attempt logged several lines | First failure of a kind is logged, repeats summarised |
| Exiting during pairing could touch a disposed semaphore | No longer disposed |
| Each opened window left a font behind | One shared font |

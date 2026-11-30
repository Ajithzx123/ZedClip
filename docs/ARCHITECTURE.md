# Architecture

## Layers

```mermaid
flowchart LR
    App["ZedClip.App<br/>tray, windows, clipboard,<br/>toasts, composition root"] --> Core
    App --> Infra["ZedClip.Infrastructure<br/>adb, files, network, registry"]
    Infra --> Core["ZedClip.Core<br/>state, connection, pairing,<br/>screenshot logic"]
```

Core has no reference to WinForms or `Process`. The UI talks to Core services and a few Core interfaces
(`IAdbLocator`, `ISettingsService`); it never runs adb. Components are wired with
`Microsoft.Extensions.DependencyInjection` in `Program.cs` and `ServiceRegistration`.

| Component | Where | Responsibility |
|---|---|---|
| `AdbLocator`, `AdbSelector` | Infrastructure, Core | Find copies, identify the running server, choose one |
| `AdbProcessRunner` | Infrastructure | The only place adb processes start |
| `AdbService`, `AdbOutputParser`, `ShellListing` | Infrastructure | Typed operations and tolerant parsing |
| `DeviceTracker` | Infrastructure | `track-devices` as a change signal, polling as fallback |
| `DeviceConnectionManager`, `ConnectionStateMachine` | Core | Owns state and reconnection |
| `PairingService`, `PairingCredentialGenerator` | Core | One pairing session at a time |
| `QrCodeRenderer` | App | Payload to image; knows nothing about adb |
| `MdnsBrowser`, `MdnsPacket` | Infrastructure | Own discovery when adb lists nothing |
| `NetworkDiagnostics`, `FailureClassifier` | Infrastructure, Core | Explain a failure |
| `ScreenshotSyncService`, `ScreenshotDetector`, `ScreenshotDownloader`, `ProcessedFileTracker` | Core | Polling, new-file detection, download, memory of handled files |
| `ClipboardService`, `ToastNotificationService` | App | Dedicated STA thread; toasts |
| `SettingsService`, `JsonProcessedStore` | Infrastructure | Atomic JSON files |
| `PowerAndSessionMonitor` | App | Sleep, resume, sign-out, network changes |
| `TrayApplication`, `ConnectDialog`, `SettingsDialog` | App | User interface (WinForms) |
| `TrayPanel` | App | The left-click panel (WPF) |

## Connection state

```mermaid
stateDiagram-v2
    [*] --> NoDevice
    NoDevice --> Connecting: remembered phone absent
    NoDevice --> Connected: listed as "device"
    Connecting --> Connected
    Connecting --> Reconnecting: attempt failed
    Connected --> Reconnecting: wireless phone gone
    Connected --> NoDevice: USB unplugged or Disconnect
    Reconnecting --> Connected
    Connected --> Unauthorized
    Unauthorized --> Connected: prompt accepted
    NoDevice --> Offline: USB phone offline
    NoDevice --> Pairing
    Connected --> Pairing
    Reconnecting --> Pairing
    Pairing --> Connected
    Pairing --> NoDevice: cancelled or failed
    Connected --> Suspended: Windows sleeps
    Suspended --> Connecting: resume, after network delay
    Suspended --> NoDevice: resume, no remembered phone
    NoDevice --> AdbNotFound
    AdbNotFound --> NoDevice: adb found
    Connected --> Error: adb conflict or failure
    Error --> Connected
```

The diagram shows the usual paths. The exact table is in `ConnectionStateMachine`: any state may enter
`Suspended`; `Suspended` may leave only to `Connecting`, `NoDevice` or `AdbNotFound`; `AdbNotFound` may go only to
`NoDevice`, `Suspended` or `Error`; the remaining states may move to any state. Rejected transitions are logged.

**Ownership.** Only `DeviceConnectionManager.TickAsync`, run by one loop, changes state. Other threads queue
commands. Suspend additionally cancels the adb call in flight.

## Key decisions

| Decision | Why |
|---|---|
| Use the running server's `adb.exe`, re-checked before every command | A client of another version restarts the shared server and drops every other tool's session |
| Server found through the TCP listener table | Reads the real process path without admin rights or extra packages |
| Never `kill-server` or `start-server`; a normal command may start a missing server | Otherwise the app could do nothing after a PC restart |
| Kill only the client process on timeout | Killing the tree could kill a server that client started |
| Wait for adb's output pipes only briefly after exit | A started server inherits the pipes and holds them open |
| Abandon, rather than cancel, the pending `track-devices` read | Reads on process pipes ignore cancellation on Windows; exit hung for 30 s |
| `track-devices` output is only a signal | Its format differs between versions; `devices -l` is the single source of truth |
| "Connected" only when listed as `device` | A successful `adb connect` proves less |
| Identity is `ro.serialno` | Survives IP, port and transport changes; it is also inside the mDNS instance name |
| Each reconnect attempt: devices, mDNS, then the last address | Trying the last address only once would strand the app whenever discovery is silent |
| Own mDNS query when adb lists nothing | adb's discovery was observed listing nothing while a direct query got the phone's answer; restarting the server fixed it |
| Port search only when the old port is refused and nothing is announced | A refusal shows the phone is there. Silence would make a search pointless |
| Search without SYN retries, spaced 60, 300, then every 900 s | About 4 s per search instead of minutes, and no constant traffic while debugging is off |
| Own query takes the sender's address | A reply cannot send the app to another machine |
| One shell command per poll, `find -exec stat` | Cheap (about 0.3 s for 455 files) and free of argument length limits. A persistent shell was not needed |
| Partial listings never form a baseline or prune | Missing entries would later look new |
| Baseline per folder, per app run | Old files are skipped after a restart; drops within a run are recovered |
| Pruning keeps files still on the phone | Otherwise they would be downloaded again |
| Complete when size and time are unchanged across two polls | The phone may still be writing |
| Download to a temporary file, verify size, rename | No half files, no overwriting |
| Pause starts a new baseline | Paused means "ignore these" |
| Monitoring stops while pairing | One owner of adb during pairing; missed files follow afterwards |
| The tray panel is WPF, the rest WinForms | Rounded cards and themes are simpler in WPF; it ships with .NET, so no new package. Chosen over the original WinForms-only rule |
| A QR session pauses connection management only after the code is scanned | The panel shows a code whenever disconnected, which must not stop reconnection |
| Polls and the sync button share one transfer lock | The same file is never downloaded twice |
| Pairing secrets in memory only, redacted in the runner | They must never reach disk |
| Clipboard gets `CF_DIB` and PNG, never a `Bitmap` object | Each `Bitmap` copy leaked a full-size GDI bitmap. Windows supplies `CF_BITMAP` from the DIB |
| Network profile read through typed COM interfaces | Late binding cannot return the adapter GUID |

## Failure handling

Boundaries catch expected failures, log them with context and turn them into a state, a message or a retry.
`Supervisor` restarts a failed background component with backoff. Identical repeated errors and notifications are
rate limited. Global handlers log anything unexpected.

## Known limitations

- **Discovery can be silent.** adb's mDNS once listed nothing until the server was restarted, and the test phone at
  times answered no query at all (a switched-off screen is suspected, not confirmed). The app then relies on the
  last address, so a changed port needs a manual connection.
- The own query runs only when adb lists **nothing**. If adb lists some services but misses yours, it is not used.
- VPN adapters are skipped by the own query. Only IPv4 is queried.
- The port search assumes the phone kept its IP address and that Android chose a port between 30000 and 61000.
- On the test phone (Realme RMX2170, Android 12), locking the phone ends wireless debugging: it stays unreachable
  after unlocking until Wireless debugging is switched off and on, which also changes the port. Nothing on the PC can
  reconnect while the phone is not listening.
- During the first live test of the search, the phone's port stopped listening after the third search. Five later
  searches while connected had no effect, so the phone locking is the likely cause, though not confirmed.
- After many screenshots, private memory settles near 150 MB, above the 75 MB at idle.
- The pairing password is an argument to `adb pair`, so other processes of the same user could read it while that
  command runs.
- The running server's version is read from its file. If the file was replaced after the server started, the check
  sees the new version.
- If ZedClip is killed (not exited), its `track-devices` client can remain until the ADB server stops.
- **Disconnect** is not remembered across restarts. adb itself may still reconnect the phone; the app ignores it.
- A screenshot saved over under the same name with a new size or time is downloaded again.
- Subfolders of the monitored folders are not searched.
- Only the newest screenshot of a batch is copied to the clipboard.
- Screenshots larger than 3 MB have no notification thumbnail.
- "Start with Windows" points to the exe that is running, so enable it from the published copy.

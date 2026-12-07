# Huawei HR Overlay for OBS

Reliable, local-only Bluetooth LE heart-rate overlay for **OBS Studio** across **Windows 10/11**, **Linux (Debian/Ubuntu, Arch Linux, Fedora)**, and **macOS (Apple Silicon & Intel)** — streaming standard GATT Heart Rate data (`0x180D` / `0x2A37`) directly from your **Huawei Watch, Huawei Band, or BLE HR monitor** with no Huawei SDK, no cloud accounts, and no phone bridge.

Built on **.NET 10 LTS** and **Avalonia UI 11**, it supports multi-watch sessions with automatic exponential-backoff reconnection, isolated per-client WebSocket broadcasting, loopback origin protection, explicit stale/reconnecting indicators, and SHA-256 verified GitHub updates.

![Platforms](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20macOS-blue)
![.NET](https://img.shields.io/badge/.NET%2010%20LTS-Avalonia%20UI-purple)
![OBS](https://img.shields.io/badge/OBS-Browser%20Source-orange)

---

## What's New in v2.1.0

- **Smarter Bluetooth recovery & session safety:** Exponential-backoff auto-reconnection (3.5s → 30s with jitter), per-device concurrent session coordination, and hardened Windows WinRT, Linux BlueZ, and macOS CoreBluetooth backends.
- **Accurate telemetry freshness:** Explicit `live`, `waiting`, `reconnecting`, `stale`, and `disconnected` states with monotonic sequence numbers (`seq`) so pre-drop BPM values never masquerade as live after reconnection.
- **Isolated WebSocket broadcasting:** Bounded per-client send queues keep live BPM updates responsive even if one OBS browser source stalls.
- **Hardened local servers:** Strict loopback binding, browser `Origin` validation, removed wildcard CORS, and validated device IDs.
- **Smoother desktop & OBS overlay:** Batched incremental scanner updates, clean async shutdown, visibility-aware waveform pausing, and **.NET 10 LTS** migration backed by 75 automated tests.

See [CHANGELOG.md](CHANGELOG.md) for the full release history, compatibility details, and upgrade notes.

---

## Downloads & Installation

Grab the latest build for your OS from [**Releases**](https://github.com/fishuvn/huawei-hr-overlay/releases):

### Windows 10 / 11
| File | For |
|------|-----|
| `HuaweiHROverlay-vX.Y.Z-win-x64.exe` | **Most users** — self-contained single file, just download and run |
| `HuaweiHROverlay-vX.Y.Z-win-x64-lite.exe` | Machines with [.NET 10 Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) preinstalled |

### Linux (Debian / Ubuntu / Arch / Fedora)
Ensure BlueZ is active (`sudo systemctl enable --now bluetooth`):

- **Debian 12/13 (Bookworm/Trixie), Ubuntu, Linux Mint, Pop!_OS:**
  ```bash
  sudo apt install ./HuaweiHROverlay-vX.Y.Z-linux-x64.deb
  huawei-hr-overlay
  ```
- **Fedora, RHEL, Nobara, Bazzite, openSUSE:**
  ```bash
  sudo dnf install ./HuaweiHROverlay-vX.Y.Z-linux-x64.rpm
  huawei-hr-overlay
  ```
- **Arch Linux, EndeavourOS, CachyOS, Manjaro:**
  Download `PKGBUILD` from the latest release (or `packaging/arch/PKGBUILD` in this repo) and run:
  ```bash
  makepkg -si
  huawei-hr-overlay
  ```
  *Or use the portable archive on any distro:*
  ```bash
  tar -xzf HuaweiHROverlay-vX.Y.Z-linux-x64.tar.gz
  cd huawei-hr-overlay-*-linux-x64 && ./install.sh
  ```

### macOS (Apple Silicon & Intel)
1. Download `HuaweiHROverlay-vX.Y.Z-macos-arm64.dmg` (M1/M2/M3/M4) or `HuaweiHROverlay-vX.Y.Z-macos-x64.dmg` (Intel) and verify its SHA-256 checksum against `SHA256SUMS.txt` (`shasum -a 256 -c SHA256SUMS.txt --ignore-missing`).
2. Open the DMG and drag **Huawei HR Overlay.app** to **Applications**.
3. **macOS Gatekeeper & Signing Note:** Release builds are open-source and ad-hoc signed without a paid Apple Developer ID or Apple notarization, so Gatekeeper blocks double-clicking the app on first launch. After verifying the checksum, open it via Finder: **Control-click (or right-click) `Huawei HR Overlay.app` → Open → Open** (on newer macOS versions, also confirm under **System Settings → Privacy & Security → Open Anyway**). Only if a terminal command is necessary after checksum verification, remove solely the quarantine attribute:
   ```bash
   xattr -d com.apple.quarantine "/Applications/Huawei HR Overlay.app"
   ```
4. Grant **Bluetooth** access when macOS prompts on first scan (**System Settings → Privacy & Security → Bluetooth**).

> **macOS Minimum Version Note:** Minimum supported macOS version remains **unverified** on physical macOS hardware. Official `.NET 10` support covers **macOS 15+** and Avalonia 11.3 targets **macOS 14+** (while `Info.plist` sets `LSMinimumSystemVersion` to `12.0` to match the `.NET 10` Mach-O `apphost` binary floor).

> **Built-in GitHub Updater:** The app checks `fishuvn/huawei-hr-overlay` releases automatically on launch (or via **Check Updates**), selects the matching package/binary for your OS & architecture, and verifies SHA-256 checksums.

---

## Quick Start

1. **Enable HR Data Broadcast on your watch:**
   On your Huawei Watch/Band open **Settings → HR Data Broadcasts → ON** and keep the screen awake while connecting.
2. **Scan & Connect:**
   Launch **Huawei HR Overlay**, click **Scan** (toggle **HR Only** to filter out non-wearable BLE beacons), and double-click your watch (or click **Connect Watch**). Repeat to connect multiple watches simultaneously.
3. **Add to OBS Studio:**
   Customize your theme in **OBS Browser Source Studio**, click **Copy URL**, then in OBS add **Sources → + → Browser**:
   - **URL:** `http://localhost:8764/` (or per-device `/overlay/<ID>`)
   - **Width:** `400` · **Height:** `120`
   - **Shutdown source when not visible:** **OFF**

### Headless CLI Mode (Optional)
For Linux tiling window managers, scripts, or headless setups:
```bash
huawei-hr-overlay --headless --scan
huawei-hr-overlay --headless --device A4:C1:38:F1:23:45
huawei-hr-overlay --headless --simulate
```

---

## OBS Overlay URL Parameters

| Parameter | Values | Default | Description |
|-----------|--------|---------|-------------|
| `/overlay/<ID>` or `device=<ID>` | BLE ID / UUID or `SIM` | *(any active)* | Lock overlay to one specific watch |
| `theme` | `glass`, `minimal`, `neon`, `pill` | `glass` | Visual style preset |
| `ecg` | `1`, `0` | `1` | **Illustrative Heartbeat Waveform** synced to BPM *(visual animation only, not a medical ECG; parameter name `?ecg=` preserved for compatibility)* |
| `zone` | `1`, `0` | `1` | Adaptive HR zone status (`Rest`, `Fat Burn`, `Cardio`, `Peak`) |
| `stats` | `1`, `0` | `0` | Show session `MIN` / `MAX` alongside BPM |
| `name` | `1`, `0` | `0` | Display watch name above BPM |
| `label` | Custom text | — | Custom player label (e.g. `?label=Player+1`) |
| `align` | `left`, `center`, `right` | `center` | Horizontal alignment inside OBS Browser Source |
| `autohide` | `1`, `0` | `0` | Smoothly hide overlay when watch is offline or waiting |

---

## Hardware Compatibility Matrix

We distinguish clearly between hardware tested directly and devices expected to work via the standard Bluetooth SIG GATT Heart Rate Profile (`0x180D` / `0x2A37`):

| Category | Platforms / Devices | Status | Notes |
|----------|---------------------|--------|-------|
| **Standard BLE GATT Protocol** | 8-bit & 16-bit GATT `0x2A37` HR packet parsing | **Verified by automated tests** | Tested across valid, boundary, and malformed payloads |
| **Windows 10/11 (WinRT BLE)** | Huawei Watch / Band with *HR Data Broadcast* | **Implemented & compiled (`win-x64`)** | Original primary platform; requires Windows BT 4.0+/5.0+ adapter |
| **Linux (BlueZ over D-Bus)** | Debian 12/13, Ubuntu, Arch, Fedora | **Compiled & unit-tested; physical watch test pending** | Uses standard `org.bluez` System D-Bus; community verification open in Issue #1 |
| **macOS (CoreBluetooth)** | Apple Silicon (`arm64`) & Intel (`x64`) | **Compiled (`osx-arm64`, `osx-x64`); minimum macOS version & physical watch test unverified** | In-process Objective-C CoreBluetooth bridge; .NET 10 officially supports macOS 15+ and Avalonia 11.3 targets macOS 14+; requires Bluetooth TCC permission |
| **Expected Wearable Support** | Huawei Watch GT2–GT6, Watch Ultimate, Watch Fit 1–5, Band 6–11; Polar H10, Wahoo TICKR, Garmin HRM, Coospo, Magene | **Expected via GATT `0x180D`** | Any sensor broadcasting standard BLE GATT Heart Rate Service `0x180D` / `0x2A37` |
| **Unsupported** | Watches without BLE GATT `0x180D` broadcast mode | **Not supported** | Proprietary/encrypted-only watch protocols are not used |

---

## Local Server & Security Model

- **Loopback-only binding:** Both the HTTP overlay server (`localhost:8764` / `127.0.0.1:8764`) and WebSocket broadcast server (`localhost:8765` / `127.0.0.1:8765`) bind strictly to local loopback (falling back to `localhost` only on restricted non-admin Windows `HTTP.sys` accounts) and reject non-loopback peers. IPv6 literal listeners (`[::1]`) are not bound.
- **Origin enforcement:** Browser WebSocket upgrades and HTTP CORS headers only permit the exact bound local overlay origins (`http://localhost:8764` and `http://127.0.0.1:8764`) — wildcard `Access-Control-Allow-Origin: *` is never emitted and IPv6 literal origins (`http://[::1]:8764`) are rejected to match actual listener bindings.
- **Native/local non-browser clients:** WebSocket connections with no `Origin` header (such as local CLI scripts or custom native tools) are deliberately permitted on loopback.
- **Input validation:** Device identifiers in `/overlay/<ID>`, `/status?device=<ID>`, and `ws://localhost:8765/?device=<ID>` are strictly validated (`[A-Za-z0-9_-]{1,64}`), returning `400 Bad Request` on invalid input.

---

## Troubleshooting

- **Watch not appearing in Scan:**
  - Verify **Settings → HR Data Broadcasts → ON** on your Huawei Watch/Band and keep the watch screen awake during discovery.
  - Temporarily turn off **HR Only** to inspect all nearby BLE peripherals (some watches omit UUID `0x180D` from primary advertisement packets until connected).
- **Linux BlueZ cannot scan or connect:**
  - Check the Bluetooth daemon: `sudo systemctl status bluetooth` and `bluetoothctl power on`.
  - Ensure your user has standard desktop D-Bus access (no `sudo` required on standard Debian/Arch/Fedora desktop sessions).
- **macOS blocks launch or Bluetooth:**
  - Verify the download against `SHA256SUMS.txt`, then open **Huawei HR Overlay.app** in Finder with **Control-click → Open → Open** (or **System Settings → Privacy & Security → Open Anyway**).
  - If a terminal step is needed after verifying the checksum, remove only the quarantine attribute: `xattr -d com.apple.quarantine "/Applications/Huawei HR Overlay.app"`.
  - Enable Bluetooth access in **System Settings → Privacy & Security → Bluetooth**.
- **OBS shows "Port conflict" or cannot connect:**
  - Check whether another application is using TCP ports `8764` (HTTP) or `8765` (WebSocket).
- **Overlay shows `STALE` or `RECONNECTING`:**
  - `RECONNECTING` means Bluetooth signal dropped and the app is retrying with exponential backoff (3.5s up to 30s).
  - `STALE` means no fresh BPM notification arrived for over 10 seconds; check watch battery and HR Broadcast mode.

---

## Architecture & Building from Source

Requires **.NET 10 SDK (LTS)**:

```bash
dotnet restore HuaweiHROverlay.sln
dotnet test HuaweiHROverlay.sln -c Release
dotnet build HuaweiHROverlay/HuaweiHROverlay.csproj -c Release
```

```text
HuaweiHROverlay/
├── Core/
│   ├── Platforms/
│   │   ├── IBlePlatformBackend.cs       # Cross-platform BLE backend & GATT session contracts
│   │   ├── WindowsBleBackend.cs         # Windows 10/11 WinRT BLE GATT
│   │   ├── LinuxBlueZBackend.cs         # Linux BlueZ over System D-Bus (Debian/Arch/Fedora)
│   │   └── MacCoreBluetoothBackend.cs   # macOS CoreBluetooth in-process Objective-C bridge
│   ├── BleHeartRateService.cs           # Per-device synchronized BLE session coordinator
│   ├── ReconnectBackoffPolicy.cs        # Exponential backoff with jitter (3.5s -> 30s max)
│   ├── HeartRateReading.cs              # BT SIG 0x2A37 parser, freshness policy & System.Text.Json DTO
│   ├── LocalServerSecurity.cs           # Loopback origin & device ID validation
│   ├── HttpOverlayServer.cs             # Loopback overlay + /status JSON API (port 8764)
│   ├── WebSocketServer.cs               # Isolated per-client bounded-queue WS server (port 8765)
│   ├── DeviceDiscoveryStore.cs          # Incremental BLE discovery collection store
│   ├── ObsOverlayUrlBuilder.cs          # OBS Browser Source URL builder
│   ├── HeartRateSimulator.cs            # Synthetic BPM generator for testing
│   └── GitHubUpdateService.cs           # Multi-OS GitHub Releases SHA-256 updater
├── ViewModels/
│   ├── ConnectedDeviceVm.cs             # Connected watch state, stats, freshness & reconnect logic
│   └── DiscoveredDeviceVm.cs            # Diff-notifying discovered BLE device view model
├── Assets/overlay.html                  # Broadcast OBS overlay + visibility-aware waveform canvas
├── MainWindow.axaml(.cs)                # Cross-platform Avalonia 11 Studio UI
└── HeadlessRunner.cs                    # Optional `--headless` terminal mode
HuaweiHROverlay.Tests/                   # Automated xUnit suite (BLE, WS, HTTP security, telemetry, UI)
packaging/
├── linux/ (build-deb.sh, build-rpm.sh, build-tarball.sh, .desktop, icon)
├── arch/PKGBUILD
└── macos/ (build-macos-app.sh, Info.plist with NSBluetoothAlwaysUsageDescription)
```

---

## Changelog

See [CHANGELOG.md](CHANGELOG.md) for complete release notes, upgrade instructions, and version history.

# Changelog

All notable changes to **Huawei HR Overlay** are documented in this file.

The format is inspired by [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [2.1.0] — Reliability, Performance & Security Update

This release focuses on making Huawei HR Overlay more dependable for continuous heart-rate broadcasting. It improves Bluetooth connection recovery, multi-device telemetry delivery, local security, desktop responsiveness and OBS overlay behavior.

### Highlights

**Bluetooth reliability**
- Smarter automatic reconnection using exponential backoff with jitter (starting around 3.5 seconds up to a 30-second cap) that resets after a successful reconnect.
- Improved concurrent device session management so multiple watches connect and run independently without race conditions or duplicate connection attempts.
- Better cancellation and cleanup when manually disconnecting a watch or closing the app mid-connection or mid-reconnection.
- Platform-specific backend hardening across Windows WinRT, Linux BlueZ (D-Bus), and macOS CoreBluetooth.

**Telemetry improvements**
- Accurate reading freshness tracking with a shared 10-second staleness threshold across the desktop app, HTTP status API, and OBS overlay.
- Explicit `live`, `waiting`, `reconnecting`, `stale`, and `disconnected` connection and telemetry states so old readings are no longer shown as live after a signal drop.
- Consistent JSON serialization using `System.Text.Json` across WebSocket messages and `/status` responses.
- Per-device monotonic sequence numbers (`seq`) to help clients detect ordering and live updates reliably.

**Broadcasting performance**
- Independent WebSocket client queues so each connected OBS browser source or viewer is served by its own dedicated sender.
- Bounded telemetry buffering that drops outdated frames first when a client falls behind, keeping live heart-rate updates current.
- Better isolation of slow or disconnected clients so one stalled viewer cannot delay updates for other connected OBS sources.

**Privacy and security**
- Loopback-only local HTTP (`8764`) and WebSocket (`8765`) services that reject non-loopback connections.
- Restricted browser origins so untrusted websites open in your browser cannot silently read local telemetry or connect to the WebSocket feed.
- Improved HTTP request validation for routes, HTTP methods, and device identifiers.
- Removed unnecessary wildcard CORS (`Access-Control-Allow-Origin: *`).

**Desktop and OBS improvements**
- Incremental, batched device discovery updates that keep the scanner list smooth and preserve your selected watch during busy Bluetooth scans.
- Better shutdown behavior that waits cleanly for Bluetooth sessions and local servers to close before exiting.
- Reduced unnecessary animation work in the OBS overlay by pausing waveform rendering when hidden and removing forced layout reflows on BPM updates.
- Improved stale and reconnecting overlay states with clear visual indicators.
- Clearer **Heartbeat Waveform** labeling to reflect that the animation is an illustrative heartbeat waveform rather than a medical ECG.

**Technology and quality**
- Upgraded to **.NET 10 LTS** across the application, packaging pipeline, and test suite.
- **75 automated tests passing** covering Bluetooth session concurrency, backoff behavior, GATT packet parsing, telemetry freshness, WebSocket isolation, local HTTP/WS security, desktop view models, and overlay state behavior.
- **Four cross-platform build targets successfully compiled** (`win-x64`, `linux-x64`, `osx-arm64`, `osx-x64`) with zero compiler warnings.
- **Zero known vulnerable NuGet packages** reported in transitive dependency audits.

> **Verification Scope Note:** Cross-compilation and automated tests validate code compilation, protocol parsing, session concurrency, local networking, and UI state logic. Cross-compilation is not equivalent to hardware testing; **physical Bluetooth LE watch testing on Windows, Linux, and macOS remains unverified for this release.**

### Added

- Automated xUnit test suite (`HuaweiHROverlay.Tests`) with 75 unit and integration tests using deterministic fake BLE backends and live loopback HTTP/WebSocket tests.
- Exponential backoff reconnection policy (`ReconnectBackoffPolicy`) with jitter and automatic delay reset upon reconnection.
- Centralized telemetry freshness tracking (`TelemetryFreshness`) and explicit state reporting (`live`, `waiting`, `reconnecting`, `stale`, `disconnected`) with per-device monotonic `seq` counters and `lastReadingUtc` timestamps.
- Dedicated `state-reconnecting` and `state-stale` visual states in the OBS overlay (`overlay.html`), plus client-side staleness detection after 10 seconds without fresh readings.
- Shared loopback origin and device identifier validation (`LocalServerSecurity`) for local HTTP and WebSocket servers.
- Modular desktop view models and helpers (`DeviceDiscoveryStore`, `ObsOverlayUrlBuilder`, `HeartRateSimulator`, `ConnectedDeviceVm`, `DiscoveredDeviceVm`).
- Automated CI test gate, NuGet vulnerability audit, embedded overlay JavaScript syntax check, release artifact verification, and curated changelog-driven release notes in GitHub Actions.
- Hardware compatibility matrix, local security model documentation, and platform troubleshooting guide in `README.md`.

### Changed

- Upgraded the application and test suite from `.NET 8` to `.NET 10 LTS` (`net10.0` for Linux/macOS and `net10.0-windows10.0.19041.0` for Windows).
- Replaced manual JSON string building in heart-rate telemetry and `/status` responses with `System.Text.Json` serialization while preserving all existing JSON keys.
- Renamed the desktop overlay waveform toggle label from "ECG Waveform" to **Heartbeat Waveform** with a tooltip clarifying it is an illustrative waveform, while keeping the `?ecg=` URL query parameter unchanged for compatibility.
- Updated `HeadlessRunner` (`--headless` mode) to publish explicit `reconnecting`, `waiting`, and `disconnected` states alongside monotonic sequence numbers.
- Updated `PRODUCT.md` to accurately reflect the cross-platform Avalonia 11 desktop application and embedded OBS Studio web overlay architecture.

### Fixed

- Fixed a reconnection display bug where a previous BPM reading could briefly appear as live right after a watch reconnected before a fresh heart-rate measurement arrived; session `Min`, `Avg`, `Max`, and sparkline history are preserved while waiting for a fresh pulse.
- Fixed thread-safety and race conditions in Bluetooth session management when connecting, disconnecting, auto-reconnecting, or disposing sessions concurrently, preventing duplicate connections and leaked late-arriving sessions.
- Fixed Windows WinRT BLE backend cancellation propagation, disposed unused discovered GATT service handles, guarded scanner startup errors, and made session disposal atomic.
- Fixed Linux BlueZ D-Bus backend recovery when adapters disappear or D-Bus proxies fail by watching `InterfacesRemoved`, resetting stale proxies, and honoring cancellation tokens during GATT setup.
- Fixed macOS CoreBluetooth native resource leaks (`NSUUID` and `dispatch_queue_t` release), prevented duplicate peripheral retention races, handled CoreBluetooth service/characteristic discovery errors, and completed pending connection tasks on disposal to prevent hangs.
- Fixed desktop window closing so asynchronous Bluetooth and local server disposal finishes cleanly before exit instead of racing with process shutdown.

### Security

- Bound both local HTTP (`8764`) and WebSocket (`8765`) servers strictly to loopback (`localhost` / `127.0.0.1`) and rejected non-loopback remote endpoints with `403 Forbidden`.
- Removed wildcard `Access-Control-Allow-Origin: *` from HTTP responses; CORS headers are now only echoed for exact validated local loopback origins (`http://localhost:8764`, `http://127.0.0.1:8764`), matching the actual HTTP and WebSocket listener bindings (IPv6 literal `[::1]` is neither bound nor allowed as a browser origin).
- Enforced `Origin` validation on WebSocket upgrades so untrusted web pages are rejected with `403 Forbidden`, while deliberately permitting loopback non-browser native clients that omit the `Origin` header.
- Added strict device identifier validation (`[A-Za-z0-9_-]{1,64}`) on `/overlay/<ID>`, `/status?device=<ID>`, and `ws://localhost:8765/?device=<ID>`, returning `400 Bad Request` on invalid input, `404 Not Found` on unknown routes, and `405 Method Not Allowed` on unsupported HTTP methods.
- Added `X-Content-Type-Options: nosniff` and `Referrer-Policy: no-referrer` headers and ensured internal exception details are never leaked in HTTP error responses.
- Hardened `.github/workflows/release.yml` with least-privilege permissions (`contents: read` by default, `contents: write` scoped strictly to the `publish-release` job).

### Performance

- Replaced global-lock sequential WebSocket broadcasting with per-client bounded channels (`DropOldest`, capacity 8) and dedicated sender workers with per-send timeouts so slow OBS browser sources cannot delay updates for other connected viewers.
- Replaced full discovered-device list clears and rebuilds on every Bluetooth advertisement with incremental updates batched every 150 ms, eliminating selection jumps and redundant UI property notifications.
- Cached static Avalonia brushes in desktop view models to reduce per-update UI allocations.
- Paused OBS overlay `requestAnimationFrame` waveform rendering whenever `document.hidden` is true to reduce idle CPU and GPU usage when a browser source or tab is hidden.
- Eliminated forced synchronous layout reflow (`offsetWidth`) during BPM pulse animations in `overlay.html`.

### Testing and Quality

- Added 75 automated tests across 8 test suites covering GATT `0x2A37` packet parsing, BLE session lifecycle and backoff, `System.Text.Json` telemetry and freshness states, WebSocket client isolation and origin enforcement, HTTP endpoint security and validation, desktop discovery/URL/simulator models, GitHub update asset selection, and embedded OBS overlay behavior.
- Verified zero compiler warnings across `Debug` and `Release` builds and all four platform targets (`linux-x64`, `osx-arm64`, `osx-x64`, `win-x64`).
- Verified zero known vulnerable NuGet dependencies via `dotnet list package --vulnerable --include-transitive`.
- Verified `overlay.html` with `impeccable detect` (0 findings) and JavaScript syntax validation.

### Build and CI/CD

- Updated GitHub Actions workflow (`.github/workflows/release.yml`) to build and test with the `.NET 10.0.x` SDK.
- Added a gating `test` job before all platform build jobs to run `dotnet test`, fail on vulnerable NuGet packages, verify `overlay.html` script syntax, and validate that `CHANGELOG.md` contains a non-empty section for the release version.
- Added artifact size/existence validation across Windows, Linux, macOS, and release packaging jobs.
- Switched GitHub Release creation to publish curated release notes generated directly from `CHANGELOG.md` alongside platform download tables and `SHA256SUMS.txt` verification instructions.

### Compatibility and Upgrade Notes

- **OBS Browser Source URLs:** Fully backward compatible. All existing URL paths (`/`, `/overlay/<ID>`) and query parameters (`?theme=`, `?ecg=`, `?zone=`, `?stats=`, `?name=`, `?label=`, `?align=`, `?autohide=`) continue to work without changes.
- **Overlay Themes:** All four themes (`glass`, `minimal`, `neon`, `pill`) remain available with unchanged query values.
- **JSON Telemetry Payloads:** Existing fields (`bpm`, `connected`, `device`, `name`, `id`, `min`, `max`, `timestamp`, `version`) are preserved; `seq`, `state`, `isStale`, and `lastReadingUtc` are additive fields.
- **Illustrative Heartbeat Waveform:** The animated waveform is a visual pulse representation synced to BPM, **not** a medical or diagnostic ECG.
- **Windows Lite Runtime Requirement:** `HuaweiHROverlay-v2.1.0-win-x64-lite.exe` is framework-dependent and now requires the **.NET 10 Runtime** (upgraded from .NET 8 in v2.0.0).
- **Self-Contained Packages:** The Windows Full executable (`win-x64.exe`), Linux packages (`.deb`, `.rpm`, `.tar.gz`, `PKGBUILD`), and macOS disk images (`macos-arm64.dmg`, `macos-x64.dmg`) are published self-contained and bundle the required `.NET 10` runtime. Linux packages still require system `bluez`, `fontconfig`, and `libx11`.
- **macOS Minimum Version:** Minimum supported macOS version remains **unverified** on physical macOS hardware. Official `.NET 10` OS support covers **macOS 15 (Sequoia) and newer**, and Avalonia 11.3 targets **macOS 14+**; the bundle's `Info.plist` sets `LSMinimumSystemVersion` to `12.0` solely to match the `.NET 10` Mach-O `apphost` binary floor (`minos 12.0`), not as a verified macOS 12 compatibility claim.
- **macOS Gatekeeper:** Release `.dmg` builds are open-source and ad-hoc signed without a paid Apple Developer ID or Apple notarization, so macOS Gatekeeper quarantines downloaded copies on first launch. First verify the download's SHA-256 checksum against `SHA256SUMS.txt`, then open the app in Finder via **Control-click → Open → Open** (or **System Settings → Privacy & Security → Open Anyway**). Only if a terminal step is needed after verifying the checksum, remove solely the quarantine flag with `xattr -d com.apple.quarantine "/Applications/Huawei HR Overlay.app"` (do not clear all extended attributes).
- **Existing Configurations:** OBS Studio Browser Source URLs stored in your OBS scenes remain fully compatible. Huawei HR Overlay does not store persistent local settings files on disk, so no settings migration is required.

---

## [2.0.0] — 2026-11-18

- Migrated the desktop application from WPF to cross-platform **Avalonia UI 11**, adding native Linux BlueZ (D-Bus) and macOS CoreBluetooth support alongside Windows WinRT BLE.
- Added Linux `.deb`, `.rpm`, `.tar.gz`, and Arch `PKGBUILD` packaging plus macOS Apple Silicon (`arm64`) and Intel (`x64`) `.dmg` bundles.
- Added optional `--headless` CLI mode (`--scan`, `--device`, `--simulate`).
- Added automated multi-OS GitHub Actions builds, GitHub Releases publishing with `SHA256SUMS.txt`, and multi-OS SHA-256 verified GitHub self-updater.
- Upgraded OBS overlay typography, WCAG AA contrast, and adaptive heart-rate zone styling.

## [1.1.0] — 2026-09-15

- Added multi-device BLE connection support and per-device OBS overlay routing (`/overlay/<ID>`).

## [1.0.0] — 2026-04-26

- Initial Windows release of Huawei HR Overlay for OBS Studio with GATT Heart Rate Service (`0x180D` / `0x2A37`) streaming and local HTTP/WebSocket servers.

[2.1.0]: https://github.com/fishuvn/huawei-hr-overlay/compare/v2.0.0...v2.1.0
[2.0.0]: https://github.com/fishuvn/huawei-hr-overlay/compare/v1.1.0...v2.0.0
[1.1.0]: https://github.com/fishuvn/huawei-hr-overlay/compare/v1.0.0...v1.1.0
[1.0.0]: https://github.com/fishuvn/huawei-hr-overlay/releases/tag/v1.0.0

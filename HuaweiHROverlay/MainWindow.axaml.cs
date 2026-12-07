using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using HuaweiHROverlay.Core;

namespace HuaweiHROverlay;

public partial class MainWindow : Window
{
    private BleHeartRateService? _ble;
    private WebSocketServer? _wsServer;
    private HttpOverlayServer? _httpServer;
    private readonly GitHubUpdateService _updater = new();

    private readonly DeviceDiscoveryStore _discoveryStore = new();
    private readonly ConcurrentDictionary<string, BleDeviceInfo> _pendingAds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<ConnectedDeviceVm> _connected = [];
    private ConnectedDeviceVm? _heroDevice;
    private string? _obsTargetDeviceId;

    private UpdateCheckResult? _latestUpdate;
    private CancellationTokenSource? _downloadCts;
    private readonly CancellationTokenSource _windowCts = new();
    private bool _isApplyingUpdate;
    private bool _isClosing;
    private bool _shutdownCompleted;

    private DispatcherTimer? _simTimer;
    private DispatcherTimer? _freshnessTimer;
    private DispatcherTimer? _discoveryFlushTimer;
    private readonly HeartRateSimulator _simulator = new();

    public MainWindow()
    {
        InitializeComponent();
        VersionBadgeText.Text = $"v{GitHubUpdateService.GetCurrentVersionString()}";
        DeviceList.ItemsSource = _discoveryStore.VisibleDevices;
        ConnectedList.ItemsSource = _connected;
        Opened += OnOpened;
        Closing += OnClosing;
    }

    private void PostUi(Action action)
    {
        if (_isClosing) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isClosing) return;
            action();
        });
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        var startupErrors = new List<string>();

        try
        {
            _wsServer = new WebSocketServer();
            _wsServer.ClientCountChanged += (_, count) =>
                PostUi(() => WsClientCount.Text = count.ToString());
            _wsServer.Start();
        }
        catch (Exception ex)
        {
            _wsServer = null;
            startupErrors.Add($"WS :{WebSocketServer.Port} ({ex.Message})");
        }

        try
        {
            _httpServer = new HttpOverlayServer();
            _httpServer.Start();
        }
        catch (Exception ex)
        {
            _httpServer = null;
            startupErrors.Add($"HTTP :{HttpOverlayServer.Port} ({ex.Message})");
        }

        _ble = new BleHeartRateService
        {
            AutoReconnect = AutoReconnectCheck.IsChecked == true
        };
        PlatformSubtitleText.Text = $"OBS Broadcast Studio  ·  {_ble.PlatformBackendName}";

        _ble.HeartRateChanged += (_, r) => PostUi(() => OnHeartRateChanged(r));
        _ble.DeviceDiscovered += (_, info) => _pendingAds[info.Id] = info;
        _ble.StatusChanged += (_, msg) => PostUi(() => SetStatus(msg));
        _ble.SessionAdded += (_, s) => PostUi(() => OnSessionAdded(s));
        _ble.SessionRemoved += (_, s) => PostUi(() => OnSessionRemoved(s.DeviceId, s.DeviceName));
        _ble.SessionReconnectStateChanged += (_, st) => PostUi(() => OnSessionReconnectChanged(st));
        _ble.ScanningStoppedUnexpectedly += (_, _) => PostUi(OnScanStoppedUnexpectedly);

        if (startupErrors.Count == 0)
        {
            ServerHealthDot.Fill = new SolidColorBrush(Color.FromRgb(0x22, 0xC5, 0x5E));
            SetStatus($"Ready — HTTP :8764 & WebSocket :8765 active ({_ble.PlatformBackendName}).");
        }
        else
        {
            ServerHealthDot.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            SetStatus("Port conflict: " + string.Join("; ", startupErrors));
        }

        RefreshObsUrlBox();

        _discoveryFlushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _discoveryFlushTimer.Tick += OnDiscoveryFlushTick;
        _discoveryFlushTimer.Start();

        _freshnessTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _freshnessTimer.Tick += OnFreshnessTick;
        _freshnessTimer.Start();

        try
        {
            await Task.Delay(1500, _windowCts.Token);
            if (!_isClosing)
                await CheckForUpdatesInternalAsync(userInitiated: false);
        }
        catch (OperationCanceledException)
        {
            // Window closed before initial update check.
        }
    }

    private void OnDiscoveryFlushTick(object? sender, EventArgs e)
    {
        if (_isClosing || _pendingAds.IsEmpty) return;

        bool visibleStructureChanged = false;
        foreach (var key in _pendingAds.Keys.ToArray())
        {
            if (_pendingAds.TryRemove(key, out var info))
            {
                bool connected = _ble?.IsConnectedOrReconnecting(info.Id) ?? false;
                if (_discoveryStore.Upsert(info, connected))
                    visibleStructureChanged = true;
            }
        }

        if (visibleStructureChanged)
        {
            UpdateEmptyScanState();
            if (_ble?.IsScanning == true && _discoveryStore.VisibleDevices.Count > 0)
                ScanStatus.Text = $"Found {_discoveryStore.VisibleDevices.Count} device(s) — select or double-click a watch to connect.";
        }
    }

    private void OnFreshnessTick(object? sender, EventArgs e)
    {
        if (_isClosing) return;

        DateTime now = DateTime.UtcNow;
        bool heroChanged = false;
        foreach (var vm in _connected)
        {
            if (vm.RefreshFreshness(now) && vm == _heroDevice)
                heroChanged = true;
        }
        if (heroChanged)
            RefreshHeroTelemetry();
    }

    // ── GitHub Updater ────────────────────────────────────────────────────

    private async void CheckUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        await CheckForUpdatesInternalAsync(userInitiated: true);
    }

    private async Task CheckForUpdatesInternalAsync(bool userInitiated)
    {
        if (_isClosing) return;

        CheckUpdateButton.IsEnabled = false;
        CheckUpdateButton.Content = "Checking…";

        try
        {
            var result = await _updater.CheckForUpdatesAsync(_windowCts.Token);
            if (_isClosing) return;

            _latestUpdate = result;

            if (result.IsUpdateAvailable)
            {
                ShowUpdateBanner(result);
                CheckUpdateButton.Content = $"Update v{result.LatestVersion}";
                SetStatus($"New release v{result.LatestVersion} available on GitHub.");
            }
            else
            {
                CheckUpdateButton.Content = "Up to date";
                if (userInitiated)
                    SetStatus($"Running latest version (v{result.CurrentVersion}).");

                _ = ResetUpdateButtonLabelLaterAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // Window closing
        }
        catch (Exception ex)
        {
            if (_isClosing) return;
            CheckUpdateButton.Content = "Check Updates";
            if (userInitiated)
                SetStatus($"Update check failed: {ex.Message}");
        }
        finally
        {
            if (!_isClosing)
                CheckUpdateButton.IsEnabled = true;
        }
    }

    private async Task ResetUpdateButtonLabelLaterAsync()
    {
        try
        {
            await Task.Delay(3500, _windowCts.Token);
            if (!_isClosing && _latestUpdate is not { IsUpdateAvailable: true })
                CheckUpdateButton.Content = "Check Updates";
        }
        catch (OperationCanceledException) { }
    }

    private void ShowUpdateBanner(UpdateCheckResult result)
    {
        UpdateTitleText.Text = $"v{result.LatestVersion}";
        if (result.SelectedAsset != null)
        {
            string shaBadge = !string.IsNullOrEmpty(result.SelectedAsset.Sha256Hex) ? " · SHA-256" : "";
            UpdateMetaText.Text = $"{result.VariantDisplay} · {result.SelectedAsset.SizeDisplay}{shaBadge}";
            InstallUpdateButton.Content = $"Update to v{result.LatestVersion}";
        }
        else
        {
            UpdateMetaText.Text = "Available on GitHub Releases";
            InstallUpdateButton.Content = "Open GitHub Releases";
        }

        UpdateNotesText.Text = result.ReleaseNotes;
        UpdateBannerCard.IsVisible = true;
    }

    private async void InstallUpdateButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_isClosing || _latestUpdate == null) return;
        if (_latestUpdate.SelectedAsset == null)
        {
            OpenUrl(_latestUpdate.HtmlUrl);
            return;
        }

        _downloadCts?.Cancel();
        _downloadCts?.Dispose();
        _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);

        InstallUpdateButton.IsEnabled = false;
        DismissUpdateButton.IsEnabled = false;
        CancelUpdateButton.IsVisible = true;
        UpdateProgressPanel.IsVisible = true;
        UpdateProgressBar.Value = 0;
        UpdateProgressText.Text = $"Connecting to GitHub ({_latestUpdate.SelectedAsset.Name})…";

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (_isClosing) return;
            if (p.Percentage.HasValue)
                UpdateProgressBar.Value = p.Percentage.Value;
            UpdateProgressText.Text = $"Downloading update: {p.Summary}";
        });

        try
        {
            string stagedPath = await _updater.DownloadUpdateAsync(
                _latestUpdate.SelectedAsset, progress, _downloadCts.Token);

            if (_isClosing) return;

            UpdateProgressBar.Value = 100;
            UpdateProgressText.Text = "Checksum verified — applying update…";

            var (shouldExit, msg) = GitHubUpdateService.LaunchSelfUpdate(stagedPath);
            SetStatus(msg);
            UpdateProgressText.Text = msg;

            if (shouldExit)
            {
                _isApplyingUpdate = true;
                Close();
                return;
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isClosing)
            {
                UpdateProgressText.Text = "Update download cancelled.";
                SetStatus("Update download cancelled.");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosing)
            {
                UpdateProgressText.Text = $"Update failed: {ex.Message}";
                SetStatus($"Update failed: {ex.Message}");
            }
        }
        finally
        {
            if (!_isApplyingUpdate && !_isClosing)
            {
                InstallUpdateButton.IsEnabled = true;
                DismissUpdateButton.IsEnabled = true;
                CancelUpdateButton.IsVisible = false;
            }
        }
    }

    private void CancelUpdateButton_Click(object? sender, RoutedEventArgs e) => _downloadCts?.Cancel();
    private void DismissUpdate_Click(object? sender, RoutedEventArgs e) => UpdateBannerCard.IsVisible = false;
    private void OpenReleasePage_Click(object? sender, RoutedEventArgs e) => OpenUrl(_latestUpdate?.HtmlUrl ?? GitHubUpdateService.ReleasesPageUrl);
    private void OpenRepo_Click(object? sender, RoutedEventArgs e) => OpenUrl($"https://github.com/{GitHubUpdateService.RepoOwner}/{GitHubUpdateService.RepoName}");

    // ── BLE & Telemetry Events ────────────────────────────────────────────

    private void OnHeartRateChanged(HeartRateReading reading)
    {
        var vm = _connected.FirstOrDefault(c => c.Id == reading.DeviceId);
        if (vm != null)
        {
            vm.ApplyReading(reading.Bpm, reading.Timestamp);
        }
        if (vm != null && vm == _heroDevice)
            RefreshHeroTelemetry();

        _httpServer?.UpdateBpm(reading.DeviceId, reading.Bpm, true, reading.DeviceName, reading.Sequence);
        _ = _wsServer?.BroadcastAsync(reading.DeviceId, reading.ToJson());
    }

    private void UpdateEmptyScanState()
    {
        if (_discoveryStore.VisibleDevices.Count > 0)
        {
            EmptyScanOverlay.IsVisible = false;
            return;
        }

        EmptyScanOverlay.IsVisible = true;
        if (_ble?.IsScanning == true)
        {
            EmptyScanTitle.Text = HrOnlyFilterCheck.IsChecked == true
                ? "Scanning for Heart Rate wearables…"
                : "Scanning nearby Bluetooth LE devices…";
            EmptyScanSubtitle.Text = "Keep your watch screen awake with Settings -> HR Data Broadcasts enabled.";
        }
        else if (_discoveryStore.TotalCount > 0 && HrOnlyFilterCheck.IsChecked == true)
        {
            EmptyScanTitle.Text = "No HR wearables matched filter";
            EmptyScanSubtitle.Text = "Uncheck 'HR Only' to inspect all discovered Bluetooth LE devices.";
        }
        else
        {
            EmptyScanTitle.Text = "Ready to discover watches";
            EmptyScanSubtitle.Text = "On your Huawei Watch or Band open Settings -> HR Data Broadcasts -> ON, then press Scan.";
        }
    }

    private void OnSessionAdded(BleDeviceSessionInfo session)
    {
        var vm = _connected.FirstOrDefault(c => c.Id == session.DeviceId);
        if (vm == null)
        {
            vm = new ConnectedDeviceVm { Id = session.DeviceId, Name = session.DeviceName };
            _connected.Add(vm);
        }

        if (_heroDevice == null)
            SetHeroDevice(vm);
        else
            UpdateHeaderConnectionBadge();

        SyncDiscoveredConnectionStates();
        RefreshConnectedCardVisibility();
        UpdateConnectButtonState();
    }

    private void OnSessionRemoved(string deviceId, string deviceName)
    {
        _httpServer?.UpdateConnectionState(deviceId, connected: false, isReconnecting: false, deviceName);
        _ = _wsServer?.BroadcastAsync(deviceId,
            new HeartRateReading
            {
                Bpm = 0,
                Connected = false,
                DeviceId = deviceId,
                DeviceName = deviceName,
                State = TelemetryStates.Disconnected
            }.ToJson());

        var vm = _connected.FirstOrDefault(c => c.Id == deviceId);
        if (vm != null) _connected.Remove(vm);

        if (_obsTargetDeviceId == deviceId)
        {
            _obsTargetDeviceId = null;
            RefreshObsUrlBox();
        }

        if (_heroDevice == vm)
            SetHeroDevice(_connected.FirstOrDefault());
        else
            UpdateHeaderConnectionBadge();

        SyncDiscoveredConnectionStates();
        RefreshConnectedCardVisibility();
        UpdateConnectButtonState();
    }

    private void OnSessionReconnectChanged(SessionReconnectStateEventArgs state)
    {
        var vm = _connected.FirstOrDefault(c => c.Id == state.DeviceId);
        if (vm != null)
        {
            if (state.IsReconnecting)
            {
                vm.MarkReconnecting();
                _httpServer?.UpdateConnectionState(state.DeviceId, connected: false, isReconnecting: true, state.DeviceName);
                _ = _wsServer?.BroadcastAsync(state.DeviceId,
                    new HeartRateReading
                    {
                        Bpm = 0,
                        Connected = false,
                        DeviceId = state.DeviceId,
                        DeviceName = state.DeviceName,
                        State = TelemetryStates.Reconnecting
                    }.ToJson());
            }
            else
            {
                // Connected again, but wait for a fresh BPM measurement before presenting live BPM.
                vm.MarkReconnectedAwaitingPulse();
                _httpServer?.UpdateConnectionState(state.DeviceId, connected: true, isReconnecting: false, state.DeviceName);
                _ = _wsServer?.BroadcastAsync(state.DeviceId,
                    new HeartRateReading
                    {
                        Bpm = 0,
                        Connected = true,
                        DeviceId = state.DeviceId,
                        DeviceName = state.DeviceName,
                        State = TelemetryStates.Waiting
                    }.ToJson());
            }
        }
        UpdateHeaderConnectionBadge();
        if (vm == _heroDevice) RefreshHeroTelemetry();
    }

    private void SyncDiscoveredConnectionStates()
    {
        _discoveryStore.SyncConnectionStates(id => _ble?.IsConnectedOrReconnecting(id) ?? false);
    }

    private void RefreshConnectedCardVisibility()
    {
        ConnectedCountText.Text = _connected.Count.ToString();
        ConnectedCard.IsVisible = _connected.Count > 0;
    }

    private void OnScanStoppedUnexpectedly()
    {
        ScanButton.IsEnabled = true;
        StopScanButton.IsEnabled = false;
        ScanningPulseDot.IsVisible = false;
        UpdateEmptyScanState();
    }

    // ── Scanner & Connection Handlers ─────────────────────────────────────

    private async void ScanButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_ble == null || _isClosing) return;
        _pendingAds.Clear();
        _discoveryStore.Clear();
        ScanButton.IsEnabled = false;
        StopScanButton.IsEnabled = true;
        ScanningPulseDot.IsVisible = true;
        ScanStatus.Text = $"Scanning via {_ble.PlatformBackendName}…";
        UpdateEmptyScanState();

        await _ble.StartScanningAsync();
        if (!_isClosing && !_ble.IsScanning)
            OnScanStoppedUnexpectedly();
    }

    private async void StopScanButton_Click(object? sender, RoutedEventArgs e)
    {
        if (_ble != null) await _ble.StopScanningAsync();
        if (_isClosing) return;
        ScanButton.IsEnabled = true;
        StopScanButton.IsEnabled = false;
        ScanningPulseDot.IsVisible = false;
        ScanStatus.Text = $"Scan paused. {_discoveryStore.VisibleDevices.Count} device(s) listed.";
        UpdateEmptyScanState();
    }

    private void HrOnlyFilter_Changed(object? sender, RoutedEventArgs e)
    {
        _discoveryStore.SetHrOnlyFilter(HrOnlyFilterCheck.IsChecked == true);
        UpdateEmptyScanState();
        if (_ble?.IsScanning == true && _discoveryStore.VisibleDevices.Count > 0)
            ScanStatus.Text = $"Found {_discoveryStore.VisibleDevices.Count} device(s) — select or double-click a watch to connect.";
    }

    private void AutoReconnect_Changed(object? sender, RoutedEventArgs e)
    {
        if (_ble != null)
            _ble.AutoReconnect = AutoReconnectCheck.IsChecked == true;
    }

    private void DeviceList_SelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateConnectButtonState();

    private async void DeviceList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DeviceList.SelectedItem is DiscoveredDeviceVm vm && !vm.IsConnected)
            await ConnectSelectedDeviceAsync(vm);
    }

    private void UpdateConnectButtonState()
    {
        if (DeviceList.SelectedItem is not DiscoveredDeviceVm selected)
        {
            ConnectButton.IsEnabled = false;
            ConnectButton.Content = "Connect Watch";
            return;
        }

        bool already = _ble?.IsConnectedOrReconnecting(selected.Id) ?? false;
        ConnectButton.IsEnabled = !already;
        ConnectButton.Content = already ? "Connected" : "Connect Watch";
    }

    private async void ConnectButton_Click(object? sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is DiscoveredDeviceVm device)
            await ConnectSelectedDeviceAsync(device);
    }

    private async Task ConnectSelectedDeviceAsync(DiscoveredDeviceVm device)
    {
        if (_ble == null || _isClosing || _ble.IsConnectedOrReconnecting(device.Id)) return;

        ConnectButton.IsEnabled = false;
        ConnectButton.Content = "Connecting…";
        SetStatus($"Connecting to {device.DisplayName}…");

        bool ok = await _ble.ConnectAsync(device.Id, device.DisplayName, _windowCts.Token);
        if (_isClosing) return;

        SetStatus(ok
            ? $"{device.DisplayName} streaming live ({_connected.Count} active)."
            : $"Could not connect to {device.DisplayName}. Verify HR Data Broadcast is ON.");
        SyncDiscoveredConnectionStates();
        UpdateConnectButtonState();
    }

    private void ConnectedRow_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if ((sender as StyledElement)?.DataContext is not ConnectedDeviceVm vm) return;
        SetHeroDevice(vm);
        _obsTargetDeviceId = _connected.Count > 1 ? vm.Id : _obsTargetDeviceId;
        RefreshObsUrlBox();
    }

    private async void CopyDeviceUrl_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as StyledElement)?.DataContext is not ConnectedDeviceVm vm) return;

        _obsTargetDeviceId = vm.Id;
        RefreshObsUrlBox();
        string url = BuildOverlayUrl(vm.Id);
        await CopyTextToClipboardAsync(url);
        if (_isClosing) return;
        SetStatus($"Copied OBS URL for {vm.Name}: {url}");

        vm.CopyButtonLabel = "Copied";
        try
        {
            await Task.Delay(1600, _windowCts.Token);
            if (!_isClosing) vm.CopyButtonLabel = "Copy URL";
        }
        catch (OperationCanceledException) { }
    }

    private void PreviewDeviceUrl_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as StyledElement)?.DataContext is not ConnectedDeviceVm vm) return;
        OpenUrl(BuildOverlayUrl(vm.Id));
    }

    private async void DisconnectConnected_Click(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as StyledElement)?.DataContext is not ConnectedDeviceVm vm) return;

        if (vm.Id == HeartRateSimulator.DeviceId)
        {
            SimMode.IsChecked = false;
            return;
        }

        if (_ble != null)
            await _ble.DisconnectAsync(vm.Id);
    }

    // ── OBS Studio Overlay URL Builder ────────────────────────────────────

    private void ObsOption_Changed(object? sender, RoutedEventArgs e) => RefreshObsUrlBox();

    private void UseGlobalUrl_Click(object? sender, RoutedEventArgs e)
    {
        _obsTargetDeviceId = null;
        RefreshObsUrlBox();
    }

    private void RefreshObsUrlBox()
    {
        if (OverlayUrlBox == null) return;
        OverlayUrlBox.Text = BuildOverlayUrl(_obsTargetDeviceId);

        if (_obsTargetDeviceId != null)
        {
            var vm = _connected.FirstOrDefault(c => c.Id == _obsTargetDeviceId);
            ObsTargetBadge.Text = $"Locked: {vm?.Name ?? _obsTargetDeviceId}";
            UseGlobalUrlButton.IsVisible = true;
        }
        else
        {
            ObsTargetBadge.Text = "All Active Watches";
            UseGlobalUrlButton.IsVisible = false;
        }
    }

    private string BuildOverlayUrl(string? deviceId)
    {
        string theme = "glass";
        if (ThemeMinimalRadio?.IsChecked == true) theme = "minimal";
        else if (ThemeNeonRadio?.IsChecked == true) theme = "neon";
        else if (ThemePillRadio?.IsChecked == true) theme = "pill";

        return ObsOverlayUrlBuilder.Build(new ObsOverlayOptions(
            DeviceId: deviceId,
            Theme: theme,
            ShowWaveform: OptEcgCheck?.IsChecked != false,
            ShowZone: OptZoneCheck?.IsChecked != false,
            ShowStats: OptStatsCheck?.IsChecked == true,
            ShowName: OptNameCheck?.IsChecked == true,
            AutoHideOffline: OptAutoHideCheck?.IsChecked == true,
            HttpPort: _httpServer?.ListeningPort ?? HttpOverlayServer.Port));
    }

    private async void CopyUrl_Click(object? sender, RoutedEventArgs e)
    {
        await CopyTextToClipboardAsync(OverlayUrlBox.Text ?? "");
        if (_isClosing) return;
        SetStatus("OBS Browser Source URL copied to clipboard.");

        CopyUrlButton.Content = "Copied";
        try
        {
            await Task.Delay(1700, _windowCts.Token);
            if (!_isClosing) CopyUrlButton.Content = "Copy URL";
        }
        catch (OperationCanceledException) { }
    }

    private void OpenBrowser_Click(object? sender, RoutedEventArgs e) => OpenUrl(OverlayUrlBox.Text ?? "");

    private async Task CopyTextToClipboardAsync(string text)
    {
        var clipboard = GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
            await clipboard.SetTextAsync(text);
    }

    // ── Simulator ─────────────────────────────────────────────────────────

    private void SimMode_Changed(object? sender, RoutedEventArgs e)
    {
        if (_isClosing) return;

        if (SimMode.IsChecked == true)
        {
            _simTimer?.Stop();
            _simTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(950) };
            _simTimer.Tick += SimTick;
            _simTimer.Start();

            var vm = _connected.FirstOrDefault(c => c.Id == HeartRateSimulator.DeviceId);
            if (vm == null)
            {
                vm = new ConnectedDeviceVm
                {
                    Id = HeartRateSimulator.DeviceId,
                    Name = HeartRateSimulator.DeviceName,
                    IsSimulated = true
                };
                _connected.Add(vm);
            }

            if (_heroDevice == null)
                SetHeroDevice(vm);
            else
                UpdateHeaderConnectionBadge();

            RefreshConnectedCardVisibility();
            SimTick(this, EventArgs.Empty);
            SetStatus("Simulator active — streaming synthetic BPM telemetry to OBS.");
        }
        else
        {
            _simTimer?.Stop();
            _simTimer = null;
            OnSessionRemoved(HeartRateSimulator.DeviceId, HeartRateSimulator.DeviceName);
            SetStatus("Simulator stopped.");
        }
    }

    private void SimTick(object? sender, EventArgs e)
    {
        if (_isClosing) return;

        var reading = _simulator.NextReading(DateTime.UtcNow);
        var vm = _connected.FirstOrDefault(c => c.Id == HeartRateSimulator.DeviceId);
        if (vm != null) vm.ApplyReading(reading.Bpm, reading.Timestamp);
        if (_heroDevice?.Id == HeartRateSimulator.DeviceId) RefreshHeroTelemetry();

        _httpServer?.UpdateBpm(reading.DeviceId, reading.Bpm, true, reading.DeviceName, reading.Sequence);
        _ = _wsServer?.BroadcastAsync(reading.DeviceId, reading.ToJson());
    }

    // ── Hero Telemetry & Sparkline ────────────────────────────────────────

    private void SetHeroDevice(ConnectedDeviceVm? vm)
    {
        foreach (var item in _connected)
            item.IsHero = item == vm;

        _heroDevice = vm;
        UpdateHeaderConnectionBadge();
        RefreshHeroTelemetry();
    }

    private void ResetStats_Click(object? sender, RoutedEventArgs e)
    {
        _heroDevice?.ResetStats();
        RefreshHeroTelemetry();
    }

    private void RefreshHeroTelemetry()
    {
        if (_heroDevice == null)
        {
            HeroDeviceLabel.Text = "Live Heart Rate";
            LiveBpm.Text = "--";
            LiveBpm.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            ZoneLabel.Text = "Waiting for signal";
            ZoneLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xB6, 0xC0, 0xD6));
            ZoneDot.Fill = new SolidColorBrush(Color.FromRgb(0x88, 0x93, 0xAD));
            ZonePillBorder.Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x20, 0x30));
            StatMinText.Text = "--";
            StatAvgText.Text = "--";
            StatMaxText.Text = "--";
            RenderSparkline(null, Color.FromRgb(0xFF, 0x3B, 0x5C));
            return;
        }

        HeroDeviceLabel.Text = _heroDevice.IsReconnecting
            ? $"{_heroDevice.Name} (Reconnecting…)"
            : (_heroDevice.IsStale ? $"{_heroDevice.Name} (Stale)" : _heroDevice.Name);

        int bpm = _heroDevice.Bpm;
        StatMinText.Text = _heroDevice.MinBpm > 0 ? _heroDevice.MinBpm.ToString() : "--";
        StatAvgText.Text = _heroDevice.AvgBpm > 0 ? _heroDevice.AvgBpm.ToString() : "--";
        StatMaxText.Text = _heroDevice.MaxBpm > 0 ? _heroDevice.MaxBpm.ToString() : "--";

        if (bpm <= 0 || _heroDevice.IsReconnecting)
        {
            LiveBpm.Text = "--";
            LiveBpm.Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            ZoneLabel.Text = _heroDevice.IsReconnecting ? "Reconnecting…" : "Awaiting pulse…";
            ZoneLabel.Foreground = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            ZoneDot.Fill = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            ZonePillBorder.Background = new SolidColorBrush(Color.FromArgb(0x24, 0xF5, 0x9E, 0x0B));
            RenderSparkline(_heroDevice.History, Color.FromRgb(0x94, 0xA3, 0xB8));
            return;
        }

        if (_heroDevice.IsStale)
        {
            LiveBpm.Text = bpm.ToString();
            var staleBrush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            var warnBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            LiveBpm.Foreground = staleBrush;
            ZoneLabel.Text = "Signal Stale";
            ZoneLabel.Foreground = warnBrush;
            ZoneDot.Fill = warnBrush;
            ZonePillBorder.Background = new SolidColorBrush(Color.FromArgb(0x24, 0xF5, 0x9E, 0x0B));
            RenderSparkline(_heroDevice.History, Color.FromRgb(0x94, 0xA3, 0xB8));
            return;
        }

        LiveBpm.Text = bpm.ToString();
        (string zoneName, Color zoneColor) = ConnectedDeviceVm.GetZoneDetails(bpm);

        var zoneBrush = new SolidColorBrush(zoneColor);
        LiveBpm.Foreground = zoneBrush;
        ZoneLabel.Text = zoneName;
        ZoneLabel.Foreground = zoneBrush;
        ZoneDot.Fill = zoneBrush;
        ZonePillBorder.Background = new SolidColorBrush(Color.FromArgb(0x24, zoneColor.R, zoneColor.G, zoneColor.B));

        RenderSparkline(_heroDevice.History, zoneColor);
    }

    private void RenderSparkline(IReadOnlyList<int>? values, Color strokeColor)
    {
        if (values == null || values.Count < 2)
        {
            SparklineStroke.Points = new List<Point>();
            SparklineFill.Points = new List<Point>();
            SparklinePlaceholder.IsVisible = true;
            return;
        }

        SparklinePlaceholder.IsVisible = false;

        const double width = 178.0;
        const double height = 54.0;
        const double padY = 7.0;

        int min = Math.Max(40, values.Min() - 6);
        int max = Math.Max(min + 12, values.Max() + 6);

        var strokePts = new List<Point>(values.Count);
        var fillPts = new List<Point>(values.Count + 2) { new(0, height) };

        for (int i = 0; i < values.Count; i++)
        {
            double x = (double)i / (values.Count - 1) * width;
            double norm = (double)(values[i] - min) / (max - min);
            double y = height - padY - norm * (height - padY * 2);
            var pt = new Point(x, y);
            strokePts.Add(pt);
            fillPts.Add(pt);
        }

        fillPts.Add(new Point(width, height));

        var brush = new SolidColorBrush(strokeColor);
        SparklineStroke.Stroke = brush;
        SparklineStroke.Points = strokePts;
        SparklineFill.Fill = brush;
        SparklineFill.Points = fillPts;
    }

    private void UpdateHeaderConnectionBadge()
    {
        if (_connected.Count == 0)
        {
            SetBadge(Color.FromRgb(0x94, 0xA3, 0xB8), "Disconnected");
            return;
        }

        if (_connected.All(c => c.IsReconnecting))
        {
            SetBadge(Color.FromRgb(0xF5, 0x9E, 0x0B), "Reconnecting…");
            return;
        }

        if (_connected.All(c => c.IsSimulated))
        {
            SetBadge(Color.FromRgb(0xFB, 0xBF, 0x24), "Simulating");
            return;
        }

        string label = _connected.Count == 1 ? "Connected" : $"{_connected.Count} Connected";
        SetBadge(Color.FromRgb(0x22, 0xC5, 0x5E), label);
    }

    private void SetBadge(Color c, string text)
    {
        var fg = new SolidColorBrush(c);
        ConnDot.Fill = fg;
        ConnText.Text = text;
        ConnText.Foreground = fg;
        ConnBadge.Background = new SolidColorBrush(Color.FromArgb(0x26, c.R, c.G, c.B));
    }

    private void SetStatus(string msg) => StatusBar.Text = msg;

    private static void OpenUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", $"\"{url}\"") { UseShellExecute = false });
            else
                Process.Start(new ProcessStartInfo("xdg-open", $"\"{url}\"") { UseShellExecute = false });
        }
        catch { }
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownCompleted)
            return;

        // Defer window close until BLE sessions and local HTTP/WS servers finish clean async disposal.
        e.Cancel = true;

        if (_isClosing)
            return;

        _isClosing = true;
        _ = ShutdownAndCloseAsync();
    }

    private async Task ShutdownAndCloseAsync()
    {
        try
        {
            _windowCts.Cancel();
            _downloadCts?.Cancel();

            _simTimer?.Stop();
            _freshnessTimer?.Stop();
            _discoveryFlushTimer?.Stop();
            _pendingAds.Clear();

            var ble = _ble;
            _ble = null;
            var ws = _wsServer;
            _wsServer = null;
            var http = _httpServer;
            _httpServer = null;

            await DisposeWithTimeoutAsync(ble, TimeSpan.FromSeconds(4));
            await DisposeWithTimeoutAsync(ws, TimeSpan.FromSeconds(3));
            await DisposeWithTimeoutAsync(http, TimeSpan.FromSeconds(3));

            _updater.Dispose();
            _downloadCts?.Dispose();
            _windowCts.Dispose();
        }
        catch { /* ensure window always closes cleanly */ }
        finally
        {
            _shutdownCompleted = true;
            Dispatcher.UIThread.Post(Close);
        }
    }

    private static async Task DisposeWithTimeoutAsync(IAsyncDisposable? resource, TimeSpan timeout)
    {
        if (resource == null) return;
        try
        {
            await resource.DisposeAsync().AsTask().WaitAsync(timeout);
        }
        catch { /* best-effort bounded shutdown */ }
    }
}

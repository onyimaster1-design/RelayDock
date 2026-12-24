using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using RelayDock.Core.Adb;
using RelayDock.Core.Download;
using RelayDock.Core.Storage;
using RelayDock.Core.Util;

namespace RelayDock.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private static readonly FolderOption[] Presets =
    [
        new("Downloads", "/sdcard/Download", "\uE896"),
        new("Movies", "/sdcard/Movies", "\uE714"),
        new("Pictures", "/sdcard/Pictures", "\uE8B9"),
        new("DCIM", "/sdcard/DCIM", "\uE722"),
        new("Music", "/sdcard/Music", "\uE8D6"),
        new("Documents", "/sdcard/Documents", "\uE8A5")
    ];

    private readonly SettingsService _settingsService = new();
    private readonly HistoryService _historyService = new();
    private readonly DownloadService _downloads = new();
    private readonly AdbService _adb = new();
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _deviceTimer;
    private readonly DispatcherTimer _toastTimer;

    private bool _initialized;
    private bool _processing;
    private bool _shuttingDown;
    private bool _refreshingDevices;
    private bool _syncingFolder;
    private bool _applyingAdb;
    private int _tickCount;
    private JobItem? _activeJob;
    private CancellationTokenSource? _activeCts;

    private string _linkInput = "";
    private string? _inputError;
    private AdbDevice? _selectedDevice;
    private FolderOption? _selectedFolderOption;
    private NavItem _selectedNavItem;
    private StorageInfo? _storage;
    private AdbVersionInfo? _adbVersion;
    private string? _toastMessage;
    private bool _toastVisible;
    private bool _toastError;

    public MainViewModel()
    {
        _settings = _settingsService.Load();
        NavItems =
        [
            new NavItem("transfer", "Transfer", "\uE896"),
            new NavItem("history", "History", "\uE81C"),
            new NavItem("settings", "Settings", "\uE713")
        ];
        _selectedNavItem = NavItems[0];

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            _toastVisible = false;
            OnPropertyChanged(nameof(IsToastVisible));
        };
        _deviceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _deviceTimer.Tick += async (_, _) => await DeviceTimerTickAsync();

        RebuildFolderOptions(_settings.DefaultDestination);
        foreach (HistoryEntry entry in _historyService.Load()) History.Add(new HistoryItem(entry));

        AddTransferCommand = new RelayCommand(_ => AddTransfer(), _ => CanAddTransfer);
        PasteCommand = new RelayCommand(_ => PasteFromClipboard());
        ClearLinkCommand = new RelayCommand(_ => { LinkInput = ""; SetInputError(null); });
        SetConnectionsCommand = new RelayCommand(p => SetConnectionsFromParameter(p));
        SetDestinationPresetCommand = new RelayCommand(p => { if (p is string path) DefaultDestination = path; });
        ApplyAdbPathCommand = new AsyncRelayCommand(_ => ApplyAdbSettingsAsync(true));
        BrowseAdbCommand = new AsyncRelayCommand(_ => BrowseAdbAsync());
        AutoDetectAdbCommand = new AsyncRelayCommand(_ => AutoDetectAdbAsync());
        RefreshDevicesCommand = new AsyncRelayCommand(_ => RefreshDevicesAsync(true), _ => _adbVersion is not null);

        CancelJobCommand = new RelayCommand(p => CancelJob(p as JobItem));
        RetryJobCommand = new RelayCommand(p => RetryJob(p as JobItem));
        RemoveJobCommand = new RelayCommand(p => RemoveJob(p as JobItem));
        ClearFinishedCommand = new RelayCommand(_ => ClearFinishedJobs(), _ => Jobs.Any(j => j.IsTerminal));

        CopyPathCommand = new RelayCommand(p => CopyHistoryPath(p as HistoryItem));
        SendAgainCommand = new RelayCommand(p => SendAgain(p as HistoryItem));
        RemoveHistoryCommand = new RelayCommand(p => RemoveHistory(p as HistoryItem));
        ClearHistoryCommand = new RelayCommand(_ => ClearHistory(), _ => History.Count > 0);

        OpenTempFolderCommand = new RelayCommand(_ => OpenFolder(AppPaths.TempDir));
        OpenLogsFolderCommand = new RelayCommand(_ => OpenFolder(AppPaths.LogDir));

        UpdateQueueSummary();
        UpdateHistorySummary();
    }

    // ---------------------------------------------------------------- collections & navigation
    public ObservableCollection<JobItem> Jobs { get; } = [];
    public ObservableCollection<HistoryItem> History { get; } = [];
    public ObservableCollection<AdbDevice> Devices { get; } = [];
    public ObservableCollection<FolderOption> FolderOptions { get; } = [];
    public IReadOnlyList<NavItem> NavItems { get; }

    public NavItem SelectedNavItem
    {
        get => _selectedNavItem;
        set
        {
            if (value is null || ReferenceEquals(_selectedNavItem, value)) return;
            _selectedNavItem = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsTransferPage));
            OnPropertyChanged(nameof(IsHistoryPage));
            OnPropertyChanged(nameof(IsSettingsPage));
        }
    }

    public bool IsTransferPage => _selectedNavItem.Key == "transfer";
    public bool IsHistoryPage => _selectedNavItem.Key == "history";
    public bool IsSettingsPage => _selectedNavItem.Key == "settings";

    // ---------------------------------------------------------------- commands
    public RelayCommand AddTransferCommand { get; }
    public RelayCommand PasteCommand { get; }
    public RelayCommand ClearLinkCommand { get; }
    public RelayCommand SetConnectionsCommand { get; }
    public RelayCommand SetDestinationPresetCommand { get; }
    public AsyncRelayCommand ApplyAdbPathCommand { get; }
    public AsyncRelayCommand BrowseAdbCommand { get; }
    public AsyncRelayCommand AutoDetectAdbCommand { get; }
    public AsyncRelayCommand RefreshDevicesCommand { get; }
    public RelayCommand CancelJobCommand { get; }
    public RelayCommand RetryJobCommand { get; }
    public RelayCommand RemoveJobCommand { get; }
    public RelayCommand ClearFinishedCommand { get; }
    public RelayCommand CopyPathCommand { get; }
    public RelayCommand SendAgainCommand { get; }
    public RelayCommand RemoveHistoryCommand { get; }
    public RelayCommand ClearHistoryCommand { get; }
    public RelayCommand OpenTempFolderCommand { get; }
    public RelayCommand OpenLogsFolderCommand { get; }

    // ---------------------------------------------------------------- initialization
    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        AppPaths.EnsureDirectories();
        AppPaths.CleanupTemp();
        await ApplyAdbSettingsAsync(userInitiated: false);
        _deviceTimer.Start();
    }

    public void Shutdown()
    {
        _shuttingDown = true;
        _deviceTimer.Stop();
        _toastTimer.Stop();
        try { _activeCts?.Cancel(); } catch { /* shutting down */ }
    }

    /// <summary>Waits (bounded) for the queue worker to finish canceling and delete its staging file.</summary>
    public async Task WaitForWorkerAsync(TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (_processing && DateTime.UtcNow < deadline)
            await Task.Delay(40);
    }

    // ---------------------------------------------------------------- link input
    public string LinkInput
    {
        get => _linkInput;
        set
        {
            string next = value ?? "";
            if (_linkInput == next) return;
            _linkInput = next;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowLinkPlaceholder));
            if (_inputError is not null) SetInputError(null);
            AddTransferCommand.RaiseCanExecuteChanged();
        }
    }

    public bool ShowLinkPlaceholder => string.IsNullOrEmpty(_linkInput);
    public string InputError => _inputError ?? "";
    public bool HasInputError => !string.IsNullOrWhiteSpace(_inputError);
    public bool CanAddTransfer => HasReadyDevice && !string.IsNullOrWhiteSpace(_linkInput);

    private void SetInputError(string? message)
    {
        _inputError = message;
        OnPropertyChanged(nameof(InputError));
        OnPropertyChanged(nameof(HasInputError));
    }

    private void PasteFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                LinkInput = Clipboard.GetText().Trim();
            }
            else
            {
                ShowToast("Your clipboard doesn't contain any text.", error: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("Clipboard read failed.", ex);
            ShowToast("Couldn't read the clipboard. Press Ctrl+V inside the link box instead.", error: true);
        }
    }

    private void AddTransfer()
    {
        string trimmed = _linkInput.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrWhiteSpace(uri.Host))
        {
            SetInputError("That link doesn't look right. Paste a full http:// or https:// URL.");
            return;
        }

        AdbDevice? device = _selectedDevice;
        if (_adbVersion is null || device is null || !device.IsReady)
        {
            SetInputError(DeviceBannerText);
            return;
        }

        SetInputError(null);
        var job = new JobItem(uri.AbsoluteUri, device.Serial, device.ModelText, _settings.DefaultDestination);
        Jobs.Insert(0, job);
        LinkInput = "";
        UpdateQueueSummary();
        EnsureWorker();
    }

    // ---------------------------------------------------------------- settings: engine, destination, ADB
    public string VersionText => "Version 1.0.0";
    public string ConnectionSummary => _settings.Connections == 1 ? "1 connection" : $"{_settings.Connections} connections";

    public int Connections
    {
        get => _settings.Connections;
        set
        {
            int next = Math.Clamp(value, DownloadService.MinConnections, DownloadService.MaxConnections);
            if (_settings.Connections == next) { OnPropertyChanged(); return; }
            _settings.Connections = next;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ConnectionSummary));
            OnPropertyChanged(nameof(PipelineFetchLabel));
        }
    }

    public string PipelineFetchLabel => $"Up to {_settings.Connections} parallel {( _settings.Connections == 1 ? "request" : "requests")}";

    private void SetConnectionsFromParameter(object? parameter)
    {
        if (parameter is null) return;
        if (int.TryParse(parameter.ToString(), out int value)) Connections = value;
    }

    public string DefaultDestination
    {
        get => _settings.DefaultDestination;
        set
        {
            string normalized;
            try { normalized = RemotePaths.NormalizeDirectory(value); }
            catch { normalized = RemotePaths.DefaultFolder; }

            if (_settings.DefaultDestination == normalized)
            {
                OnPropertyChanged();
                return;
            }
            _settings.DefaultDestination = normalized;
            SaveSettings();
            RebuildFolderOptions(normalized);
            OnPropertyChanged();
        }
    }

    public FolderOption? SelectedFolderOption
    {
        get => _selectedFolderOption;
        set
        {
            if (value is null && _syncingFolder) return;
            if (Equals(_selectedFolderOption, value)) return;
            _selectedFolderOption = value;
            OnPropertyChanged();
            if (!_syncingFolder && value is not null) DefaultDestination = value.Path;
        }
    }

    private void RebuildFolderOptions(string path)
    {
        _syncingFolder = true;
        try
        {
            var options = new List<FolderOption>(Presets);
            if (!options.Any(o => string.Equals(o.Path, path, StringComparison.OrdinalIgnoreCase)))
                options.Add(new FolderOption("Custom", path, "\uE8B7"));

            FolderOptions.Clear();
            foreach (FolderOption option in options) FolderOptions.Add(option);

            _selectedFolderOption = options.FirstOrDefault(o => string.Equals(o.Path, path, StringComparison.OrdinalIgnoreCase));
            OnPropertyChanged(nameof(SelectedFolderOption));
        }
        finally
        {
            _syncingFolder = false;
        }
    }

    public bool ScanMedia
    {
        get => _settings.ScanMedia;
        set
        {
            if (_settings.ScanMedia == value) return;
            _settings.ScanMedia = value;
            SaveSettings();
            OnPropertyChanged();
        }
    }

    public string AdbPathInput
    {
        get => _settings.AdbPath;
        set
        {
            string next = (value ?? "").Trim();
            if (_settings.AdbPath == next) return;
            _settings.AdbPath = next;
            SaveSettings();
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsAdbPathPending));
            OnPropertyChanged(nameof(ShowAdbPathPlaceholder));
        }
    }

    public bool ShowAdbPathPlaceholder => string.IsNullOrWhiteSpace(_settings.AdbPath);

    public bool IsAdbPathPending =>
        !string.IsNullOrWhiteSpace(_settings.AdbPath)
        && !string.Equals(_settings.AdbPath, _adbVersion?.Path, StringComparison.OrdinalIgnoreCase);

    public bool AdbReady => _adbVersion is not null;
    public string AdbVersionText => _adbVersion is not null ? $"ADB {_adbVersion.Version} is ready" : "ADB wasn't found";
    public string AdbStatusText => _adbVersion is not null ? $"ADB {_adbVersion.Version} ready" : "ADB not found";
    public string ActiveAdbPathDisplay => _adbVersion?.Path ?? "No working adb.exe detected";
    public Brush AdbStatusBrush => _adbVersion is not null ? UiBrushes.Accent : UiBrushes.Danger;
    public Brush AdbStatusBackground => _adbVersion is not null ? UiBrushes.DoneBg : UiBrushes.DangerBg;
    public Brush AdbStatusBorder => _adbVersion is not null ? UiBrushes.DoneBorder : UiBrushes.DangerBorder;

    private void SaveSettings() => _settingsService.Save(_settings);

    private async Task BrowseAdbAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Locate adb.exe",
            Filter = "ADB executable (adb.exe)|adb.exe|Executables (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        string? currentDir = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_adbVersion?.Path)) currentDir = Path.GetDirectoryName(_adbVersion!.Path);
        }
        catch { /* ignore */ }
        if (!string.IsNullOrWhiteSpace(currentDir) && Directory.Exists(currentDir)) dialog.InitialDirectory = currentDir;
        if (dialog.ShowDialog() == true)
        {
            AdbPathInput = dialog.FileName;
            await ApplyAdbSettingsAsync(userInitiated: true);
        }
    }

    private async Task AutoDetectAdbAsync()
    {
        AdbPathInput = "";
        await ApplyAdbSettingsAsync(userInitiated: true);
    }

    private async Task ApplyAdbSettingsAsync(bool userInitiated)
    {
        if (_applyingAdb) return;
        _applyingAdb = true;
        try
        {
            AdbVersionInfo? version = null;
            try
            {
                version = await _adb.InitializeAsync(_settings.AdbPath, CancellationToken.None);
            }
            catch (Exception ex)
            {
                AppLog.Error("ADB initialization threw.", ex);
            }

            _adbVersion = version;
            if (version is null)
            {
                Devices.Clear();
                SelectedDevice = null;
                _storage = null;
                RaiseDeviceAndAdbState();
                if (userInitiated) ShowToast("ADB wasn't found. Browse to adb.exe or use Auto-detect.", error: true);
                return;
            }

            RaiseDeviceAndAdbState();
            await RefreshDevicesAsync(userInitiated);
            if (userInitiated) ShowToast($"ADB {version.Version} is ready.", error: false);
        }
        finally
        {
            _applyingAdb = false;
        }
    }

    // ---------------------------------------------------------------- device discovery
    public AdbDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (ReferenceEquals(_selectedDevice, value)) return;
            _selectedDevice = value;
            OnPropertyChanged();
            _storage = null;
            RaiseDeviceAndAdbState();
            if (value is { IsReady: true } && _adbVersion is not null) _ = RefreshStorageAsync();
        }
    }

    public bool HasReadyDevice => _adbVersion is not null && _selectedDevice is { IsReady: true };

    public string DeviceStateLabel
    {
        get
        {
            if (_adbVersion is null) return "ADB NOT FOUND";
            if (_selectedDevice is null) return "NO DEVICE";
            if (_selectedDevice.IsReady) return "CONNECTED";
            return _selectedDevice.State.ToLowerInvariant() switch
            {
                "unauthorized" => "APPROVAL NEEDED",
                "offline" => "OFFLINE",
                "no permissions" => "NO USB ACCESS",
                _ => _selectedDevice.State.ToUpperInvariant()
            };
        }
    }

    public Brush DeviceDotBrush
    {
        get
        {
            if (_adbVersion is null) return UiBrushes.Danger;
            if (_selectedDevice is null) return UiBrushes.Muted;
            if (_selectedDevice.IsReady) return UiBrushes.Accent;
            return _selectedDevice.State == "unauthorized" || _selectedDevice.State == "offline" ? UiBrushes.Amber : UiBrushes.Danger;
        }
    }

    public Brush DeviceStateBrush
    {
        get
        {
            if (_adbVersion is null) return UiBrushes.DangerFg;
            if (_selectedDevice is null) return UiBrushes.PendingFg;
            if (_selectedDevice.IsReady) return UiBrushes.DoneFg;
            return _selectedDevice.State == "unauthorized" || _selectedDevice.State == "offline" ? UiBrushes.QueuedFg : UiBrushes.DangerFg;
        }
    }

    public string DeviceCardTitle
    {
        get
        {
            if (_adbVersion is null) return "ADB isn't connected";
            if (_selectedDevice is null) return "Connect your Android";
            return _selectedDevice.IsReady ? _selectedDevice.ModelText : _selectedDevice.DisplayName;
        }
    }

    public string DeviceCardSubtitle
    {
        get
        {
            if (_adbVersion is null) return "No working adb.exe was found on this PC.";
            if (_selectedDevice is null) return "";
            return _selectedDevice.Detail;
        }
    }

    public string DeviceCardHint
    {
        get
        {
            if (_adbVersion is null)
                return string.IsNullOrWhiteSpace(_settings.AdbPath)
                    ? "Set the path to adb.exe in Settings, then refresh."
                    : "The selected adb.exe couldn't be started. Fix it in Settings.";
            if (_selectedDevice is null) return "Plug in an Android device via USB and enable USB debugging.";
            if (_selectedDevice.IsReady) return "";
            return _selectedDevice.State.ToLowerInvariant() switch
            {
                "unauthorized" => "Unlock the device and tap Allow on the USB debugging prompt.",
                "offline" => "Reconnect the USB cable or restart wireless debugging.",
                "no permissions" => "Check the device's USB access prompt and reconnect.",
                _ => "Reconnect the device and make sure USB debugging is enabled."
            };
        }
    }

    public bool HasDeviceBanner => !HasReadyDevice;

    public string DeviceBannerText
    {
        get
        {
            if (_adbVersion is null) return "ADB wasn't found. Set the path to adb.exe in Settings before sending.";
            if (_selectedDevice is null) return "No Android device detected. Connect one over USB with USB debugging turned on.";
            if (_selectedDevice.IsReady) return "";
            return _selectedDevice.State.ToLowerInvariant() switch
            {
                "unauthorized" => "Approve USB debugging on your Android device to start sending.",
                "offline" => "Your Android device is offline. Reconnect it and try again.",
                _ => $"This device isn't ready for transfers ({_selectedDevice.StateLabel})."
            };
        }
    }

    public string PipelinePushLabel => _selectedDevice is { IsReady: true } ? $"to {_selectedDevice.ModelText}" : "to your Android device";

    public bool HasStorage => _selectedDevice is { IsReady: true } && _storage is not null;
    public string StorageText => _storage is null ? "" : $"{Format.Bytes(_storage.AvailableBytes)} free of {Format.Bytes(_storage.TotalBytes)}";
    public double StoragePercent => _storage?.UsePercent ?? 0;

    private void RaiseDeviceAndAdbState()
    {
        OnPropertyChanged(nameof(AdbReady));
        OnPropertyChanged(nameof(AdbVersionText));
        OnPropertyChanged(nameof(AdbStatusText));
        OnPropertyChanged(nameof(ActiveAdbPathDisplay));
        OnPropertyChanged(nameof(AdbStatusBrush));
        OnPropertyChanged(nameof(AdbStatusBackground));
        OnPropertyChanged(nameof(AdbStatusBorder));
        OnPropertyChanged(nameof(IsAdbPathPending));
        OnPropertyChanged(nameof(HasReadyDevice));
        OnPropertyChanged(nameof(DeviceStateLabel));
        OnPropertyChanged(nameof(DeviceDotBrush));
        OnPropertyChanged(nameof(DeviceStateBrush));
        OnPropertyChanged(nameof(DeviceCardTitle));
        OnPropertyChanged(nameof(DeviceCardSubtitle));
        OnPropertyChanged(nameof(DeviceCardHint));
        OnPropertyChanged(nameof(HasDeviceBanner));
        OnPropertyChanged(nameof(DeviceBannerText));
        OnPropertyChanged(nameof(PipelinePushLabel));
        OnPropertyChanged(nameof(HasStorage));
        OnPropertyChanged(nameof(StorageText));
        OnPropertyChanged(nameof(StoragePercent));
        OnPropertyChanged(nameof(CanAddTransfer));
        AddTransferCommand?.RaiseCanExecuteChanged();
        RefreshDevicesCommand?.RaiseCanExecuteChanged();
    }

    private async Task DeviceTimerTickAsync()
    {
        await RefreshDevicesAsync(userInitiated: false);
        _tickCount++;
        if (_tickCount % 6 == 0) await RefreshStorageAsync();
    }

    private async Task RefreshDevicesAsync(bool userInitiated)
    {
        if (_refreshingDevices) return;
        if (_adbVersion is null)
        {
            if (Devices.Count > 0) Devices.Clear();
            if (_selectedDevice is not null) SelectedDevice = null;
            return;
        }

        _refreshingDevices = true;
        try
        {
            IReadOnlyList<AdbDevice> fresh = await _adb.ListDevicesAsync(CancellationToken.None);
            SyncDeviceList(fresh);
            if (userInitiated) await RefreshStorageAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Warn("Device refresh failed.", ex);
            if (userInitiated) ShowToast(ErrorText.Describe(ex), error: true);
        }
        finally
        {
            _refreshingDevices = false;
        }
    }

    private void SyncDeviceList(IReadOnlyList<AdbDevice> fresh)
    {
        string? previousSerial = _selectedDevice?.Serial;
        var freshSerials = fresh.Select(d => d.Serial).ToHashSet(StringComparer.Ordinal);

        for (int i = Devices.Count - 1; i >= 0; i--)
        {
            if (!freshSerials.Contains(Devices[i].Serial)) Devices.RemoveAt(i);
        }

        for (int i = 0; i < fresh.Count; i++)
        {
            AdbDevice device = fresh[i];
            int existing = -1;
            for (int j = 0; j < Devices.Count; j++)
            {
                if (Devices[j].Serial == device.Serial) { existing = j; break; }
            }
            if (existing < 0) Devices.Insert(Math.Min(i, Devices.Count), device);
            else if (!Equals(Devices[existing], device)) Devices[existing] = device;
        }

        AdbDevice? target = null;
        if (previousSerial is not null)
            target = Devices.FirstOrDefault(d => d.Serial == previousSerial);
        target ??= Devices.FirstOrDefault(d => d.IsReady) ?? Devices.FirstOrDefault();

        if (target is null)
        {
            if (_selectedDevice is not null) SelectedDevice = null;
        }
        else if (!ReferenceEquals(_selectedDevice, target))
        {
            SelectedDevice = target;
        }
    }

    private async Task RefreshStorageAsync()
    {
        AdbDevice? device = _selectedDevice;
        if (device is null || !device.IsReady || _adbVersion is null)
        {
            if (_storage is not null)
            {
                _storage = null;
                RaiseDeviceAndAdbState();
            }
            return;
        }

        StorageInfo? info = null;
        try
        {
            info = await _adb.GetStorageInfoAsync(device.Serial, CancellationToken.None);
        }
        catch (Exception ex)
        {
            AppLog.Warn("Storage query failed.", ex);
        }

        if (_selectedDevice?.Serial == device.Serial)
        {
            _storage = info;
            RaiseDeviceAndAdbState();
        }
    }

    // ---------------------------------------------------------------- queue
    public bool HasJobs => Jobs.Count > 0;
    public bool HasNoJobs => Jobs.Count == 0;
    public bool HasFinishedJobs => Jobs.Any(j => j.IsTerminal);
    public string QueueCountText => Jobs.Count switch { 0 => "", 1 => "1 transfer", _ => $"{Jobs.Count} transfers" };

    private void UpdateQueueSummary()
    {
        OnPropertyChanged(nameof(HasJobs));
        OnPropertyChanged(nameof(HasNoJobs));
        OnPropertyChanged(nameof(HasFinishedJobs));
        OnPropertyChanged(nameof(QueueCountText));
        ClearFinishedCommand?.RaiseCanExecuteChanged();
    }

    private void EnsureWorker()
    {
        if (_processing || _shuttingDown) return;
        _processing = true;
        _ = ProcessQueueAsync();
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            while (true)
            {
                if (_shuttingDown) break;
                JobItem? next = Jobs.LastOrDefault(j => j.State == JobState.Queued);
                if (next is null) break;

                using var cts = new CancellationTokenSource();
                _activeJob = next;
                _activeCts = cts;
                try
                {
                    await RunJobAsync(next, cts.Token);
                }
                finally
                {
                    _activeJob = null;
                    _activeCts = null;
                }
            }
        }
        finally
        {
            _processing = false;
            UpdateQueueSummary();
        }
    }

    private async Task RunJobAsync(JobItem job, CancellationToken ct)
    {
        string tempPath = Path.Combine(AppPaths.TempDir, job.Id.ToString("N") + ".part");
        job.BeginAttempt();
        UpdateQueueSummary();
        var clock = Stopwatch.StartNew();

        try
        {
            AppLog.Info($"Transfer start: {job.Url} -> {job.TargetSerial}:{job.TargetFolder} ({_settings.Connections} connections max)");
            DownloadPlan plan = await _downloads.InspectAsync(job.Url, _settings.Connections, ct);
            ct.ThrowIfCancellationRequested();
            job.ApplyPlan(plan);

            var downloadProgress = new Progress<DownloadProgress>(p =>
            {
                if (ReferenceEquals(_activeJob, job) && job.State == JobState.Downloading) job.UpdateDownload(p);
            });
            DownloadResult download = await _downloads.DownloadAsync(plan, tempPath, downloadProgress, ct);
            ct.ThrowIfCancellationRequested();
            job.CompleteDownload(download);

            job.BeginPush();
            UpdateQueueSummary();
            var pushProgress = new Progress<PushProgress>(p =>
            {
                if (ReferenceEquals(_activeJob, job) && job.State == JobState.Pushing) job.UpdatePush(p);
            });
            PushResult push = await _adb.PushFileAsync(job.TargetSerial, tempPath, job.TargetFolder, job.FileName, pushProgress, ct);
            job.CompletePush(push);
            clock.Stop();

            AddHistory(job, "Delivered", null, clock.Elapsed);
            ShowToast($"{job.FileName} delivered to {job.TargetDeviceName}");

            if (_settings.ScanMedia && _adbVersion is not null)
            {
                try
                {
                    using var scanCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    await _adb.ScanMediaAsync(job.TargetSerial, push.RemotePath, scanCts.Token);
                }
                catch (Exception ex)
                {
                    AppLog.Warn("Media scan request failed (ignored).", ex);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            clock.Stop();
            job.MarkCanceled();
            AddHistory(job, "Canceled", null, clock.Elapsed);
            AppLog.Info($"Transfer canceled: {job.FileName}");
        }
        catch (Exception ex)
        {
            clock.Stop();
            string message = ErrorText.Describe(ex);
            job.MarkFailed(message);
            AddHistory(job, "Failed", message, clock.Elapsed);
            AppLog.Error($"Transfer failed: {job.FileName}", ex);
        }
        finally
        {
            UpdateQueueSummary();
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                AppLog.Warn("Couldn't delete the staging file.", ex);
            }
        }
    }

    private void CancelJob(JobItem? job)
    {
        if (job is null || !job.CanCancel) return;
        if (ReferenceEquals(_activeJob, job))
        {
            try { _activeCts?.Cancel(); } catch { /* already finishing */ }
            return;
        }
        if (job.State == JobState.Queued)
        {
            job.MarkCanceled();
            AddHistory(job, "Canceled", null, TimeSpan.Zero);
            UpdateQueueSummary();
        }
    }

    private void RetryJob(JobItem? job)
    {
        if (job is null || !job.CanRetry) return;
        job.ResetForRetry();
        UpdateQueueSummary();
        EnsureWorker();
    }

    private void RemoveJob(JobItem? job)
    {
        if (job is null || !job.CanRemove) return;
        if (Jobs.Remove(job)) UpdateQueueSummary();
    }

    private void ClearFinishedJobs()
    {
        bool removed = false;
        for (int i = Jobs.Count - 1; i >= 0; i--)
        {
            if (Jobs[i].IsTerminal)
            {
                Jobs.RemoveAt(i);
                removed = true;
            }
        }
        if (removed) UpdateQueueSummary();
    }

    // ---------------------------------------------------------------- history
    public bool HasHistory => History.Count > 0;
    public bool HasNoHistory => History.Count == 0;
    public string HistoryCountText => History.Count switch { 0 => "", 1 => "1 transfer", _ => $"{History.Count} transfers" };

    private void UpdateHistorySummary()
    {
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(HasNoHistory));
        OnPropertyChanged(nameof(HistoryCountText));
        ClearHistoryCommand?.RaiseCanExecuteChanged();
    }

    private void AddHistory(JobItem job, string status, string? error, TimeSpan elapsed)
    {
        long size = status == "Delivered"
            ? job.TotalBytes ?? job.BytesPushed
            : Math.Max(job.BytesPushed, 0);
        if (size == 0 && job.TotalBytes is > 0) size = job.TotalBytes.Value;

        var entry = new HistoryEntry
        {
            FileName = job.FileName,
            Url = job.Url,
            Host = job.Host,
            DeviceSerial = job.TargetSerial,
            DeviceName = job.TargetDeviceName,
            RemotePath = job.RemotePath ?? "",
            Folder = job.TargetFolder,
            SizeBytes = size,
            Status = status,
            Error = error,
            Timestamp = DateTimeOffset.Now,
            DurationSeconds = Math.Max(0, elapsed.TotalSeconds),
            Connections = job.ConnectionsUsed
        };

        History.Insert(0, new HistoryItem(entry));
        while (History.Count > 250) History.RemoveAt(History.Count - 1);
        SaveHistory();
        UpdateHistorySummary();
    }

    private void SaveHistory() => _historyService.Save(History.Select(h => h.Entry));

    private void CopyHistoryPath(HistoryItem? item)
    {
        if (item is null || string.IsNullOrWhiteSpace(item.RemoteText)) return;
        try
        {
            Clipboard.SetText(item.RemoteText);
            ShowToast("Device path copied to the clipboard.");
        }
        catch (Exception ex)
        {
            AppLog.Warn("Clipboard write failed.", ex);
            ShowToast("Couldn't access the clipboard. Try again in a moment.", error: true);
        }
    }

    private void SendAgain(HistoryItem? item)
    {
        if (item is null) return;
        SelectedNavItem = NavItems[0];
        LinkInput = item.Url;
        if (CanAddTransfer)
        {
            AddTransfer();
        }
        else
        {
            SetInputError(DeviceBannerText);
        }
    }

    private void RemoveHistory(HistoryItem? item)
    {
        if (item is null) return;
        if (History.Remove(item))
        {
            SaveHistory();
            UpdateHistorySummary();
        }
    }

    private void ClearHistory()
    {
        if (History.Count == 0) return;
        History.Clear();
        _historyService.Save([]);
        UpdateHistorySummary();
        ShowToast("History cleared.");
    }

    // ---------------------------------------------------------------- toast & shell helpers
    public string ToastMessage => _toastMessage ?? "";
    public bool IsToastVisible => _toastVisible;
    public Brush ToastBackground => _toastError ? UiBrushes.ToastErrorBg : UiBrushes.ToastNormalBg;
    public Brush ToastBorder => _toastError ? UiBrushes.ToastErrorBorder : UiBrushes.ToastNormalBorder;
    public Brush ToastForeground => _toastError ? UiBrushes.ToastErrorFg : UiBrushes.ToastNormalFg;

    public void ShowToast(string message, bool error = false)
    {
        _toastMessage = message;
        _toastError = error;
        _toastVisible = true;
        OnPropertyChanged(nameof(ToastMessage));
        OnPropertyChanged(nameof(ToastBackground));
        OnPropertyChanged(nameof(ToastBorder));
        OnPropertyChanged(nameof(ToastForeground));
        OnPropertyChanged(nameof(IsToastVisible));
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Warn("Couldn't open folder: " + path, ex);
            ShowToast("Couldn't open that folder.", error: true);
        }
    }
}

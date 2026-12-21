using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using Microsoft.Win32;
using RingControl.App.Services;
using RingControl.App.Views;
using RingControl.Core.Live;
using RingControl.Core.Models;
using RingControl.Core.Nvr;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace RingControl.App.ViewModels;

public sealed partial class DeviceViewModel : ObservableObject, IAsyncDisposable
{
    private readonly RingSession _session;
    private readonly AppSettings _settings;
    private readonly VlcService _vlc;
    private readonly Action<string> _report;
    private readonly Func<long, DeviceRecorder?>? _findRecorder;
    private readonly SemaphoreSlim _thumbnailGate = new(3, 3);
    private readonly DispatcherTimer _uiTimer;

    private CancellationTokenSource? _cts;
    private RingLiveStream? _stream;
    private DeviceRecorder? _previewRecorder;
    private H264RtpRecorder? _recorder;
    private Media? _media;
    private VlcMediaPlayer? _player;
    private bool _sharedPreview;
    private int _liveGeneration;
    private volatile bool _recordingFailed;
    private bool _active;
    private bool _disposed;
    private DateTimeOffset _lastForcedSnapshot = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSample;
    private long _lastSampleBytes;

    public DeviceViewModel(RingDevice device, RingSession session, AppSettings settings, VlcService vlc, Action<string> report,
        Func<long, DeviceRecorder?>? findRecorder = null)
    {
        Device = device;
        _session = session;
        _settings = settings;
        _vlc = vlc;
        _report = report;
        _findRecorder = findRecorder;
        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _uiTimer.Tick += (_, _) => UpdateStats();
        MotionOn = device.MotionDetectionEnabled;
        ChimeOn = device.ChimeEnabled;
        LightOn = device.LightOn;
        SirenOn = device.SirenOn;
    }

    public RingDevice Device { get; }

    public string Name => Device.Name;

    public string ModelLabel => Device.ModelLabel;

    public string Subtitle => $"{Device.KindLabel} · {Device.ModelLabel}";

    public bool IsOnline => Device.IsOnline;

    public string StatusLabel => Device.StatusLabel;

    public string BatteryLabel => Device.BatteryLabel;

    public bool HasBattery => Device.BatteryPercent is not null;

    public bool HasLight => Device.HasLight;

    public bool HasSiren => Device.HasSiren;

    public bool HasChime => Device.IsDoorbell;

    public bool LiveViewDisabled => Device.LiveViewDisabled;

    public string? Address => Device.Address;

    public bool HasAddress => !string.IsNullOrWhiteSpace(Device.Address);

    public ObservableCollection<HealthItem> HealthItems { get; } = new();

    public ObservableCollection<EventItemViewModel> Events { get; } = new();

    public string EventCountLabel => Events.Count > 0 ? $"({Events.Count})" : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideoVisible))]
    private VlcMediaPlayer? mediaPlayer;

    [ObservableProperty]
    private ImageSource? snapshotImage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartLive))]
    [NotifyPropertyChangedFor(nameof(LiveButtonText))]
    private bool isLive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartLive))]
    [NotifyPropertyChangedFor(nameof(LiveButtonText))]
    private bool isConnecting;

    [ObservableProperty]
    private string liveStatus = "No live view";

    [ObservableProperty]
    private string? liveError;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordButtonText))]
    private bool isRecording;

    [ObservableProperty]
    private string? recordingInfo;

    [ObservableProperty]
    private bool isConverting;

    [ObservableProperty]
    private string? snapshotStatus;

    [ObservableProperty]
    private string? actionError;

    [ObservableProperty]
    private bool isBusy;

    [ObservableProperty]
    private bool lightOn;

    [ObservableProperty]
    private bool sirenOn;

    [ObservableProperty]
    private bool motionOn;

    [ObservableProperty]
    private bool chimeOn;

    [ObservableProperty]
    private bool hasEvents;

    [ObservableProperty]
    private string streamStats = string.Empty;

    [ObservableProperty]
    private string? lastRecordingPath;

    public bool IsVideoVisible => MediaPlayer is not null;

    public bool CanStartLive => !IsLive && !IsConnecting && Device.IsOnline && !Device.LiveViewDisabled;

    public string LiveButtonText => IsLive ? "Stop" : "Live view";

    public string RecordButtonText => IsRecording ? "Stop recording" : "Record";

    public async Task ActivateAsync()
    {
        if (_disposed || _active)
        {
            return;
        }

        _active = true;

        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _uiTimer.Start();
        MotionOn = Device.MotionDetectionEnabled;
        ChimeOn = Device.ChimeEnabled;

        await LoadSnapshotAsync(force: false, ct);
        await LoadHealthAsync(ct);
        await LoadEventsAsync(ct);

        _ = SnapshotLoopAsync(ct);

        // The user may have moved to another camera while the data was loading.
        if (_settings.AutoStartLive && CanStartLive && !ct.IsCancellationRequested && _active)
        {
            await StartLiveAsync();
        }
    }

    public async Task DeactivateAsync()
    {
        if (!_active)
        {
            return;
        }

        _active = false;
        _uiTimer.Stop();

        // Detach the token source before awaiting: a quick reselect of the same device
        // may start a new activation while the old stream is still closing, and this
        // method must not dispose the new CancellationTokenSource.
        var cts = _cts;
        _cts = null;

        try
        {
            cts?.Cancel();
        }
        catch
        {
            // Ignore.
        }

        await StopLiveAsync();

        cts?.Dispose();
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ActionError = null;
        try
        {
            var ct = _cts?.Token ?? CancellationToken.None;
            await LoadHealthAsync(ct);
            await LoadEventsAsync(ct);
            await LoadSnapshotAsync(force: true, ct);
            _report($"{Device.Name}: information refreshed.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoadHealthAsync(CancellationToken ct)
    {
        try
        {
            var health = await _session.RequireApi().GetHealthAsync(Device.Id, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            HealthItems.Clear();
            foreach (var item in health.Items)
            {
                HealthItems.Add(item);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write($"{Device.Name} status: {ex.Message}");
            ActionError ??= "Could not load the device status: " + ex.Message;
        }
    }

    private async Task LoadEventsAsync(CancellationToken ct)
    {
        try
        {
            var events = await _session.RequireApi().GetEventsAsync(Device, 3, ct);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            Events.Clear();
            foreach (var ringEvent in events)
            {
                Events.Add(new EventItemViewModel(this, ringEvent));
            }

            HasEvents = Events.Count > 0;
            OnPropertyChanged(nameof(EventCountLabel));

            foreach (var item in Events.ToList())
            {
                _ = LoadThumbnailAsync(item, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write($"{Device.Name} events: {ex.Message}");
            ActionError ??= "Could not load the events: " + ex.Message;
        }
    }

    private async Task LoadThumbnailAsync(EventItemViewModel item, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(item.ThumbnailUrl))
        {
            return;
        }

        var cacheFile = Path.Combine(ThumbnailCacheFolder, PathUtil.SafeFileName(item.Id, "event") + ".jpg");

        try
        {
            await _thumbnailGate.WaitAsync(ct);
            try
            {
                byte[]? bytes = null;
                if (File.Exists(cacheFile))
                {
                    bytes = await File.ReadAllBytesAsync(cacheFile, ct);
                }

                if (bytes is null || bytes.Length == 0)
                {
                    bytes = await _session.RequireApi().DownloadBytesAsync(item.ThumbnailUrl!, ct);
                    if (bytes is { Length: > 0 })
                    {
                        Directory.CreateDirectory(ThumbnailCacheFolder);
                        await File.WriteAllBytesAsync(cacheFile, bytes, ct);
                    }
                }

                if (bytes is { Length: > 0 } && !ct.IsCancellationRequested)
                {
                    item.SetThumbnail(ImageUtil.FromBytes(bytes));
                }
            }
            finally
            {
                _thumbnailGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write("Event thumbnail: " + ex.Message);
        }
    }

    private async Task LoadSnapshotAsync(bool force, CancellationToken ct)
    {
        if (!Device.MotionDetectionEnabled)
        {
            SnapshotStatus = "Enable motion detection to see snapshots.";
            return;
        }

        try
        {
            if (force && DateTimeOffset.UtcNow - _lastForcedSnapshot < TimeSpan.FromSeconds(10))
            {
                force = false;
            }

            if (force)
            {
                _lastForcedSnapshot = DateTimeOffset.UtcNow;
            }

            var bytes = await _session.RequireApi().GetSnapshotAsync(Device.Id, force, ct);
            var image = ImageUtil.FromBytes(bytes);
            if (image is null || ct.IsCancellationRequested)
            {
                return;
            }

            SnapshotImage = image;
            SnapshotStatus = "Updated at " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write($"Snapshot of {Device.Name}: {ex.Message}");
            if (force)
            {
                ActionError = "Could not get the snapshot: " + ex.Message;
            }
        }
    }

    private async Task SnapshotLoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Clamp(_settings.SnapshotIntervalSeconds, 10, 600));
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(interval, ct);
                if (IsLive || IsConnecting)
                {
                    continue;
                }

                await LoadSnapshotAsync(force: false, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Error("Snapshot loop", ex);
        }
    }

    [RelayCommand]
    private async Task ToggleLiveAsync()
    {
        if (IsConnecting)
        {
            return;
        }

        if (IsLive)
        {
            await StopLiveAsync();
        }
        else
        {
            await StartLiveAsync();
        }
    }

    private async Task StartLiveAsync()
    {
        if (IsLive || IsConnecting || _disposed)
        {
            return;
        }

        if (!Device.IsOnline)
        {
            LiveError = "The camera is offline.";
            return;
        }

        if (Device.LiveViewDisabled)
        {
            LiveError = "Live view is disabled in the Ring settings.";
            return;
        }

        if (_vlc.LibVlc is null)
        {
            LiveError = "The video player is not available: " + _vlc.InitError;
            return;
        }

        // Each attempt gets a number: a slow attempt that the user already stopped must not
        // stop (or take over) the session that replaced it.
        var generation = ++_liveGeneration;

        IsConnecting = true;
        LiveError = null;
        ActionError = null;
        LiveStatus = "Requesting access to the video…";
        StreamStats = string.Empty;
        _lastSample = default;
        _lastSampleBytes = 0;

        var ct = _cts?.Token ?? CancellationToken.None;

        try
        {
            // Ring accepts only one live session per camera. When the NVR is recording this
            // device, borrow its stream instead of asking Ring for a second one.
            var nvrRecorder = _findRecorder?.Invoke(Device.Id);
            var attach = PreviewAttachResult.NotAvailable;
            LivePreviewSource? preview = null;

            if (nvrRecorder is not null)
            {
                attach = nvrRecorder.AttachPreview(out preview);
            }

            if (attach == PreviewAttachResult.Busy)
            {
                LiveError = "The NVR is recording an event from this camera. Wait a few seconds and try again.";
                IsConnecting = false;
                return;
            }

            if (attach is PreviewAttachResult.Shared or PreviewAttachResult.Reserved)
            {
                _previewRecorder = nvrRecorder;
                _sharedPreview = attach == PreviewAttachResult.Shared;
            }

            if (attach == PreviewAttachResult.Shared)
            {
                await StartSharedPreviewAsync(nvrRecorder!, preview, generation, ct);
            }
            else
            {
                await StartDirectPreviewAsync(generation, ct);
            }
        }
        catch (OperationCanceledException)
        {
            if (generation == _liveGeneration)
            {
                await StopLiveAsync();
            }
        }
        catch (Exception ex)
        {
            if (generation == _liveGeneration)
            {
                AppLog.Error("Live view", ex);
                LiveError = ex is TimeoutException
                    ? "Ring did not respond in time. Try again."
                    : ex.Message;
                await StopLiveAsync();
            }
        }
        finally
        {
            if (generation == _liveGeneration)
            {
                IsConnecting = false;
            }
        }
    }

    private void ThrowIfSuperseded(int generation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (generation != _liveGeneration || _disposed)
        {
            throw new OperationCanceledException("The live view was stopped.");
        }
    }

    private async Task StartDirectPreviewAsync(int generation, CancellationToken ct)
    {
        var stream = new RingLiveStream(_session.RequireApi(), Device,
            message => AppLog.Write($"[live:{Device.Id}] {message}"));

        _stream = stream;
        stream.StatusChanged += OnStreamStatusChanged;
        stream.VideoPayload += OnVideoPayload;
        stream.PacketsLost += OnPacketsLost;

        await stream.StartAsync(ct);
        ThrowIfSuperseded(generation, ct);

        if (string.IsNullOrWhiteSpace(stream.SdpFilePath))
        {
            throw new InvalidOperationException("Ring did not return a valid video session.");
        }

        AppLog.Write($"[live:{Device.Id}] Opening the player with {stream.SdpFilePath} (port {stream.LocalVideoPort}).");
        await CreatePlayerAsync(stream.SdpFilePath);
        stream.ForwardEnabled = true;
        IsLive = true;
        LiveStatus = "Waiting for the camera image…";
        _report($"{Device.Name}: live view started.");
    }

    /// <summary>
    /// Plays the stream that the NVR is already recording. This avoids a second Ring session,
    /// which the camera would reject, and keeps the recording uninterrupted.
    /// </summary>
    private async Task StartSharedPreviewAsync(DeviceRecorder recorder, LivePreviewSource? source, int generation, CancellationToken ct)
    {
        recorder.PreviewSourceChanged += OnPreviewSourceChanged;
        recorder.StatusChanged += OnPreviewRecorderStatus;

        // Recording from the preview uses the NVR's video, since there is no stream of our own.
        recorder.VideoPayload += OnVideoPayload;
        recorder.PacketsLost += OnPacketsLost;

        if (source is null)
        {
            LiveStatus = "Waiting for the NVR signal…";
            source = await WaitForPreviewSourceAsync(recorder, ct);
            ThrowIfSuperseded(generation, ct);
        }

        await CreatePlayerAsync(source.SdpFilePath);
        AppLog.Write($"[live:{Device.Id}] Sharing the NVR SDP ({source.SdpFilePath}, port {source.Port}).");
        IsLive = true;
        LiveStatus = "Live view (shared with the NVR)";
        _report($"{Device.Name}: live view from the NVR.");
    }

    private async Task<LivePreviewSource> WaitForPreviewSourceAsync(DeviceRecorder recorder, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<LivePreviewSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<LivePreviewSource> handler = (_, source) => tcs.TrySetResult(source);
        recorder.PreviewSourceChanged += handler;

        try
        {
            var current = recorder.PreviewSource;
            if (current is not null)
            {
                return current;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var registration = timeout.Token.Register(() =>
                tcs.TrySetException(new TimeoutException("The NVR did not deliver the video signal in time.")));
            return await tcs.Task.ConfigureAwait(true);
        }
        finally
        {
            recorder.PreviewSourceChanged -= handler;
        }
    }

    private async Task CreatePlayerAsync(string sdpPath, CancellationToken ct = default)
    {
        if (_vlc.LibVlc is null)
        {
            throw new InvalidOperationException("The video player is not available: " + _vlc.InitError);
        }

        var media = new Media(_vlc.LibVlc, sdpPath, FromType.FromPath);

        // Do not force ":demux=sdp": LibVLC 3.x has no such demux module and would fail
        // with "unable to open the MRL". The .sdp extension is auto-detected and the
        // built-in SDP access opens the RTP stream on the advertised UDP port.
        //
        // Do not disable the clock either: ":clock-synchro=0" makes live555 abort with
        // "no data received in 10s" even while RTP packets are arriving.
        media.AddOption(":network-caching=250");

        var player = new VlcMediaPlayer(media) { EnableHardwareDecoding = false };
        player.EncounteredError += OnPlayerError;

        _media = media;
        _player = player;
        MediaPlayer = player;

        // WPF applies binding source changes on the DataBind dispatcher queue, so the
        // VideoView may not have received the player yet when this method returns. If
        // Play() runs first, LibVLC has no embedded HWND and opens its own top-level
        // window (the extra, empty-looking window). Wait until the control reports a
        // surface, forcing a layout pass and re-binding if necessary.
        await WaitForVideoSurfaceAsync(player, ct).ConfigureAwait(true);

        if (_player != player)
        {
            // A stop/cancel ran while waiting for the surface.
            throw new OperationCanceledException();
        }

        if (player.Hwnd == IntPtr.Zero)
        {
            AppLog.Write("[live] Warning: the video surface does not have an HWND yet.");
        }

        if (!player.Play())
        {
            throw new InvalidOperationException("The player could not start playback.");
        }
    }

    private async Task WaitForVideoSurfaceAsync(VlcMediaPlayer player, CancellationToken ct)
    {
        if (player.Hwnd != IntPtr.Zero)
        {
            return;
        }

        var dispatcher = Application.Current?.Dispatcher;

        for (var attempt = 0; attempt < 10 && player.Hwnd == IntPtr.Zero; attempt++)
        {
            if (_player != player || _disposed)
            {
                return;
            }

            if (dispatcher is null || dispatcher.CheckAccess())
            {
                Application.Current?.MainWindow?.UpdateLayout();
            }

            if (dispatcher is null)
            {
                await Task.Delay(25, ct).ConfigureAwait(true);
                continue;
            }

            // Let the pending DataBind operation move the player into the VideoView.
            await Dispatcher.Yield(DispatcherPriority.DataBind);

            if (_player != player || _disposed)
            {
                return;
            }

            if (Application.Current?.MainWindow is { } window)
            {
                window.UpdateLayout();
            }

            if (player.Hwnd == IntPtr.Zero)
            {
                // Rebind with the host handle already created so AttachMediaPlayer runs again.
                MediaPlayer = null;
                MediaPlayer = player;
            }
        }
    }

    private void DisposePlayer()
    {
        var player = _player;
        _player = null;

        // Detach before disposing so the VideoView never touches a disposed player.
        MediaPlayer = null;

        if (player is not null)
        {
            player.EncounteredError -= OnPlayerError;

            try
            {
                player.Stop();
            }
            catch
            {
                // Ignore.
            }

            try
            {
                player.Dispose();
            }
            catch
            {
                // Ignore.
            }
        }

        try
        {
            _media?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        _media = null;
    }

    private async Task StopLiveAsync()
    {
        _liveGeneration++;

        var previewRecorder = _previewRecorder;
        _previewRecorder = null;
        _sharedPreview = false;

        if (previewRecorder is not null)
        {
            previewRecorder.PreviewSourceChanged -= OnPreviewSourceChanged;
            previewRecorder.StatusChanged -= OnPreviewRecorderStatus;
            previewRecorder.VideoPayload -= OnVideoPayload;
            previewRecorder.PacketsLost -= OnPacketsLost;
            previewRecorder.EndPreview();
        }

        var stream = _stream;
        _stream = null;

        if (stream is not null)
        {
            stream.ForwardEnabled = false;
            stream.StatusChanged -= OnStreamStatusChanged;
            stream.VideoPayload -= OnVideoPayload;
            stream.PacketsLost -= OnPacketsLost;
        }

        DisposePlayer();

        if (stream is not null)
        {
            try
            {
                await stream.StopAsync();
            }
            catch
            {
                // Ignore.
            }

            try
            {
                await stream.DisposeAsync();
            }
            catch
            {
                // Ignore.
            }
        }

        if (IsRecording)
        {
            await StopRecordingAsync(convert: true);
        }

        IsLive = false;
        IsConnecting = false;
        LiveStatus = "No live view";
        StreamStats = string.Empty;
    }

    private void OnStreamStatusChanged(object? sender, LiveStreamStatusEventArgs e)
    {
        OnUi(() =>
        {
            if (sender != _stream)
            {
                // A session that was already replaced or stopped.
                return;
            }

            LiveStatus = e.Message;

            if (e.State == LiveStreamState.Failed)
            {
                LiveError = e.Message;
                _ = StopLiveAsync();
            }
            else if (e.State == LiveStreamState.Stopped && !IsConnecting)
            {
                // Ring or the network ended the session: do not leave a frozen player.
                LiveError = e.Message;
                _ = StopLiveAsync();
            }
        });
    }

    private void OnPlayerError(object? sender, EventArgs e)
    {
        AppLog.Write("[live] LibVLC reported a playback error.");
        OnUi(() =>
        {
            LiveError = "The player ran into a problem displaying the video.";
            _ = StopLiveAsync();
        });
    }

    /// <summary>The recorder reconnected: the SDP file and UDP port changed, so restart the player.</summary>
    private void OnPreviewSourceChanged(object? sender, LivePreviewSource source)
    {
        OnUi(() =>
        {
            if (!_sharedPreview || !IsLive || _disposed)
            {
                return;
            }

            DisposePlayer();
            _ = RestartSharedPlayerAsync(source.SdpFilePath);
        });
    }

    private async Task RestartSharedPlayerAsync(string sdpPath)
    {
        try
        {
            await CreatePlayerAsync(sdpPath);
            if (!_disposed && _sharedPreview)
            {
                LiveStatus = "Live view (shared with the NVR)";
            }
        }
        catch (OperationCanceledException)
        {
            // The live view was closed meanwhile.
        }
        catch (Exception ex)
        {
            AppLog.Error("Resume shared live view", ex);
            if (_sharedPreview)
            {
                LiveError = "Could not resume the live view: " + ex.Message;
                await StopLiveAsync();
            }
        }
    }

    private void OnPreviewRecorderStatus(object? sender, DeviceRecorderStatus status)
    {
        OnUi(() =>
        {
            if (!_sharedPreview)
            {
                return;
            }

            switch (status.State)
            {
                case DeviceRecorderState.Connecting:
                case DeviceRecorderState.Backoff:
                    LiveStatus = "The NVR is reconnecting the camera…";
                    break;
                case DeviceRecorderState.Error:
                    LiveError = "The NVR stopped receiving video: " + status.Message;
                    _ = StopLiveAsync();
                    break;
                case DeviceRecorderState.Recording when IsLive:
                    LiveStatus = "Live view (shared with the NVR)";
                    break;
            }
        });
    }

    private void OnVideoPayload(byte[] payload, uint timestamp)
    {
        var recorder = _recorder;
        if (recorder is null || _recordingFailed)
        {
            return;
        }

        try
        {
            recorder.WritePayload(payload, timestamp);
        }
        catch (Exception ex)
        {
            // Usually a full disk. Stop once, instead of failing on every packet.
            _recordingFailed = true;
            AppLog.Write("H.264 recording: " + ex.Message);
            OnUi(() =>
            {
                if (_recorder != recorder)
                {
                    return;
                }

                ActionError = "The recording stopped: " + ex.Message;
                _ = StopRecordingAsync(convert: true);
            });
        }
    }

    private void OnPacketsLost() => _recorder?.NotifyPacketLoss();

    [RelayCommand]
    private async Task ToggleRecordAsync()
    {
        if (IsRecording)
        {
            await StopRecordingAsync(convert: true);
            return;
        }

        if (!IsLive)
        {
            ActionError = "Start live view before recording.";
            return;
        }

        try
        {
            var folder = Path.Combine(GetRecordingRoot(), PathUtil.SafeFileName(Device.Name, "camera"));
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.h264");

            var recorder = new H264RtpRecorder();
            recorder.Start(path);
            _recordingFailed = false;
            _recorder = recorder;

            IsRecording = true;
            RecordingInfo = "00:00";
            _report($"{Device.Name}: recording the live view…");
        }
        catch (Exception ex)
        {
            ActionError = "Could not start recording: " + ex.Message;
        }
    }

    private async Task StopRecordingAsync(bool convert)
    {
        var recorder = _recorder;
        _recorder = null;

        if (recorder is null)
        {
            IsRecording = false;
            RecordingInfo = null;
            return;
        }

        var fps = recorder.FramesPerSecond;
        var path = recorder.Stop();
        recorder.Dispose();

        IsRecording = false;
        RecordingInfo = null;

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        if (new FileInfo(path).Length == 0)
        {
            // Nothing was received (no keyframe yet): do not leave an empty file behind.
            try
            {
                File.Delete(path);
            }
            catch
            {
                // Ignore.
            }

            _report($"{Device.Name}: nothing was recorded (no video was received).");
            return;
        }

        LastRecordingPath = path;

        if (!convert || _vlc.LibVlc is null)
        {
            _report("Recording saved: " + path);
            return;
        }

        IsConverting = true;
        _report("Converting the recording to MP4…");

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            var mp4 = await _vlc.RemuxToMp4Async(path, fps, timeout.Token);

            try
            {
                File.Delete(path);
            }
            catch
            {
                // Keep the raw file if it cannot be removed.
            }

            LastRecordingPath = mp4;
            _report("Recording saved: " + mp4);
        }
        catch (Exception ex)
        {
            AppLog.Error("Recording conversion", ex);
            _report("The recording was saved in H.264 format (MP4 could not be created): " + Path.GetFileName(path));
        }
        finally
        {
            IsConverting = false;
        }
    }

    [RelayCommand]
    private async Task SaveSnapshotAsync()
    {
        if (SnapshotImage is not BitmapSource source)
        {
            ActionError = "There is no snapshot to save yet.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = "Save snapshot",
            Filter = "JPEG image (*.jpg)|*.jpg",
            FileName = $"{PathUtil.SafeFileName(Device.Name, "camera")}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.jpg",
            InitialDirectory = GetSnapshotRoot(),
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var encoder = new JpegBitmapEncoder { QualityLevel = 92 };
            encoder.Frames.Add(BitmapFrame.Create(source));
            await using var stream = File.Create(dialog.FileName);
            encoder.Save(stream);
            _report("Snapshot saved: " + dialog.FileName);
        }
        catch (Exception ex)
        {
            ActionError = "Could not save the snapshot: " + ex.Message;
        }
    }

    [RelayCommand]
    private void OpenRecordingsFolder()
    {
        try
        {
            var folder = GetRecordingRoot();
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ActionError = "Could not open the folder: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task ToggleLightAsync()
    {
        if (!Device.HasLight)
        {
            return;
        }

        var target = !LightOn;
        await RunActionAsync(
            () => _session.RequireApi().SetLightAsync(Device.Id, target),
            () => LightOn = target,
            target ? "turn on the light" : "turn off the light");
    }

    [RelayCommand]
    private async Task ToggleSirenAsync()
    {
        if (!Device.HasSiren)
        {
            return;
        }

        var target = !SirenOn;
        await RunActionAsync(
            () => _session.RequireApi().SetSirenAsync(Device.Id, target),
            () => SirenOn = target,
            target ? "turn on the siren" : "turn off the siren");
    }

    [RelayCommand]
    private async Task ToggleMotionAsync()
    {
        var target = !MotionOn;
        await RunActionAsync(
            () => _session.RequireApi().SetMotionDetectionAsync(Device.Id, target),
            () =>
            {
                MotionOn = target;
                Device.MotionDetectionEnabled = target;
            },
            target ? "enable motion detection" : "disable motion detection");

        if (target)
        {
            _ = LoadSnapshotAsync(force: true, _cts?.Token ?? CancellationToken.None);
        }
    }

    [RelayCommand]
    private async Task ToggleChimeAsync()
    {
        var target = !ChimeOn;
        await RunActionAsync(
            () => _session.RequireApi().SetChimeAsync(Device.Id, target),
            () =>
            {
                ChimeOn = target;
                Device.ChimeEnabled = target;
            },
            target ? "turn on the doorbell" : "turn off the doorbell");
    }

    [RelayCommand]
    private void DismissError() => ActionError = null;

    private async Task RunActionAsync(Func<Task> action, Action apply, string description)
    {
        try
        {
            ActionError = null;
            await action();
            apply();
            _report($"{Device.Name}: {description}.");
        }
        catch (Exception ex)
        {
            AppLog.Error("Action " + description, ex);
            ActionError = $"Could not {description}: {ex.Message}";
        }
    }

    public async Task PlayEventAsync(EventItemViewModel item)
    {
        if (item.IsBusy)
        {
            return;
        }

        item.IsBusy = true;
        item.Status = "Fetching recording…";

        try
        {
            var url = await ResolveClipUrlAsync(item.Event);
            if (string.IsNullOrWhiteSpace(url))
            {
                item.Status = "Ring has no recording for this event.";
                return;
            }

            item.Status = null;
            var window = new ClipWindow(_vlc, url, $"{item.KindLabel} · {item.TimeLabel}")
            {
                Owner = Application.Current?.MainWindow,
            };

            window.Show();
        }
        catch (Exception ex)
        {
            item.Status = "Could not open the recording: " + ex.Message;
        }
        finally
        {
            item.IsBusy = false;
        }
    }

    public async Task SaveEventAsync(EventItemViewModel item)
    {
        if (item.IsBusy)
        {
            return;
        }

        var folder = GetRecordingRoot();
        Directory.CreateDirectory(folder);

        var dialog = new SaveFileDialog
        {
            Title = "Save recording",
            Filter = "MP4 video (*.mp4)|*.mp4",
            FileName = $"{PathUtil.SafeFileName(Device.Name, "camera")}_{item.Event.CreatedAt.ToLocalTime():yyyy-MM-dd_HH-mm-ss}_{PathUtil.SafeFileName(item.KindLabel, "event")}.mp4",
            InitialDirectory = folder,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        item.IsBusy = true;
        item.Status = "Fetching recording…";

        try
        {
            var url = await ResolveClipUrlAsync(item.Event);
            if (string.IsNullOrWhiteSpace(url))
            {
                item.Status = "Ring has no recording for this event.";
                return;
            }

            var progress = new Progress<double>(p => item.Status = $"Downloading… {p * 100:0}%");
            var ct = _cts?.Token ?? CancellationToken.None;
            await _session.RequireApi().DownloadFileAsync(url, dialog.FileName, progress, ct);

            item.Status = "Saved";
            _report("Recording saved: " + dialog.FileName);
        }
        catch (OperationCanceledException)
        {
            item.Status = null;
        }
        catch (Exception ex)
        {
            AppLog.Error("Recording download", ex);
            item.Status = "Could not save: " + ex.Message;
        }
        finally
        {
            item.IsBusy = false;
        }
    }

    private async Task<string?> ResolveClipUrlAsync(RingEvent ringEvent)
    {
        if (!string.IsNullOrWhiteSpace(ringEvent.PlaybackUrl))
        {
            return ringEvent.PlaybackUrl;
        }

        if (string.IsNullOrWhiteSpace(ringEvent.Id))
        {
            return null;
        }

        return await _session.RequireApi().GetClipUrlAsync(ringEvent.Id);
    }

    private void UpdateStats()
    {
        if (_sharedPreview && _previewRecorder is { IsRunning: false })
        {
            LiveError = "The NVR stopped and the live view was closed.";
            _ = StopLiveAsync();
        }

        var recorder = _recorder;
        if (recorder is { IsRecording: true })
        {
            var elapsed = recorder.Duration;
            RecordingInfo = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00} · {PathUtil.FormatBytes(recorder.BytesWritten)}";
        }

        var stream = _stream;
        if (stream is not null)
        {
            var now = DateTimeOffset.UtcNow;
            var bytes = stream.ByteCount;

            if (_lastSample != default)
            {
                var seconds = (now - _lastSample).TotalSeconds;
                if (seconds > 0)
                {
                    var kbps = (bytes - _lastSampleBytes) * 8 / 1000.0 / seconds;
                    StreamStats = $"{kbps:0} kbps · {stream.Uptime:mm\\:ss}";
                }
            }

            _lastSample = now;
            _lastSampleBytes = bytes;
        }
    }

    private string GetRecordingRoot()
    {
        var folder = Environment.ExpandEnvironmentVariables(_settings.RecordingFolder);
        return string.IsNullOrWhiteSpace(folder) ? AppSettings.DefaultRecordingFolder : folder;
    }

    private static string GetSnapshotRoot()
    {
        var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(pictures))
        {
            pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
        }

        return pictures;
    }

    private static string ThumbnailCacheFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RingControl", "thumbs");

    private static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await DeactivateAsync();

        _uiTimer.Stop();
        _thumbnailGate.Dispose();
    }
}

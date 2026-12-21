using RingControl.Core.Api;
using RingControl.Core.Models;

namespace RingControl.Core.Nvr;

/// <summary>
/// Runs the NVR for a set of Ring devices: one <see cref="DeviceRecorder"/> per camera,
/// plus the retention policy. Cross-platform: it only depends on the Core library, so the
/// same engine powers the Linux daemon and the Windows GUI.
/// </summary>
public sealed class NvrEngine : IAsyncDisposable
{
    private readonly RingApiClient _api;
    private readonly NvrOptions _options;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();

    // Replaced, never modified: the UI, the retention task and the status loop read it freely.
    private volatile DeviceRecorder[] _recorders = Array.Empty<DeviceRecorder>();

    private Task? _retentionTask;
    private bool _started;

    public NvrEngine(RingApiClient api, NvrOptions options, Action<string>? log = null)
    {
        _api = api;
        _options = options;
        _log = log;
        _options.Normalize();
        Storage = new NvrStorage(_options.RootFolder);
    }

    public NvrOptions Options => _options;

    public NvrStorage Storage { get; }

    public IReadOnlyList<DeviceRecorder> Recorders => _recorders;

    public event EventHandler<DeviceRecorderStatus>? StatusChanged;

    public event EventHandler<string>? Message;

    public async Task StartAsync(IReadOnlyList<RingDevice> devices, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return;
            }

            if (_cts.IsCancellationRequested)
            {
                throw new InvalidOperationException("A stopped NVR engine cannot be started again.");
            }

            Directory.CreateDirectory(_options.RootFolder);
            _started = true;
            await SyncCoreAsync(devices).ConfigureAwait(false);
            _retentionTask = Task.Run(() => RetentionLoopAsync(_cts.Token), CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Reconciles the running recorders with the current device list: recorders for cameras
    /// that went offline (or were removed from the account) are stopped, new cameras are
    /// started and recorders that died are restarted. Called periodically by the daemon and
    /// by the desktop app so the NVR survives Ring outages.
    /// </summary>
    public async Task SyncDevicesAsync(IReadOnlyList<RingDevice> devices, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                await SyncCoreAsync(devices).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task SyncCoreAsync(IReadOnlyList<RingDevice> devices)
    {
        var selected = SelectDevices(devices);

        foreach (var recorder in _recorders)
        {
            if (selected.Any(d => d.Id == recorder.Device.Id))
            {
                continue;
            }

            Log($"NVR disabled for {recorder.Device.Name} (offline or no longer selected).");
            _recorders = _recorders.Where(r => r != recorder).ToArray();
            await ShutDownAsync(recorder).ConfigureAwait(false);
        }

        foreach (var device in selected)
        {
            if (GetRecorder(device.Id) is { } existing)
            {
                if (!existing.IsRunning)
                {
                    Log($"Restarting the NVR for {device.Name}.");
                    await existing.StartAsync().ConfigureAwait(false);
                }

                continue;
            }

            var recorder = new DeviceRecorder(_api, device, _options, Storage, Log);
            recorder.StatusChanged += OnRecorderStatus;
            _recorders = _recorders.Append(recorder).ToArray();
            await recorder.StartAsync().ConfigureAwait(false);
            Log($"NVR enabled for {device.Name} ({_options.Mode}).");
        }

        if (_recorders.Length == 0)
        {
            Log("No cameras available for the NVR (offline or filtered by settings).");
        }
    }

    private List<RingDevice> SelectDevices(IReadOnlyList<RingDevice> devices) => devices
        .Where(d => d.IsOnline && !d.LiveViewDisabled && _options.Includes(d.Id))
        .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
        .Take(_options.MaxConcurrentStreams)
        .ToList();

    private async Task ShutDownAsync(DeviceRecorder recorder)
    {
        recorder.StatusChanged -= OnRecorderStatus;

        try
        {
            await recorder.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log($"Error stopping {recorder.Device.Name}: {ex.Message}");
        }
    }

    public DeviceRecorder? GetRecorder(long deviceId)
        => _recorders.FirstOrDefault(r => r.Device.Id == deviceId);

    public bool IsRecording(long deviceId)
        => GetRecorder(deviceId)?.State == DeviceRecorderState.Recording;

    public async Task<bool> RecordNowAsync(long deviceId, TimeSpan duration,
        RecordingTrigger trigger = RecordingTrigger.Manual, CancellationToken ct = default)
    {
        var recorder = GetRecorder(deviceId);
        return recorder is not null && await recorder.RecordNowAsync(duration, trigger, null, ct).ConfigureAwait(false);
    }

    public NvrStorageUsage GetUsage() => Storage.GetUsage();

    public IReadOnlyList<NvrClip> ListClips(long? deviceId = null) => Storage.ListClips(deviceId);

    public int EnforceRetention()
    {
        var active = _recorders.SelectMany(r => r.ActiveFiles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Storage.EnforceRetention(_options, active);
    }

    private async Task RetentionLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var removed = EnforceRetention();
                    if (removed > 0)
                    {
                        Log($"Retention: deleted {removed} old recording(s).");
                    }
                }
                catch (Exception ex)
                {
                    Log("Error applying retention: " + ex.Message);
                }

                await Task.Delay(TimeSpan.FromMinutes(10), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private void OnRecorderStatus(object? sender, DeviceRecorderStatus status)
        => StatusChanged?.Invoke(this, status);

    private void Log(string message)
    {
        _log?.Invoke(message);

        try
        {
            Message?.Invoke(this, message);
        }
        catch
        {
            // A UI handler must never break the NVR.
        }
    }

    public async Task StopAsync()
    {
        _cts.Cancel();

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _started = false;

            if (_retentionTask is not null)
            {
                await _retentionTask.ConfigureAwait(false);
                _retentionTask = null;
            }

            // In parallel: closing a camera takes a few seconds and systemd limits the total.
            var recorders = _recorders;
            _recorders = Array.Empty<DeviceRecorder>();
            await Task.WhenAll(recorders.Select(ShutDownAsync)).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}

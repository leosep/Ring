using RingControl.Core.Api;
using RingControl.Core.Live;
using RingControl.Core.Media;
using RingControl.Core.Models;

namespace RingControl.Core.Nvr;

public enum DeviceRecorderState
{
    Stopped,
    Connecting,
    Recording,
    Backoff,
    Error,
}

/// <summary>Result of asking a recorder to lend its camera stream to the desktop preview.</summary>
public enum PreviewAttachResult
{
    /// <summary>The recorder is not running; the caller can open its own Ring session.</summary>
    NotAvailable,

    /// <summary>The recorder stream is shared: RTP is forwarded to the local SDP endpoint.</summary>
    Shared,

    /// <summary>The recorder keeps running but will not open new streams while the preview is active.</summary>
    Reserved,

    /// <summary>The recorder is recording a short event clip; the caller should try again shortly.</summary>
    Busy,
}

/// <summary>Local SDP endpoint that receives the RTP packets of a recorder stream.</summary>
public sealed record LivePreviewSource(string SdpFilePath, int Port, int PayloadType);

public sealed record DeviceRecorderStatus(
    long DeviceId,
    string DeviceName,
    DeviceRecorderState State,
    string Message,
    string? CurrentFile,
    double CurrentSeconds,
    long CurrentBytes,
    int ClipsRecorded,
    DateTimeOffset? LastClipAt)
{
    public string StateLabel => State switch
    {
        DeviceRecorderState.Connecting => "Connecting",
        DeviceRecorderState.Recording => "Recording",
        DeviceRecorderState.Backoff => "Retrying",
        DeviceRecorderState.Error => "Error",
        _ => "Stopped",
    };
}

/// <summary>
/// Records one Ring camera. It owns a Ring live-view session, writes H.264 RTP straight
/// into fragmented MP4 files and reconnects automatically. Used by both the Linux daemon
/// and the Windows GUI.
/// </summary>
public sealed class DeviceRecorder : IAsyncDisposable
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(5);

    /// <summary>A session that lasted this long was working; reconnect without waiting.</summary>
    private static readonly TimeSpan HealthySession = TimeSpan.FromSeconds(60);

    /// <summary>A session that delivers no packet for this long is considered dead.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(20);

    private readonly RingApiClient _api;
    private readonly NvrStorage _storage;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _recordGate = new(1, 1);
    private readonly object _sync = new();
    private readonly H264ParameterSets _parameterSets = new();

    private CancellationTokenSource _cts = new();
    private Task? _loopTask;
    private RingLiveStream? _stream;

    // Copy-on-write: the network thread iterates it without taking the lock.
    private volatile Recording[] _recordings = Array.Empty<Recording>();
    private Recording? _current;

    private volatile bool _streamFailed;
    private volatile bool _previewWanted;
    private int _clipsRecorded;
    private DateTimeOffset? _lastClipAt;
    private DeviceRecorderState _state = DeviceRecorderState.Stopped;
    private string _message = "Stopped";

    private DateTimeOffset _streamOpenedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _streamClosedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _eventClipStartedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _eventClipEndsAt = DateTimeOffset.MinValue;

    public DeviceRecorder(RingApiClient api, RingDevice device, NvrOptions options, NvrStorage storage, Action<string>? log = null)
    {
        _api = api;
        Device = device;
        Options = options;
        _storage = storage;
        _log = log;
    }

    public RingDevice Device { get; }

    public NvrOptions Options { get; }

    public event EventHandler<DeviceRecorderStatus>? StatusChanged;

    /// <summary>
    /// Raised when a shared preview endpoint becomes available, including after the recorder
    /// reconnects (the SDP file and UDP port change on every new Ring session).
    /// </summary>
    public event EventHandler<LivePreviewSource>? PreviewSourceChanged;

    /// <summary>The camera video, in order, while the recorder has a session open.</summary>
    public event Action<byte[], uint>? VideoPayload;

    /// <summary>Raised when packets were lost, before the next <see cref="VideoPayload"/>.</summary>
    public event Action? PacketsLost;

    /// <summary>Files being written right now. Retention must never delete them.</summary>
    public IReadOnlyList<string> ActiveFiles => _recordings.Select(r => r.Clip.FilePath).ToList();

    public DeviceRecorderState State
    {
        get
        {
            lock (_sync)
            {
                return _state;
            }
        }
    }

    public bool IsRunning => _loopTask is { IsCompleted: false };

    /// <summary>The current local endpoint of the recorder stream, or null when it is not streaming.</summary>
    public LivePreviewSource? PreviewSource
    {
        get
        {
            var stream = CurrentStream;
            var sdp = stream?.SdpFilePath;
            return stream is not null && !string.IsNullOrWhiteSpace(sdp)
                ? new LivePreviewSource(sdp, stream.LocalVideoPort, stream.VideoPayloadType)
                : null;
        }
    }

    private RingLiveStream? CurrentStream
    {
        get
        {
            lock (_sync)
            {
                return _stream;
            }
        }
    }

    /// <summary>
    /// Asks the recorder to lend its camera stream to the desktop player. Ring only allows one
    /// live session per camera, so sharing the recording stream is the only way to watch the
    /// camera while the NVR records it. The caller must call <see cref="EndPreview"/> when done.
    /// </summary>
    public PreviewAttachResult AttachPreview(out LivePreviewSource? source)
    {
        source = null;

        if (!IsRunning)
        {
            return PreviewAttachResult.NotAvailable;
        }

        if (Options.Mode == NvrMode.Events)
        {
            // Event clips are short-lived. Sharing their stream would end the preview when the
            // clip closes, so instead the recorder pauses event recording while the user watches.
            if (CurrentStream is not null)
            {
                return PreviewAttachResult.Busy;
            }

            _previewWanted = true;
            return PreviewAttachResult.Reserved;
        }

        _previewWanted = true;

        var stream = CurrentStream;
        source = PreviewSource;
        if (stream is not null && source is not null)
        {
            stream.ForwardEnabled = true;
        }

        return PreviewAttachResult.Shared;
    }

    /// <summary>Stops lending the stream. Recording is not affected.</summary>
    public void EndPreview()
    {
        _previewWanted = false;

        if (CurrentStream is { } stream)
        {
            stream.ForwardEnabled = false;
        }
    }

    public Task StartAsync()
    {
        if (IsRunning)
        {
            return Task.CompletedTask;
        }

        if (_cts.IsCancellationRequested)
        {
            _cts = new CancellationTokenSource();
        }

        var ct = _cts.Token;
        _loopTask = Task.Run(() => RunAsync(ct), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _cts.Cancel();

        var task = _loopTask;
        _loopTask = null;

        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(false);
            }
            catch
            {
                // The loop reports its own errors.
            }
        }

        // A manual recording runs outside the loop: wait until it has let go of the camera.
        await _recordGate.WaitAsync().ConfigureAwait(false);
        try
        {
            CloseAllRecordings();
            await CloseStreamAsync().ConfigureAwait(false);
        }
        finally
        {
            _recordGate.Release();
        }

        SetState(DeviceRecorderState.Stopped, "Stopped");
    }

    private async Task RunAsync(CancellationToken ct)
    {
        string? error = null;

        try
        {
            if (Options.Mode == NvrMode.Events)
            {
                await RunEventsAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await RunContinuousAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            Log("Recording loop stopped: " + ex);
            error = "Error: " + ex.Message;
        }

        if (error is not null)
        {
            SetState(DeviceRecorderState.Error, error);
        }
    }

    private async Task RunContinuousAsync(CancellationToken ct)
    {
        // "Both": event clips are cut from the same session that records continuously.
        var eventsTask = Options.Mode == NvrMode.Both
            ? Task.Run(() => RunEventsAsync(ct), CancellationToken.None)
            : Task.CompletedTask;

        var backoff = MinBackoff;

        while (!ct.IsCancellationRequested)
        {
            string? error = null;
            var openedAt = DateTimeOffset.UtcNow;

            try
            {
                await OpenStreamAsync(ct).ConfigureAwait(false);
                openedAt = DateTimeOffset.UtcNow;
                await RecordSegmentsAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Normal shutdown.
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Log("Continuous recording error: " + ex.Message);
            }

            CloseAllRecordings();
            await CloseStreamAsync().ConfigureAwait(false);

            if (ct.IsCancellationRequested)
            {
                break;
            }

            if (DateTimeOffset.UtcNow - openedAt >= HealthySession)
            {
                backoff = MinBackoff;

                if (error is null)
                {
                    // Ring ends long sessions routinely: reconnect right away.
                    continue;
                }
            }

            SetState(DeviceRecorderState.Backoff,
                $"Retrying in {(int)backoff.TotalSeconds} s: {error ?? "the video session ended early"}");

            try
            {
                await Task.Delay(backoff, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 120));
        }

        await eventsTask.ConfigureAwait(false);
    }

    /// <summary>Records consecutive segments until the video session ends.</summary>
    private async Task RecordSegmentsAsync(CancellationToken ct)
    {
        var segment = TimeSpan.FromMinutes(Options.SegmentMinutes);
        var watchdog = new StallWatchdog(this);
        var current = StartRecording(RecordingTrigger.Continuous, null, primary: true);
        Recording? next = null;
        var nextSince = DateTimeOffset.MinValue;

        while (!_streamFailed)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);

            current.ThrowIfFailed();
            next?.ThrowIfFailed();
            RaiseStatus();

            if (watchdog.IsStalled())
            {
                Log("The camera stopped sending video; reconnecting.");
                return;
            }

            if (next is null)
            {
                if (current.Writer.Duration >= segment)
                {
                    // A file can only start at a keyframe. Keep writing the old segment until
                    // the new one has started, so nothing is lost between the two.
                    next = StartRecording(RecordingTrigger.Continuous, null, primary: false);
                    nextSince = DateTimeOffset.UtcNow;
                }
            }
            else if (next.Writer.HasStarted || DateTimeOffset.UtcNow - nextSince > TimeSpan.FromSeconds(15))
            {
                var finished = current;
                current = next;
                next = null;

                lock (_sync)
                {
                    _current = current;
                }

                CloseRecording(finished);
                SetState(DeviceRecorderState.Recording, "Recording " + Path.GetFileName(current.Clip.FilePath));
            }
        }
    }

    private async Task RunEventsAsync(CancellationToken ct)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        var backoff = TimeSpan.FromSeconds(10);

        await SeedKnownEventsAsync(known, ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Options.EventPollSeconds), ct).ConfigureAwait(false);

                var events = await _api.GetEventsAsync(Device, 1, ct).ConfigureAwait(false);
                var candidates = new List<RingEvent>();

                foreach (var ringEvent in events.OrderBy(e => e.CreatedAt))
                {
                    if (string.IsNullOrWhiteSpace(ringEvent.Id) || !known.Add(ringEvent.Id))
                    {
                        continue;
                    }

                    // Do not chase events that Ring reports late: only fresh ones start a clip.
                    if (DateTimeOffset.UtcNow - ringEvent.CreatedAt > TimeSpan.FromMinutes(2))
                    {
                        continue;
                    }

                    if (IsTrigger(ringEvent) && !IsAlreadyRecorded(ringEvent))
                    {
                        candidates.Add(ringEvent);
                    }
                }

                if (known.Count > 500)
                {
                    // Ring only returns the latest events, so older ids are no longer needed.
                    known.IntersectWith(events.Select(e => e.Id).ToList());
                }

                var trigger = candidates.FirstOrDefault();
                if (trigger is not null)
                {
                    Log($"Event {trigger.KindLabel} ({trigger.Id}); recording {Options.EventClipSeconds} s.");
                    var duration = TimeSpan.FromSeconds(Options.EventClipSeconds);

                    if (Options.Mode == NvrMode.Both)
                    {
                        await RecordSharedClipAsync(duration, TriggerFor(trigger), trigger.Id, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await RecordClipAsync(duration, TriggerFor(trigger), trigger.Id, ct).ConfigureAwait(false);
                    }
                }

                backoff = TimeSpan.FromSeconds(10);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Recordings clean up after themselves; one may even be running (a manual clip,
                // or the continuous segment) and must not be cut by a failed poll.
                Log("Event recording error: " + ex.Message);
                if (Options.Mode == NvrMode.Events && _recordings.Length == 0)
                {
                    SetState(DeviceRecorderState.Backoff, $"Retrying in {(int)backoff.TotalSeconds} s: {ex.Message}");
                }

                try
                {
                    await Task.Delay(backoff, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 300));
            }
        }
    }

    private async Task SeedKnownEventsAsync(HashSet<string> known, CancellationToken ct)
    {
        try
        {
            var events = await _api.GetEventsAsync(Device, 1, ct).ConfigureAwait(false);
            foreach (var ringEvent in events)
            {
                if (!string.IsNullOrWhiteSpace(ringEvent.Id))
                {
                    known.Add(ringEvent.Id);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log("Could not read the initial events: " + ex.Message);
        }
    }

    /// <summary>
    /// Ring reports an event for our own video sessions, and events that happen during a clip
    /// arrive after it ends. Neither must start another clip (with "record live views" on,
    /// the NVR would otherwise trigger itself forever).
    /// </summary>
    private bool IsAlreadyRecorded(RingEvent ringEvent)
    {
        var at = ringEvent.CreatedAt;

        if (TriggerFor(ringEvent) == RecordingTrigger.OnDemand)
        {
            if (_streamOpenedAt == DateTimeOffset.MinValue)
            {
                return false;
            }

            var margin = TimeSpan.FromSeconds(15);
            var sessionEnd = CurrentStream is not null ? DateTimeOffset.UtcNow : _streamClosedAt;
            return at >= _streamOpenedAt - margin && at <= sessionEnd + margin;
        }

        return at >= _eventClipStartedAt && at <= _eventClipEndsAt - TimeSpan.FromSeconds(5);
    }

    private bool IsTrigger(RingEvent ringEvent)
    {
        return ringEvent.Kind.ToLowerInvariant() switch
        {
            "ding" => Options.RecordOnDing,
            "motion" => Options.RecordOnMotion,
            "on_demand" or "on_demand_link" => Options.RecordOnDemand,
            _ => false,
        };
    }

    private static RecordingTrigger TriggerFor(RingEvent ringEvent) => ringEvent.Kind.ToLowerInvariant() switch
    {
        "ding" => RecordingTrigger.Ding,
        "motion" => RecordingTrigger.Motion,
        "on_demand" or "on_demand_link" => RecordingTrigger.OnDemand,
        _ => RecordingTrigger.Manual,
    };

    /// <summary>
    /// Records a one-off clip. Returns false when it could not start because a recording is
    /// already in progress or the camera is being watched; errors are thrown.
    /// </summary>
    public async Task<bool> RecordNowAsync(TimeSpan duration, RecordingTrigger trigger = RecordingTrigger.Manual,
        string? eventId = null, CancellationToken ct = default)
    {
        if (Options.Mode != NvrMode.Events)
        {
            // Continuous mode is already recording; a manual clip would fight the segmenter.
            return false;
        }

        if (_recordings.Length > 0)
        {
            return false;
        }

        // Stopping the recorder also has to end a manual clip.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        return await RecordClipAsync(duration, trigger, eventId, linked.Token).ConfigureAwait(false);
    }

    private async Task<bool> RecordClipAsync(TimeSpan duration, RecordingTrigger trigger, string? eventId, CancellationToken ct)
    {
        await _recordGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_recordings.Length > 0)
            {
                return false;
            }

            if (_previewWanted)
            {
                // The desktop is watching the camera with its own Ring session; opening a
                // second one would fail. Skip this event instead of fighting for the device.
                Log("Skipping event recording: a live view is active.");
                return false;
            }

            try
            {
                await OpenStreamAsync(ct).ConfigureAwait(false);
                var recording = StartRecording(trigger, eventId, primary: true);
                await WaitForClipAsync(recording, duration, ct).ConfigureAwait(false);
            }
            finally
            {
                CloseAllRecordings();
                await CloseStreamAsync().ConfigureAwait(false);
                SetState(DeviceRecorderState.Stopped, "Waiting…");
            }

            return true;
        }
        finally
        {
            _recordGate.Release();
        }
    }

    /// <summary>Records an event clip from the session that is already recording continuously.</summary>
    private async Task RecordSharedClipAsync(TimeSpan duration, RecordingTrigger trigger, string? eventId, CancellationToken ct)
    {
        if (_recordings.Length == 0)
        {
            Log("Skipping the event clip: the camera is reconnecting.");
            return;
        }

        var recording = StartRecording(trigger, eventId, primary: false);
        try
        {
            await WaitForClipAsync(recording, duration, ct).ConfigureAwait(false);
        }
        finally
        {
            CloseRecording(recording);
        }
    }

    private async Task WaitForClipAsync(Recording recording, TimeSpan duration, CancellationToken ct)
    {
        var watchdog = new StallWatchdog(this);
        var startLimit = DateTimeOffset.UtcNow.AddSeconds(15);
        DateTimeOffset? deadline = null;
        _eventClipStartedAt = DateTimeOffset.UtcNow;
        _eventClipEndsAt = _eventClipStartedAt + duration;

        try
        {
            // The recording leaves the list when the shared video session ends.
            while (!_streamFailed && _recordings.Contains(recording))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);

                recording.ThrowIfFailed();
                RaiseStatus();

                if (deadline is null && (recording.Writer.HasStarted || DateTimeOffset.UtcNow > startLimit))
                {
                    // The requested length counts from the first recorded picture.
                    deadline = DateTimeOffset.UtcNow + duration;
                    _eventClipEndsAt = deadline.Value;
                }

                if (DateTimeOffset.UtcNow >= deadline)
                {
                    break;
                }

                if (watchdog.IsStalled())
                {
                    Log("The camera stopped sending video during the recording.");
                    break;
                }
            }
        }
        finally
        {
            _eventClipEndsAt = DateTimeOffset.UtcNow;
        }
    }

    private async Task OpenStreamAsync(CancellationToken ct)
    {
        if (CurrentStream is not null)
        {
            return;
        }

        _streamFailed = false;
        _parameterSets.Reset();
        _streamOpenedAt = DateTimeOffset.UtcNow;
        SetState(DeviceRecorderState.Connecting, "Connecting to the camera…");

        var stream = new RingLiveStream(_api, Device, Log);
        stream.StatusChanged += OnStreamStatusChanged;
        stream.VideoPayload += OnVideoPayload;
        stream.PacketsLost += OnPacketsLost;

        lock (_sync)
        {
            _stream = stream;
        }

        await stream.StartAsync(ct).ConfigureAwait(false);
        Log("Video session started.");

        if (_previewWanted)
        {
            stream.ForwardEnabled = true;
            RaisePreviewSource(stream);
        }

        // Give the camera a moment to deliver the first packet before declaring success.
        var deadline = DateTimeOffset.UtcNow + StallTimeout;
        while (stream.PacketCount == 0 && DateTimeOffset.UtcNow < deadline && !_streamFailed)
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
        }

        if (stream.PacketCount == 0)
        {
            throw _streamFailed
                ? new InvalidOperationException("Ring closed the video session before the camera sent video.")
                : new TimeoutException("The camera did not send video in time.");
        }
    }

    private async Task CloseStreamAsync()
    {
        RingLiveStream? stream;
        lock (_sync)
        {
            stream = _stream;
            _stream = null;
        }

        if (stream is null)
        {
            return;
        }

        stream.StatusChanged -= OnStreamStatusChanged;
        stream.VideoPayload -= OnVideoPayload;
        stream.PacketsLost -= OnPacketsLost;

        try
        {
            await stream.StopAsync().ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown errors.
        }

        _streamClosedAt = DateTimeOffset.UtcNow;
    }

    private void OnStreamStatusChanged(object? sender, LiveStreamStatusEventArgs e)
    {
        // The handler is detached before the recorder stops a session itself, so "stopped"
        // here means that Ring or the network ended it.
        if (e.State is LiveStreamState.Failed or LiveStreamState.Stopped)
        {
            _streamFailed = true;
            Log("Video session ended: " + e.Message);
        }
    }

    private void OnVideoPayload(byte[] payload, uint timestamp)
    {
        _parameterSets.Observe(payload);

        foreach (var recording in _recordings)
        {
            recording.Write(payload, timestamp);
        }

        try
        {
            VideoPayload?.Invoke(payload, timestamp);
        }
        catch
        {
            // A preview handler must never break recording.
        }
    }

    private void OnPacketsLost()
    {
        foreach (var recording in _recordings)
        {
            recording.Writer.NotifyPacketLoss();
        }

        try
        {
            PacketsLost?.Invoke();
        }
        catch
        {
            // A preview handler must never break recording.
        }
    }

    /// <param name="primary">Whether this recording is the one shown in the status.</param>
    private Recording StartRecording(RecordingTrigger trigger, string? eventId, bool primary)
    {
        var started = DateTimeOffset.Now;
        var path = _storage.CreateClipPath(Device.Id, Device.Name, started, trigger);
        var (sps, pps) = _parameterSets.Current;

        var clip = new NvrClip
        {
            FilePath = path,
            DeviceId = Device.Id,
            DeviceName = Device.Name,
            StartedAt = started,
            EndedAt = started,
            Trigger = trigger,
            EventId = eventId,
            Complete = false,
        };

        var recording = new Recording(clip, new H264Mp4Writer(path, sps: sps, pps: pps));
        clip.Save();

        RingLiveStream? stream;
        lock (_sync)
        {
            _recordings = _recordings.Append(recording).ToArray();
            if (primary)
            {
                _current = recording;
            }

            stream = _stream;
        }

        // A file can only start at a keyframe: ask for one instead of waiting for the next.
        stream?.RequestKeyFrame();

        if (primary)
        {
            SetState(DeviceRecorderState.Recording, "Recording " + Path.GetFileName(path));
        }

        return recording;
    }

    private void CloseAllRecordings()
    {
        var recordings = _recordings;
        foreach (var recording in recordings)
        {
            CloseRecording(recording);
        }

        if (recordings.Length > 0)
        {
            SetState(DeviceRecorderState.Stopped, "Waiting…");
        }
    }

    /// <summary>Finishes a file and its metadata. Does nothing if it was already closed.</summary>
    private void CloseRecording(Recording recording)
    {
        lock (_sync)
        {
            if (!_recordings.Contains(recording))
            {
                return;
            }

            _recordings = _recordings.Where(r => r != recording).ToArray();
            if (_current == recording)
            {
                _current = null;
            }
        }

        var writer = recording.Writer;
        var clip = recording.Clip;

        try
        {
            writer.Complete();
        }
        catch (Exception ex)
        {
            Log("Could not finish the video file: " + ex.Message);
        }

        clip.EndedAt = DateTimeOffset.Now;
        clip.DurationSeconds = writer.Duration.TotalSeconds;
        clip.Bytes = writer.BytesWritten;
        clip.FramesPerSecond = writer.FramesPerSecond;
        clip.Width = writer.Width;
        clip.Height = writer.Height;

        try
        {
            if (File.Exists(clip.FilePath))
            {
                clip.Bytes = new FileInfo(clip.FilePath).Length;
            }
        }
        catch
        {
            // Ignore.
        }

        if (clip.DurationSeconds < 1)
        {
            _storage.Delete(clip);
            Log("Discarded an empty recording: " + Path.GetFileName(clip.FilePath));
            return;
        }

        clip.Complete = true;
        clip.Save();
        Interlocked.Increment(ref _clipsRecorded);
        _lastClipAt = clip.EndedAt;
        Log($"Recording saved: {Path.GetFileName(clip.FilePath)} ({clip.DurationLabel}, {clip.SizeLabel}).");
    }

    public DeviceRecorderStatus GetStatus()
    {
        Recording? current;
        DeviceRecorderState state;
        string message;

        lock (_sync)
        {
            current = _current;
            state = _state;
            message = _message;
        }

        return new DeviceRecorderStatus(
            Device.Id,
            Device.Name,
            state,
            message,
            current?.Clip.FilePath,
            current?.Writer.Duration.TotalSeconds ?? 0,
            current?.Writer.BytesWritten ?? 0,
            _clipsRecorded,
            _lastClipAt);
    }

    private void SetState(DeviceRecorderState state, string message)
    {
        lock (_sync)
        {
            _state = state;
            _message = message;
        }

        RaiseStatus();
    }

    private void RaiseStatus()
    {
        try
        {
            StatusChanged?.Invoke(this, GetStatus());
        }
        catch
        {
            // A UI handler must never break recording.
        }
    }

    private void RaisePreviewSource(RingLiveStream stream)
    {
        var sdp = stream.SdpFilePath;
        if (string.IsNullOrWhiteSpace(sdp))
        {
            return;
        }

        try
        {
            PreviewSourceChanged?.Invoke(this, new LivePreviewSource(sdp, stream.LocalVideoPort, stream.VideoPayloadType));
        }
        catch
        {
            // A player handler must never break recording.
        }
    }

    private void Log(string message) => _log?.Invoke($"[{Device.Name}] {message}");

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>One file being written, with its metadata.</summary>
    private sealed class Recording(NvrClip clip, H264Mp4Writer writer)
    {
        private volatile Exception? _error;

        public NvrClip Clip { get; } = clip;

        public H264Mp4Writer Writer { get; } = writer;

        public void Write(byte[] payload, uint timestamp)
        {
            if (_error is not null)
            {
                return;
            }

            try
            {
                Writer.WritePayload(payload, timestamp);
            }
            catch (Exception ex)
            {
                // Typically a full or disconnected disk. Reported once, by the recording loop,
                // instead of once per packet.
                _error = ex;
            }
        }

        public void ThrowIfFailed()
        {
            if (_error is { } error)
            {
                throw new IOException("Could not write the recording: " + error.Message, error);
            }
        }
    }

    /// <summary>Detects a session that stays open but no longer delivers video.</summary>
    private sealed class StallWatchdog(DeviceRecorder owner)
    {
        private long _packets = -1;
        private DateTimeOffset _since = DateTimeOffset.UtcNow;

        public bool IsStalled()
        {
            var packets = owner.CurrentStream?.PacketCount ?? 0;
            if (packets != _packets)
            {
                _packets = packets;
                _since = DateTimeOffset.UtcNow;
            }

            return DateTimeOffset.UtcNow - _since > StallTimeout;
        }
    }
}

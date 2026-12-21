using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using RingControl.Core.Api;
using RingControl.Core.Models;
using SIPSorcery.Net;

namespace RingControl.Core.Live;

public enum LiveStreamState
{
    Idle,
    RequestingTicket,
    Connecting,
    Negotiating,
    WaitingForVideo,
    Streaming,
    Stopped,
    Failed,
}

public sealed class LiveStreamStatusEventArgs : EventArgs
{
    public LiveStreamStatusEventArgs(LiveStreamState state, string message)
    {
        State = state;
        Message = message;
    }

    public LiveStreamState State { get; }
    public string Message { get; }
}

/// <summary>
/// Live view implementation for Ring cameras. It talks to Ring's signalling WebSocket,
/// negotiates a WebRTC session with SIPSorcery (video only) and forwards the decrypted RTP
/// to a local UDP port where VLC renders it. RTP H264 payloads are also exposed so they can
/// be recorded without re-encoding.
/// </summary>
public sealed class RingLiveStream : IAsyncDisposable
{
    private static readonly RTCIceServer[] IceServers =
    {
        new() { urls = "stun:stun.kinesisvideo.us-east-1.amazonaws.com:443" },
        new() { urls = "stun:stun.kinesisvideo.us-east-2.amazonaws.com:443" },
        new() { urls = "stun:stun.kinesisvideo.us-west-2.amazonaws.com:443" },
        new() { urls = "stun:stun.l.google.com:19302" },
        new() { urls = "stun:stun1.l.google.com:19302" },
        new() { urls = "stun:stun2.l.google.com:19302" },
        new() { urls = "stun:stun3.l.google.com:19302" },
        new() { urls = "stun:stun4.l.google.com:19302" },
    };

    private readonly RingApiClient _api;
    private readonly RingDevice _device;
    private readonly Action<string>? _log;
    private readonly string _dialogId = Guid.NewGuid().ToString();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly object _stateLock = new();
    private readonly List<(string Candidate, int MLine)> _pendingRemoteIce = new();
    private readonly List<RTCIceCandidate> _pendingLocalIce = new();
    private readonly TaskCompletionSource<string> _answerTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ClientWebSocket? _ws;
    private CancellationTokenSource? _cts;
    private RTCPeerConnection? _pc;
    private UdpClient? _udp;
    private string? _sessionId;
    private string? _ticket;
    private bool _offerSent;
    private bool _remoteDescriptionSet;
    private int _activated;
    private volatile int _stopRequested;
    private Task? _stopTask;
    private string? _failureMessage;
    private long _lastLossRecovery;
    private LiveStreamState _state = LiveStreamState.Idle;
    private int _firstVideoPacket;
    private int _forwardLogged;
    private int _forwardErrorLogged;
    private long _packetCount;
    private long _byteCount;
    private uint _remoteSsrc;
    private readonly RtpReorderBuffer _reorder;

    public RingLiveStream(RingApiClient api, RingDevice device, Action<string>? log = null)
    {
        _api = api;
        _device = device;
        _log = log;
        _reorder = new RtpReorderBuffer(DeliverPayload, OnPacketsLost);

        // The answer may fail after StartAsync stopped waiting for it; observe the exception.
        _ = _answerTcs.Task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public event EventHandler<LiveStreamStatusEventArgs>? StatusChanged;

    public event EventHandler? FirstVideoPacket;

    /// <summary>Raised on the network thread with each decrypted H264 RTP payload and its RTP timestamp.</summary>
    public event Action<byte[], uint>? VideoPayload;

    /// <summary>Raised when packets were lost, before the next <see cref="VideoPayload"/>.</summary>
    public event Action? PacketsLost;

    public LiveStreamState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public string? SdpFilePath { get; private set; }

    public int LocalVideoPort { get; private set; }

    public int VideoPayloadType { get; private set; }

    /// <summary>Set to true once the local player has started, so RTP is forwarded.</summary>
    public bool ForwardEnabled { get; set; }

    public long PacketCount => Interlocked.Read(ref _packetCount);

    public long ByteCount => Interlocked.Read(ref _byteCount);

    public TimeSpan Uptime => _startedAt is null ? TimeSpan.Zero : DateTimeOffset.UtcNow - _startedAt.Value;

    private DateTimeOffset? _startedAt;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_startedAt is not null || _stopRequested != 0)
        {
            throw new InvalidOperationException("A live session can only be started once.");
        }

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _startedAt = DateTimeOffset.UtcNow;
        var ct = _cts.Token;

        try
        {
            SetState(LiveStreamState.RequestingTicket, "Requesting access to the video…");
            _ticket = await _api.GetSignalTicketAsync(ct).ConfigureAwait(false);
            Log("Signalling ticket obtained.");

            SetState(LiveStreamState.Connecting, "Connecting to Ring…");
            var ws = new ClientWebSocket();
            _ws = ws;
            ws.Options.SetRequestHeader("User-Agent", "android:com.ringapp");
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            var uri = new Uri(
                "wss://api.prod.signalling.ring.devices.a2z.com:443/ws" +
                "?api_version=4.0&auth_type=ring_solutions" +
                $"&client_id=ring_site-{Guid.NewGuid()}" +
                $"&token={Uri.EscapeDataString(_ticket)}");

            using (var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(20));
                try
                {
                    await ws.ConnectAsync(uri, connectTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception) when (connectTimeout.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    throw new TimeoutException("Ring's video service did not answer in time.");
                }
            }
            Log("Signalling WebSocket connected.");
            _ = Task.Run(() => ReceiveLoopAsync(ws, ct), CancellationToken.None);

            SetState(LiveStreamState.Negotiating, "Negotiating the video…");
            ct.ThrowIfCancellationRequested();
            var pc = CreatePeerConnection();

            var offer = pc.createOffer();
            await pc.setLocalDescription(offer).ConfigureAwait(false);

            await SendJsonAsync(new JsonObject
            {
                ["method"] = "live_view",
                ["dialog_id"] = _dialogId,
                ["body"] = new JsonObject
                {
                    ["doorbot_id"] = _device.Id,
                    ["stream_options"] = new JsonObject
                    {
                        ["audio_enabled"] = false,
                        ["video_enabled"] = true,
                    },
                    ["sdp"] = offer.sdp,
                },
            }, ct).ConfigureAwait(false);

            await FlushLocalIceAsync().ConfigureAwait(false);

            var answer = await WithTimeoutAsync(_answerTcs.Task, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            Log("SDP answer received.");

            ct.ThrowIfCancellationRequested();
            var result = pc.setRemoteDescription(new RTCSessionDescriptionInit
            {
                type = RTCSdpType.answer,
                sdp = answer,
            });

            if (result != SetDescriptionResultEnum.OK)
            {
                throw new InvalidOperationException($"Ring's video answer was not accepted ({result}).");
            }
            ApplyPendingRemoteIce();

            LocalVideoPort = LiveSdp.ReserveUdpPort();
            var (sdp, payloadType, fmtp) = LiveSdp.Build(answer, LocalVideoPort);
            VideoPayloadType = payloadType;
            SdpFilePath = Path.Combine(Path.GetTempPath(), $"ring-live-{Guid.NewGuid():N}.sdp");
            await File.WriteAllTextAsync(SdpFilePath, sdp, ct).ConfigureAwait(false);
            Log($"Local SDP prepared (port {LocalVideoPort}, payload {payloadType}{(string.IsNullOrWhiteSpace(fmtp) ? string.Empty : ", " + fmtp)}).");

            await TryActivateAsync(ct).ConfigureAwait(false);
            StartLoops(ct);

            SetState(LiveStreamState.WaitingForVideo, "Waiting for the camera image…");
        }
        catch (Exception ex)
        {
            // Read before stopping: the session may have failed on another thread (ICE, or Ring
            // closing it), which cancels this method with a meaningless "operation canceled".
            var failure = _failureMessage;
            var cancelled = ex is OperationCanceledException || _stopRequested != 0;

            if (!cancelled)
            {
                Log("Error starting the video: " + ex.Message);
                SetState(LiveStreamState.Failed, DescribeError(ex));
                failure = _failureMessage;
            }

            await StopAsync().ConfigureAwait(false);

            // StopAsync may have run before the last resources were created.
            await ReleaseResourcesAsync().ConfigureAwait(false);

            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("The live session was cancelled.", ex, cancellationToken);
            }

            if (cancelled && failure is not null)
            {
                throw new InvalidOperationException(failure, ex);
            }

            if (cancelled)
            {
                throw new OperationCanceledException("The live session was stopped.", ex);
            }

            throw;
        }
    }

    private RTCPeerConnection CreatePeerConnection()
    {
        var config = new RTCConfiguration
        {
            iceServers = IceServers.ToList(),
            X_UseRtpFeedbackProfile = true,
        };

        var pc = new RTCPeerConnection(config);
        _pc = pc;

        var h264 = new SDPAudioVideoMediaFormat(
            SDPMediaTypesEnum.video,
            96,
            "H264",
            90000,
            0,
            "packetization-mode=1;profile-level-id=640029;level-asymmetry-allowed=1");

        var videoTrack = new MediaStreamTrack(
            SDPMediaTypesEnum.video,
            false,
            new List<SDPAudioVideoMediaFormat> { h264 },
            MediaStreamStatusEnum.RecvOnly);

        pc.addTrack(videoTrack);

        pc.onicecandidate += candidate =>
        {
            if (candidate is null)
            {
                return;
            }

            lock (_stateLock)
            {
                if (!_offerSent)
                {
                    _pendingLocalIce.Add(candidate);
                    return;
                }
            }

            _ = SendIceAsync(candidate);
        };

        pc.onconnectionstatechange += state =>
        {
            Log("WebRTC state: " + state);
            if (state == RTCPeerConnectionState.connected)
            {
                SetState(LiveStreamState.Streaming, "Live view");
            }
            else if (state == RTCPeerConnectionState.failed)
            {
                SetState(LiveStreamState.Failed, "Could not establish the video connection (ICE).");
                _answerTcs.TrySetException(new InvalidOperationException("The ICE connection with Ring failed."));
                _ = StopAsync();
            }
            else if (state == RTCPeerConnectionState.closed)
            {
                Log("WebRTC state: closed" + (_stopRequested == 0 ? " (unexpected close)" : string.Empty));
                SetState(LiveStreamState.Stopped, "Video stopped");
            }
        };

        pc.OnRtpPacketReceived += OnRtpPacketReceived;

        _udp = new UdpClient(AddressFamily.InterNetwork);
        return pc;
    }

    private async Task SendIceAsync(RTCIceCandidate candidate)
    {
        try
        {
            var ct = _cts?.Token ?? CancellationToken.None;
            await SendJsonAsync(new JsonObject
            {
                ["method"] = "ice",
                ["dialog_id"] = _dialogId,
                ["body"] = new JsonObject
                {
                    ["doorbot_id"] = _device.Id,
                    ["ice"] = candidate.candidate,
                    ["mlineindex"] = candidate.sdpMLineIndex,
                },
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log("Could not send an ICE candidate: " + ex.Message);
        }
    }

    private async Task FlushLocalIceAsync()
    {
        List<RTCIceCandidate> pending;
        lock (_stateLock)
        {
            _offerSent = true;
            pending = _pendingLocalIce.ToList();
            _pendingLocalIce.Clear();
        }

        foreach (var candidate in pending)
        {
            await SendIceAsync(candidate).ConfigureAwait(false);
        }
    }

    private void OnRtpPacketReceived(IPEndPoint remoteEndPoint, SDPMediaTypesEnum mediaType, RTPPacket packet)
    {
        if (mediaType != SDPMediaTypesEnum.video || packet is null)
        {
            return;
        }

        if (VideoPayloadType != 0 && packet.Header.PayloadType != VideoPayloadType)
        {
            // Ignore RTX / FEC payloads.
            return;
        }

        Interlocked.Increment(ref _packetCount);
        Interlocked.Add(ref _byteCount, packet.Payload.Length);
        _remoteSsrc = packet.Header.SyncSource;

        if (Interlocked.Exchange(ref _firstVideoPacket, 1) == 0)
        {
            Log("First video packet received.");
            SetState(LiveStreamState.Streaming, "Live view");
            FirstVideoPacket?.Invoke(this, EventArgs.Empty);
        }

        _reorder.Push(packet.Header.SyncSource, packet.Header.SequenceNumber, packet.Header.Timestamp, packet.Payload);

        var udp = _udp;
        if (!ForwardEnabled || LocalVideoPort <= 0 || udp is null)
        {
            return;
        }

        try
        {
            var bytes = packet.GetBytes();
            udp.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, LocalVideoPort));

            if (Interlocked.Exchange(ref _forwardLogged, 1) == 0)
            {
                Log($"Forwarding RTP to the local player at 127.0.0.1:{LocalVideoPort}.");
            }
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _forwardErrorLogged, 1) == 0)
            {
                Log("Could not forward RTP to the local player: " + ex.Message);
            }
        }
    }

    private void DeliverPayload(byte[] payload, uint timestamp)
    {
        try
        {
            VideoPayload?.Invoke(payload, timestamp);
        }
        catch (Exception ex)
        {
            Log("Error processing an H264 packet: " + ex.Message);
        }
    }

    private void OnPacketsLost()
    {
        try
        {
            PacketsLost?.Invoke();
        }
        catch (Exception ex)
        {
            Log("Error handling packet loss: " + ex.Message);
        }

        // Ask for a clean picture, but do not flood a camera that has a bad connection.
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastLossRecovery) >= 1000)
        {
            Interlocked.Exchange(ref _lastLossRecovery, now);
            RequestKeyFrame();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (message.Length == 0)
                {
                    continue;
                }

                var json = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                await HandleMessageAsync(json, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            if (_stopRequested == 0)
            {
                Log("The signalling WebSocket closed: " + ex.Message);
                SetState(LiveStreamState.Failed, "The connection with Ring was lost.");
            }
        }
        finally
        {
            if (_stopRequested == 0 && State is not (LiveStreamState.Failed or LiveStreamState.Stopped))
            {
                SetState(LiveStreamState.Stopped, "Ring ended the video session.");
            }

            // Do not keep StartAsync waiting 30 seconds for an answer that can no longer arrive.
            _answerTcs.TrySetException(new InvalidOperationException(
                _failureMessage ?? "Ring closed the connection before the video started."));
        }
    }

    private async Task HandleMessageAsync(string json, CancellationToken ct)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch
        {
            return;
        }

        var method = root.Str("method");
        var body = root.Node("body") as JsonObject;
        if (method is null || body is null)
        {
            return;
        }

        var doorbotId = body.Long("doorbot_id");
        if (doorbotId is not null && doorbotId != _device.Id)
        {
            return;
        }

        var sessionId = body.Str("session_id");
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            if (_sessionId is null)
            {
                _sessionId = sessionId;
                Log("Video session created: " + sessionId);
                await TryActivateAsync(ct).ConfigureAwait(false);
            }
            else if (!string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
            {
                return;
            }
        }

        switch (method)
        {
            case "session_created":
            case "session_started":
                return;

            case "sdp":
            {
                var sdp = body.Str("sdp");
                if (!string.IsNullOrWhiteSpace(sdp))
                {
                    _answerTcs.TrySetResult(sdp);
                }

                return;
            }

            case "ice":
            {
                var ice = body.Str("ice");
                var mline = (int)(body.Long("mlineindex") ?? 0);
                if (!string.IsNullOrWhiteSpace(ice))
                {
                    lock (_stateLock)
                    {
                        if (!_remoteDescriptionSet)
                        {
                            _pendingRemoteIce.Add((ice, mline));
                            return;
                        }
                    }

                    AddRemoteIce(ice, mline);
                }

                return;
            }

            case "ping":
                await SendSessionMessageAsync("pong", null, ct).ConfigureAwait(false);
                return;

            case "pong":
                return;

            case "notification":
            {
                var text = body.Str("text");
                Log("Ring notification: " + text);
                if (string.Equals(text, "camera_connected", StringComparison.OrdinalIgnoreCase))
                {
                    SetState(LiveStreamState.Streaming, "Camera connected");
                }

                return;
            }

            case "close":
            {
                var reason = body.Node("reason")?.Str("text");
                var message = string.IsNullOrWhiteSpace(reason)
                    ? "Ring closed the video session."
                    : "Ring closed the session: " + reason;
                Log(message);
                SetState(LiveStreamState.Failed, message);
                _answerTcs.TrySetException(new InvalidOperationException(message));
                return;
            }

            case "camera_started":
            case "stream_info":
                return;

            default:
                Log("Unrecognised signalling message: " + method);
                return;
        }
    }

    private void AddRemoteIce(string candidate, int mlineIndex)
    {
        try
        {
            _pc?.addIceCandidate(new RTCIceCandidateInit
            {
                candidate = candidate,
                sdpMLineIndex = (ushort)Math.Max(0, mlineIndex),
            });
        }
        catch (Exception ex)
        {
            Log("Could not apply a remote ICE candidate: " + ex.Message);
        }
    }

    private void ApplyPendingRemoteIce()
    {
        List<(string Candidate, int MLine)> pending;
        lock (_stateLock)
        {
            _remoteDescriptionSet = true;
            pending = _pendingRemoteIce.ToList();
            _pendingRemoteIce.Clear();
        }

        foreach (var (candidate, mline) in pending)
        {
            AddRemoteIce(candidate, mline);
        }
    }

    private async Task TryActivateAsync(CancellationToken ct)
    {
        if (!_remoteDescriptionSet || string.IsNullOrWhiteSpace(_sessionId) ||
            Interlocked.Exchange(ref _activated, 1) != 0)
        {
            return;
        }
        Log("Activating the video session.");
        await SendSessionMessageAsync("activate_session", null, ct).ConfigureAwait(false);
        await SendSessionMessageAsync("stream_options", new JsonObject
        {
            ["audio_enabled"] = false,
            ["video_enabled"] = true,
        }, ct).ConfigureAwait(false);
    }

    private async Task SendSessionMessageAsync(string method, JsonObject? extraBody, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_sessionId))
        {
            return;
        }

        var body = new JsonObject
        {
            ["doorbot_id"] = _device.Id,
            ["session_id"] = _sessionId,
        };

        if (extraBody is not null)
        {
            foreach (var pair in extraBody)
            {
                body[pair.Key] = pair.Value?.DeepClone();
            }
        }

        await SendJsonAsync(new JsonObject
        {
            ["method"] = method,
            ["dialog_id"] = _dialogId,
            ["body"] = body,
        }, ct).ConfigureAwait(false);
    }

    private async Task SendJsonAsync(JsonObject payload, CancellationToken ct)
    {
        var ws = _ws;
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private void StartLoops(CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    await SendSessionMessageAsync("ping", null, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Ping loop stopped: " + ex.Message);
            }
        }, CancellationToken.None);

        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
            try
            {
                while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                {
                    RequestKeyFrame();
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Log("Keyframe loop stopped: " + ex.Message);
            }
        }, CancellationToken.None);
    }

    /// <summary>Asks the camera for a keyframe, for example because a recording is starting.</summary>
    public void RequestKeyFrame()
    {
        var pc = _pc;
        var ssrc = _remoteSsrc;
        if (ssrc == 0 || pc is null)
        {
            return;
        }

        try
        {
            pc.SendRtcpFeedback(SDPMediaTypesEnum.video, new RTCPFeedback(0, ssrc, PSFBFeedbackTypesEnum.PLI));
        }
        catch
        {
            // Ignore RTCP errors; the camera will eventually send a keyframe.
        }
    }

    /// <summary>
    /// Stops the session. Every caller gets the same task, so awaiting it guarantees that the
    /// session is really closed (Ring rejects a second one for the same camera).
    /// </summary>
    public Task StopAsync()
    {
        lock (_stateLock)
        {
            _stopRequested = 1;
            return _stopTask ??= Task.Run(StopCoreAsync);
        }
    }

    private async Task StopCoreAsync()
    {
        Log("Stopping the video session.");

        try
        {
            // Bounded: on a dead network this send could otherwise block forever.
            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await SendSessionMessageAsync("close", new JsonObject
            {
                ["reason"] = new JsonObject { ["code"] = 0, ["text"] = string.Empty },
            }, closeTimeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best effort.
        }

        try
        {
            // Not disposed: background loops may still be reading the token.
            _cts?.Cancel();
        }
        catch
        {
            // Ignore.
        }

        await ReleaseResourcesAsync().ConfigureAwait(false);
        SetState(LiveStreamState.Stopped, "Video stopped");
    }

    private async Task ReleaseResourcesAsync()
    {
        var ws = Interlocked.Exchange(ref _ws, null);
        if (ws is not null)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", closeTimeout.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Ignore.
            }

            ws.Dispose();
        }

        try
        {
            Interlocked.Exchange(ref _pc, null)?.close();
        }
        catch
        {
            // Ignore.
        }

        try
        {
            Interlocked.Exchange(ref _udp, null)?.Dispose();
        }
        catch
        {
            // Ignore.
        }

        var sdp = SdpFilePath;
        SdpFilePath = null;
        if (sdp is not null)
        {
            try
            {
                File.Delete(sdp);
            }
            catch
            {
                // It lives in the temporary folder.
            }
        }
    }

    private void SetState(LiveStreamState state, string message)
    {
        lock (_stateLock)
        {
            if (_state is LiveStreamState.Failed or LiveStreamState.Stopped)
            {
                // Final states: a late callback must not hide why the session ended.
                return;
            }

            if (_state == LiveStreamState.Streaming && state is (LiveStreamState.Streaming or LiveStreamState.WaitingForVideo))
            {
                // Video can start before StartAsync returns; never go back to "waiting".
                return;
            }

            _state = state;
            if (state == LiveStreamState.Failed)
            {
                _failureMessage = message;
            }
        }

        StatusChanged?.Invoke(this, new LiveStreamStatusEventArgs(state, message));
    }

    private void Log(string message) => _log?.Invoke(message);

    private static async Task<T> WithTimeoutAsync<T>(Task<T> task, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await task.WaitAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("Ring did not answer the video request in time.");
        }
    }

    private static string DescribeError(Exception ex) => ex switch
    {
        TimeoutException => "Ring did not respond in time. Try again.",
        RingApiException api => api.Message,
        WebSocketException => "Could not connect to Ring's video service.",
        _ => "Could not start the video: " + ex.Message,
    };

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}


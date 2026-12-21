using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using RingControl.Core.Auth;
using RingControl.Core.Models;

namespace RingControl.Core.Api;

public sealed class RingApiException : Exception
{
    public HttpStatusCode? StatusCode { get; }
    public string? ResponseBody { get; }

    public RingApiException(string message, HttpStatusCode? statusCode = null, string? body = null, Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ResponseBody = body;
    }
}

/// <summary>
/// Client for Ring's private REST API. Ring has no public API; these endpoints are the
/// same ones used by the official mobile app and by community projects such as
/// python-ring-doorbell and ring-client-api.
/// </summary>
public sealed class RingApiClient : IDisposable
{
    private const string ClientApi = "https://api.ring.com/clients_api/";
    private const string DeviceApi = "https://api.ring.com/devices/v1/";
    private const string AppApi = "https://prd-api-us.prd.rings.solutions/api/v1/";
    private const string SnapshotApi = "https://app-snaps.ring.com/snapshots/next/";
    private const string UserAgent = "android:com.ringapp";

    private readonly HttpClient _http;
    private readonly RingAuthClient _auth;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly SemaphoreSlim _sessionLock = new(1, 1);
    private RingTokens _tokens;
    private bool _sessionCreated;

    public RingApiClient(HttpClient http, RingAuthClient auth, string hardwareId, RingTokens tokens)
    {
        _http = http;
        _auth = auth;
        HardwareId = hardwareId;
        _tokens = tokens;
    }

    public string HardwareId { get; }

    public RingTokens Tokens => _tokens;

    /// <summary>Raised whenever Ring rotates the refresh token so the caller can persist it.</summary>
    public event EventHandler<RingTokens>? TokensRefreshed;

    /// <summary>
    /// Returns the refresh token currently saved on disk. The desktop app and the CLI share
    /// that file: when one of them rotates the token, the other one recovers with it instead
    /// of reporting an expired session.
    /// </summary>
    public Func<string?>? RefreshTokenFallback { get; set; }

    public async Task<IReadOnlyList<RingDevice>> GetDevicesAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, ClientApi + "ring_devices?api_version=11"), ct).ConfigureAwait(false);
        var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
        var devices = new List<RingDevice>();
        var seen = new HashSet<long>();

        AddArray(root?["doorbots"], fromDoorbellArray: true);
        AddArray(root?["stickup_cams"], fromDoorbellArray: false);
        AddArray(root?["cameras"], fromDoorbellArray: false);
        AddArray(root?["authorized_doorbots"], fromDoorbellArray: true);

        return devices
            .OrderByDescending(d => d.IsDoorbell)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        void AddArray(JsonNode? array, bool fromDoorbellArray)
        {
            if (array is not JsonArray items)
            {
                return;
            }

            foreach (var item in items)
            {
                if (item is not JsonObject obj)
                {
                    continue;
                }

                var device = RingDevice.FromJson(obj, fromDoorbellArray);
                if (device.Id != 0 && seen.Add(device.Id))
                {
                    devices.Add(device);
                }
            }
        }
    }

    public async Task<RingHealth> GetHealthAsync(long deviceId, CancellationToken ct = default)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, ClientApi + $"doorbots/{deviceId}/health"), ct).ConfigureAwait(false);
        var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
        return RingHealth.FromJson(root?["device_health"] ?? root);
    }

    /// <summary>
    /// Fetches a fresh JPEG snapshot. Ring blocks snapshots while motion detection is
    /// disabled and can take several seconds to wake the camera, so this never waits
    /// longer than <paramref name="timeoutSeconds"/>.
    /// </summary>
    public async Task<byte[]?> GetSnapshotAsync(long deviceId, bool force, CancellationToken ct = default, int timeoutSeconds = 20)
    {
        var query = force ? "?extras=force" : string.Empty;
        using var request = new HttpRequestMessage(HttpMethod.Get, SnapshotApi + deviceId + query);
        request.Headers.Accept.ParseAdd("image/jpeg");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 5, 60)));

        HttpResponseMessage response;
        try
        {
            response = await SendAsync(() => CloneRequest(request), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new RingApiException(
                "The camera did not send a snapshot in time. Ring blocks snapshots while motion detection is disabled.",
                null,
                null,
                new TimeoutException());
        }

        using (response)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            return bytes.Length > 0 ? bytes : null;
        }
    }

    public async Task<IReadOnlyList<RingEvent>> GetEventsAsync(RingDevice device, int days = 7, CancellationToken ct = default)
    {
        // The location events endpoint is the most reliable source: it works with and
        // without a Ring Protect plan and includes the recording/person metadata.
        if (!string.IsNullOrWhiteSpace(device.LocationId))
        {
            try
            {
                var eventsUrl = ClientApi + $"locations/{device.LocationId}/devices/{device.Id}/events?limit=30";
                using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, eventsUrl), ct).ConfigureAwait(false);
                var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
                var events = ParseLocationEvents(root);

                if (events.Count > 0)
                {
                    return events;
                }
            }
            catch (RingApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            {
                // Fall through to the other endpoints.
            }
        }

        var from = DateTimeOffset.UtcNow.AddDays(-Math.Abs(days)).ToUnixTimeMilliseconds();
        var to = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var url = ClientApi +
                  $"video_search/history?doorbot_id={device.Id}&date_from={from}&date_to={to}&order=desc&api_version=11&includes%5B%5D=pva";

        try
        {
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
            var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
            var events = ParseVideoSearch(root);

            if (events.Count > 0)
            {
                return events;
            }
        }
        catch (RingApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            // Fall through to history.
        }

        try
        {
            var historyUrl = ClientApi + $"doorbots/{device.Id}/history?limit=30";
            using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, historyUrl), ct).ConfigureAwait(false);
            var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
            return ParseHistory(root);
        }
        catch (RingApiException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            // This device has no history. Other errors (expired session, outage) must reach
            // the caller so the NVR backs off instead of believing nothing happened.
            return Array.Empty<RingEvent>();
        }
    }

    private static List<RingEvent> ParseLocationEvents(JsonNode? root)
    {
        var events = new List<RingEvent>();
        if (root?["events"] is not JsonArray array)
        {
            return events;
        }

        foreach (var item in array)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            var ringEvent = RingEvent.FromLocationEvent(obj);
            if (!string.IsNullOrWhiteSpace(ringEvent.Id))
            {
                events.Add(ringEvent);
            }
        }

        return events;
    }

    private static List<RingEvent> ParseVideoSearch(JsonNode? root)
    {
        var events = new List<RingEvent>();
        if (root?["video_search"] is not JsonArray array)
        {
            return events;
        }

        foreach (var item in array)
        {
            if (item is JsonObject obj)
            {
                var ringEvent = RingEvent.FromVideoSearch(obj);
                if (!string.IsNullOrWhiteSpace(ringEvent.Id))
                {
                    events.Add(ringEvent);
                }
            }
        }

        return events;
    }

    private static List<RingEvent> ParseHistory(JsonNode? root)
    {
        var events = new List<RingEvent>();
        if (root is not JsonArray array)
        {
            return events;
        }

        foreach (var item in array)
        {
            if (item is JsonObject obj)
            {
                var ringEvent = RingEvent.FromHistory(obj);
                if (!string.IsNullOrWhiteSpace(ringEvent.Id))
                {
                    events.Add(ringEvent);
                }
            }
        }

        return events;
    }

    public async Task<IReadOnlyList<RingDing>> GetActiveDingsAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, ClientApi + "dings/active"), ct).ConfigureAwait(false);
        var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
        var dings = new List<RingDing>();
        var array = root as JsonArray ?? root?["dings"] as JsonArray;

        if (array is null)
        {
            return dings;
        }

        foreach (var item in array)
        {
            if (item is not JsonObject obj)
            {
                continue;
            }

            var id = obj.Str("id") ?? obj.Str("ding_id_str");
            var deviceId = obj.Long("doorbot_id") ?? obj.Long("doorbot_id_str") ?? 0;
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            dings.Add(new RingDing(
                id,
                deviceId,
                obj.Str("kind") ?? "motion",
                obj.Date("created_at") ?? DateTimeOffset.UtcNow));
        }

        return dings;
    }

    public async Task<string> GetSignalTicketAsync(CancellationToken ct = default)
    {
        using var response = await SendAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, AppApi + "clap/ticket/request/signalsocket");
            request.Content = new ByteArrayContent(Array.Empty<byte>());
            return request;
        }, ct).ConfigureAwait(false);

        var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
        var ticket = root.Str("ticket");
        if (string.IsNullOrWhiteSpace(ticket))
        {
            throw new RingApiException("Ring did not return a ticket to start the live view.");
        }

        return ticket;
    }

    public Task SetLightAsync(long deviceId, bool on, CancellationToken ct = default)
    {
        var url = ClientApi + $"doorbots/{deviceId}/floodlight_light_{(on ? "on" : "off")}";
        return SendNoContentAsync(() => new HttpRequestMessage(HttpMethod.Put, url), ct);
    }

    public Task SetSirenAsync(long deviceId, bool on, CancellationToken ct = default)
    {
        var url = ClientApi + $"doorbots/{deviceId}/siren_{(on ? "on" : "off")}";
        return SendNoContentAsync(() => new HttpRequestMessage(HttpMethod.Put, url), ct);
    }

    public Task SetChimeAsync(long deviceId, bool on, CancellationToken ct = default)
    {
        return UpdateSettingsAsync(deviceId, new JsonObject
        {
            ["chime_settings"] = new JsonObject { ["enable"] = on },
        }, ct);
    }

    public Task SetMotionDetectionAsync(long deviceId, bool on, CancellationToken ct = default)
    {
        return UpdateSettingsAsync(deviceId, new JsonObject
        {
            ["motion_detection_enabled"] = on,
        }, ct);
    }

    private async Task UpdateSettingsAsync(long deviceId, JsonObject settings, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["doorbot"] = new JsonObject
            {
                ["settings"] = settings,
            },
        };

        await SendNoContentAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Put, ClientApi + $"doorbots/{deviceId}");
            request.Content = JsonContent.Create(body);
            return request;
        }, ct).ConfigureAwait(false);
    }

    public async Task<string?> GetClipUrlAsync(string dingId, CancellationToken ct = default)
    {
        var url = ClientApi + $"dings/{Uri.EscapeDataString(dingId)}/share/play?disable_redirect=true";
        using var response = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct).ConfigureAwait(false);
        var root = await ParseJsonAsync(response, ct).ConfigureAwait(false);
        return root.Str("url");
    }

    public async Task<byte[]?> DownloadBytesAsync(string url, CancellationToken ct = default)
    {
        using var response = await GetExternalAsync(url, ct).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task DownloadFileAsync(string url, string destinationPath, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var destination = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        // Download next to the target and rename at the end: a failed or cancelled download
        // must not leave a truncated video that looks like a good one.
        var partial = destination + ".part";

        try
        {
            using (var response = await GetExternalAsync(url, ct, stream: true).ConfigureAwait(false))
            {
                var total = response.Content.Headers.ContentLength ?? -1;
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);

                var buffer = new byte[128 * 1024];
                long copied = 0;

                while (true)
                {
                    // HttpClient.Timeout does not cover a streamed body: guard against a stall.
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stall.CancelAfter(TimeSpan.FromSeconds(60));

                    int read;
                    try
                    {
                        read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new RingApiException("The download stopped responding.");
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    copied += read;
                    if (total > 0)
                    {
                        progress?.Report(Math.Clamp((double)copied / total, 0, 1));
                    }
                }

                if (total > 0 && copied != total)
                {
                    throw new RingApiException("The download was interrupted before it finished.");
                }
            }

            File.Move(partial, destination, overwrite: true);
            progress?.Report(1);
        }
        catch
        {
            try
            {
                File.Delete(partial);
            }
            catch
            {
                // Ignore.
            }

            throw;
        }
    }

    /// <summary>Only Ring's own API gets the account's access token, never a third-party host.</summary>
    private static bool IsRingApi(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
           uri.Scheme == Uri.UriSchemeHttps &&
           uri.Host.Equals("api.ring.com", StringComparison.OrdinalIgnoreCase);

    private async Task<HttpResponseMessage> GetExternalAsync(string url, CancellationToken ct, bool stream = false)
    {
        if (IsRingApi(url))
        {
            return await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), ct, stream: stream).ConfigureAwait(false);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var external) ||
            (external.Scheme != Uri.UriSchemeHttps && external.Scheme != Uri.UriSchemeHttp))
        {
            throw new RingApiException("Ring returned an invalid download address.");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(external,
                stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new RingApiException("Could not download the file.", null, null, ex);
        }
        if (!response.IsSuccessStatusCode)
        {
            var status = response.StatusCode;
            response.Dispose();
            throw new RingApiException($"Could not download the file (HTTP {(int)status}).", status);
        }

        return response;
    }

    private async Task SendNoContentAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct)
    {
        using var response = await SendAsync(requestFactory, ct).ConfigureAwait(false);
        // Drain the response so the connection can be reused.
        _ = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    /// <param name="stream">Only for large downloads: the body is read later, so the client
    /// timeout does not cover it. Every other response is fully buffered, which keeps a stalled
    /// connection from hanging the caller forever.</param>
    private async Task<HttpResponseMessage> SendAsync(Func<HttpRequestMessage> requestFactory, CancellationToken ct,
        bool isSessionRequest = false, bool stream = false)
    {
        var refreshed = false;
        var serverRetries = 0;
        var rateRetries = 0;

        while (true)
        {
            await EnsureTokenAsync(ct).ConfigureAwait(false);

            if (!isSessionRequest)
            {
                await EnsureSessionAsync(ct).ConfigureAwait(false);
            }

            var accessToken = _tokens.AccessToken;
            using var request = requestFactory();
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
            request.Headers.TryAddWithoutValidation("hardware_id", HardwareId);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            if (request.Headers.Accept.Count == 0)
            {
                request.Headers.Accept.ParseAdd("application/json");
            }

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request,
                    stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new RingApiException("Could not connect to the Ring servers.", null, null, ex);
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized && !refreshed)
            {
                response.Dispose();
                refreshed = true;
                await RefreshTokensAsync(force: true, accessToken, ct).ConfigureAwait(false);
                continue;
            }

            if ((int)response.StatusCode == 429 && rateRetries++ < 2)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                response.Dispose();
                await Task.Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, ct).ConfigureAwait(false);
                continue;
            }

            if ((int)response.StatusCode >= 500 && serverRetries++ < 1)
            {
                response.Dispose();
                await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await SafeReadAsync(response, ct).ConfigureAwait(false);
                var status = response.StatusCode;
                response.Dispose();
                throw new RingApiException(BuildApiError(status, body), status, body);
            }

            return response;
        }
    }

    private async Task EnsureTokenAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow < _tokens.ExpiresAt.AddMinutes(-2))
        {
            return;
        }

        await RefreshTokensAsync(force: false, null, ct).ConfigureAwait(false);
    }

    /// <param name="rejectedToken">The access token Ring rejected. If it was already replaced
    /// by a concurrent request, refreshing again would only waste a rotation.</param>
    private async Task RefreshTokensAsync(bool force, string? rejectedToken, CancellationToken ct)
    {
        await _refreshLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && DateTimeOffset.UtcNow < _tokens.ExpiresAt.AddMinutes(-2))
            {
                return;
            }

            if (force && rejectedToken is not null && rejectedToken != _tokens.AccessToken)
            {
                return;
            }

            // Not tied to the caller: a short snapshot timeout must not abort a rotation that
            // Ring may already have applied, which would leave a token that no longer works.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            RingTokens refreshed;

            try
            {
                refreshed = await _auth.RefreshAsync(_tokens.RefreshToken, timeout.Token).ConfigureAwait(false);
            }
            catch (RingAuthException ex) when (ex.StatusCode is 400 or 401 &&
                                               RefreshTokenFallback?.Invoke() is { Length: > 0 } saved &&
                                               saved != _tokens.RefreshToken)
            {
                refreshed = await _auth.RefreshAsync(saved, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new RingAuthException("Ring did not answer the session refresh in time.");
            }

            _tokens = refreshed;
            _sessionCreated = false;

            try
            {
                TokensRefreshed?.Invoke(this, refreshed);
            }
            catch
            {
                // Persisting is the handler's job; the new tokens are valid either way.
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    private async Task EnsureSessionAsync(CancellationToken ct)
    {
        if (_sessionCreated)
        {
            return;
        }

        await _sessionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_sessionCreated)
            {
                return;
            }

            using var response = await SendAsync(() =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, ClientApi + "session");
                request.Content = JsonContent.Create(new
                {
                    device = new
                    {
                        hardware_id = HardwareId,
                        metadata = new
                        {
                            api_version = 11,
                            device_model = "RingControl WPF",
                        },
                        os = "windows",
                    },
                });
                return request;
            }, ct, isSessionRequest: true).ConfigureAwait(false);

            _ = await SafeReadAsync(response, ct).ConfigureAwait(false);
            _sessionCreated = true;
        }
        finally
        {
            _sessionLock.Release();
        }
    }

    private static async Task<JsonNode?> ParseJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (Exception ex)
        {
            throw new RingApiException("Ring returned a response that could not be parsed.", response.StatusCode, text, ex);
        }
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string BuildApiError(HttpStatusCode status, string body)
    {
        string? detail = null;
        try
        {
            var node = JsonNode.Parse(body);
            detail = node?["error_description"]?.GetValue<string>()
                     ?? node?["error"]?.GetValue<string>()
                     ?? node?["message"]?.GetValue<string>();

            if (detail is null && node?["errors"] is JsonArray errors && errors.Count > 0)
            {
                detail = string.Join(", ", errors.Select(e => e?.ToJsonString()).Where(s => !string.IsNullOrWhiteSpace(s)));
            }
        }
        catch
        {
            // Not JSON.
        }

        if (string.IsNullOrWhiteSpace(detail) && !string.IsNullOrWhiteSpace(body) && body.Length < 200)
        {
            detail = body.Trim();
        }

        return status switch
        {
            HttpStatusCode.Unauthorized => "The Ring session has expired. Sign in again.",
            HttpStatusCode.Forbidden => "Ring denied this operation for your account.",
            HttpStatusCode.NotFound => "Ring did not find the device or the requested resource.",
            HttpStatusCode.TooManyRequests => "Ring has rate-limited the requests. Wait a moment.",
            _ => $"Ring returned an error (HTTP {(int)status}){(string.IsNullOrWhiteSpace(detail) ? "." : $": {detail}")}",
        };
    }

    private static HttpRequestMessage CloneRequest(HttpRequestMessage source)
    {
        var clone = new HttpRequestMessage(source.Method, source.RequestUri);
        foreach (var header in source.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }

    public void Dispose()
    {
        _refreshLock.Dispose();
        _sessionLock.Dispose();
    }
}

using System.Net.Http;
using RingControl.Core.Api;
using RingControl.Core.Auth;

namespace RingControl.App.Services;

public enum RestoreResult
{
    Restored,

    /// <summary>Ring rejected the saved token: the user has to sign in again.</summary>
    Rejected,

    /// <summary>Ring could not be reached. The saved token may still be valid.</summary>
    Unavailable,
}

/// <summary>Owns the Ring credentials for the current run and builds the API client.</summary>
public sealed class RingSession : IDisposable
{
    private readonly HttpClient _http;
    private readonly RingAuthClient _auth;
    private RingApiClient? _api;

    public RingSession(HttpClient http, string hardwareId)
    {
        _http = http;
        HardwareId = hardwareId;
        _auth = new RingAuthClient(http, hardwareId);
    }

    public string HardwareId { get; }

    public RingApiClient? Api => _api;

    public RingTokens? Tokens { get; private set; }

    /// <summary>Reads the refresh token saved on disk (shared with the command-line tool).</summary>
    public Func<string?>? StoredTokenProvider { get; set; }

    /// <summary>Raised when Ring rotates the refresh token, so it can be persisted again.</summary>
    public event EventHandler<RingTokens>? TokensUpdated;

    public RingApiClient RequireApi() => _api ?? throw new InvalidOperationException("There is no active Ring session.");

    public async Task<RingTokens> LoginAsync(string email, string password, string? twoFactorCode, CancellationToken ct = default)
    {
        var tokens = await _auth.LoginAsync(email, password, twoFactorCode, ct).ConfigureAwait(false);
        Attach(tokens);
        return tokens;
    }

    /// <summary>Restores a previous session from a stored refresh token. Never throws.</summary>
    public async Task<RestoreResult> TryRestoreAsync(string refreshToken, CancellationToken ct = default)
    {
        try
        {
            var tokens = await _auth.RefreshAsync(refreshToken, ct).ConfigureAwait(false);
            Attach(tokens);

            // Ring has already invalidated the old token: save the new one right away.
            TokensUpdated?.Invoke(this, tokens);
            return RestoreResult.Restored;
        }
        catch (RingAuthException ex) when (ex.StatusCode is 400 or 401 && !ex.RequiresTwoFactor)
        {
            AppLog.Write("The saved session was rejected: " + ex.Message);
            return RestoreResult.Rejected;
        }
        catch (Exception ex)
        {
            AppLog.Write("Could not restore the saved session: " + ex.Message);
            return RestoreResult.Unavailable;
        }
    }

    private void Attach(RingTokens tokens)
    {
        _api?.Dispose();

        Tokens = tokens;
        _api = new RingApiClient(_http, _auth, HardwareId, tokens)
        {
            RefreshTokenFallback = StoredTokenProvider,
        };
        _api.TokensRefreshed += (_, refreshed) =>
        {
            Tokens = refreshed;
            TokensUpdated?.Invoke(this, refreshed);
        };
    }

    public void Dispose()
    {
        _api?.Dispose();
        _api = null;
    }
}

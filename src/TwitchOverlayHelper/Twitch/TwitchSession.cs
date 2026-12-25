using System.IO;
using System.Net.Http;
using TwitchOverlayHelper.Diagnostics;

namespace TwitchOverlayHelper.Twitch;

public sealed record SessionState(bool IsLoggedIn, string Login, string UserId, string? PendingUserCode, string? PendingVerificationUri, string? Error);

/// <summary>
/// Owns the logged-in Twitch identity: runs the device flow, keeps the access token fresh and
/// hands it to whoever needs to call Helix. One place to ask "are we allowed to moderate?".
/// </summary>
public sealed class TwitchSession : IDisposable
{
    // Twitch wants a token in use validated at least once an hour.
    private static readonly TimeSpan ValidationInterval = TimeSpan.FromMinutes(30);

    private readonly TwitchAuth _auth;
    private readonly TokenStore _tokenStore;
    private readonly IReadOnlyList<string> _scopes;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private StoredCredentials? _credentials;
    private string? _accessToken;
    private DateTimeOffset _validatedAt = DateTimeOffset.MinValue;
    private CancellationTokenSource? _deviceFlow;
    private DeviceCodePrompt? _prompt;
    private string? _error;

    // Bumped on logout. A login or refresh in flight cannot be cancelled past its last await, so
    // it checks this before writing; otherwise it would restore the credentials after sign-out.
    private int _generation;

    /// <param name="scopes">
    /// What this login asks Twitch for, and what <see cref="MissingScopes"/> compares against.
    /// Defaults to <see cref="TwitchAuth.RequiredScopes"/> for the streamer's session; the chat bot
    /// passes <see cref="TwitchAuth.BotScopes"/>.
    /// </param>
    public TwitchSession(HttpClient httpClient, TokenStore? tokenStore = null, IReadOnlyList<string>? scopes = null)
    {
        _scopes = scopes is { Count: > 0 } ? scopes : TwitchAuth.RequiredScopes;
        _auth = new TwitchAuth(httpClient, _scopes);
        _tokenStore = tokenStore ?? new TokenStore();
        _credentials = _tokenStore.Load();
    }

    public event Action? StateChanged;

    public bool IsLoggedIn => _credentials is not null;
    public string Login => _credentials?.Login ?? string.Empty;
    public string UserId => _credentials?.UserId ?? string.Empty;
    public string ClientId => _credentials?.ClientId ?? string.Empty;

    /// <summary>What Twitch actually granted this login, which is not the same as what we asked for.</summary>
    public IReadOnlyList<string> Scopes => _credentials?.Scopes ?? [];

    /// <summary>Whether Twitch granted this login <paramref name="scope"/>. False when logged out.</summary>
    public bool HasScope(string scope) =>
        _credentials is { } credentials && credentials.Scopes.Contains(scope, StringComparer.OrdinalIgnoreCase);

    /// <summary>The wanted scopes a stored login lacks; empty when there is nothing to re-authorise.</summary>
    public IReadOnlyList<string> MissingScopes() =>
        _credentials is null ? [] : TwitchAuth.MissingScopes(_credentials.Scopes, _scopes);

    public SessionState Snapshot() => new(
        IsLoggedIn,
        Login,
        UserId,
        _prompt?.UserCode,
        _prompt?.VerificationUri,
        _error);

    /// <summary>Starts the device flow and completes once the user has approved it on twitch.tv.</summary>
    public async Task<DeviceCodePrompt> BeginLoginAsync(string clientId, CancellationToken cancellationToken = default)
    {
        CancelPendingLogin();
        _error = null;
        DeviceCodePrompt prompt = await _auth.StartDeviceFlowAsync(clientId, cancellationToken).ConfigureAwait(false);
        _prompt = prompt;
        var flow = new CancellationTokenSource();
        _deviceFlow = flow;
        StateChanged?.Invoke();
        _ = AwaitApprovalAsync(clientId.Trim(), prompt, flow, Volatile.Read(ref _generation));
        return prompt;
    }

    private async Task AwaitApprovalAsync(string clientId, DeviceCodePrompt prompt, CancellationTokenSource flow, int generation)
    {
        try
        {
            TwitchTokens tokens = await _auth.AwaitApprovalAsync(clientId, prompt, flow.Token).ConfigureAwait(false);
            TwitchIdentity identity = await _auth.ValidateAsync(tokens.AccessToken, flow.Token).ConfigureAwait(false);

            // Signed out while this was finishing: the approval belongs to a session that is gone.
            if (Volatile.Read(ref _generation) != generation) return;

            _accessToken = tokens.AccessToken;
            _validatedAt = DateTimeOffset.UtcNow;
            StoreCredentials(new StoredCredentials(tokens.RefreshToken, clientId, identity.Login, identity.UserId, identity.Scopes));
            _error = null;
        }
        catch (OperationCanceledException) { }
        catch (TwitchAuthException ex)
        {
            _error = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_deviceFlow, flow)) { _deviceFlow = null; _prompt = null; }
            flow.Dispose();
            StateChanged?.Invoke();
        }
    }

    public void CancelPendingLogin()
    {
        CancellationTokenSource? flow = _deviceFlow;
        _deviceFlow = null;
        _prompt = null;
        flow?.Cancel();
    }

    public async Task LogoutAsync()
    {
        // Anything in flight is now stale, whether or not cancellation reached it in time.
        Interlocked.Increment(ref _generation);
        CancelPendingLogin();
        string? token = _accessToken;
        string clientId = ClientId;
        _credentials = null;
        _accessToken = null;
        _validatedAt = DateTimeOffset.MinValue;
        _error = null;
        _tokenStore.Clear();
        StateChanged?.Invoke();
        if (token is not null && clientId.Length > 0)
            await _auth.RevokeAsync(clientId, token, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a token known to be valid, renewing it when it is about to run out. Throws
    /// <see cref="TwitchAuthTransientException"/> when Twitch cannot answer right now, which leaves
    /// the login intact, and any other <see cref="TwitchAuthException"/> when there is no login.
    /// </summary>
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken = default)
    {
        if (_credentials is not null && ValidatedToken() is { } known) return known;

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        int generation = Volatile.Read(ref _generation);
        try
        {
            // Read under the lock: another caller may just have spent the refresh token.
            StoredCredentials credentials = _credentials ?? throw NotLoggedIn();
            if (ValidatedToken() is { } token) return token;

            // A refresh token works once, so an answer lost on its way here costs the whole login.
            // A token with time left on it is therefore validated rather than replaced.
            TwitchIdentity? identity = _accessToken is null
                ? null
                : await ValidateOrNullAsync(_accessToken, cancellationToken).ConfigureAwait(false);
            if (identity is null || identity.ExpiresIn <= ValidationInterval)
            {
                credentials = await RefreshAsync(credentials, generation).ConfigureAwait(false);
                identity = await _auth.ValidateAsync(_accessToken!, cancellationToken).ConfigureAwait(false);
            }

            // A logout landed while Twitch was answering. Saving now would sign the user back in.
            if (Volatile.Read(ref _generation) != generation) throw NotLoggedIn();

            _validatedAt = DateTimeOffset.UtcNow;
            StoreCredentials(credentials with { Login = identity.Login, UserId = identity.UserId, Scopes = identity.Scopes });
            return _accessToken!;
        }
        catch (TwitchAuthException ex) when (ex is not TwitchAuthTransientException
            && _credentials is not null && Volatile.Read(ref _generation) == generation)
        {
            // A refresh token Twitch has rejected will never work again – force a clean re-login.
            _credentials = null;
            _accessToken = null;
            _tokenStore.Clear();
            StateChanged?.Invoke();
            throw;
        }
        finally { _refreshLock.Release(); }
    }

    private static TwitchAuthException NotLoggedIn() => new("Du är inte inloggad på Twitch.");

    private string? ValidatedToken() =>
        DateTimeOffset.UtcNow - _validatedAt < ValidationInterval ? _accessToken : null;

    /// <summary>Who the token belongs to, or null when Twitch no longer accepts it.</summary>
    private async Task<TwitchIdentity?> ValidateOrNullAsync(string accessToken, CancellationToken cancellationToken)
    {
        try { return await _auth.ValidateAsync(accessToken, cancellationToken).ConfigureAwait(false); }
        catch (TwitchAuthException ex) when (ex is not TwitchAuthTransientException) { return null; }
    }

    /// <summary>
    /// Trades the refresh token for a new pair and stores it. Takes no cancellation token: Twitch has
    /// spent the old refresh token once it answers, so the answer must be waited for and saved.
    /// </summary>
    private async Task<StoredCredentials> RefreshAsync(StoredCredentials credentials, int generation)
    {
        TwitchTokens tokens = await _auth.RefreshAsync(credentials.ClientId, credentials.RefreshToken).ConfigureAwait(false);
        if (Volatile.Read(ref _generation) != generation) throw NotLoggedIn();

        _accessToken = tokens.AccessToken;
        if (tokens.RefreshToken.Length > 0) credentials = credentials with { RefreshToken = tokens.RefreshToken };
        StoreCredentials(credentials);
        return credentials;
    }

    private void StoreCredentials(StoredCredentials credentials)
    {
        _credentials = credentials;
        try { _tokenStore.Save(credentials); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The login keeps working from memory, and the next validation saves it again.
            AppLog.Warn($"Twitch-inloggningen kunde inte sparas: {ex.Message}");
        }
    }

    /// <summary>
    /// The IRC password, so the authenticated chat connection can send messages. Null when logged out,
    /// and also when Twitch cannot answer right now; <see cref="IsLoggedIn"/> tells the two apart.
    /// </summary>
    public async Task<string?> TryGetIrcTokenAsync(CancellationToken cancellationToken = default)
    {
        if (!IsLoggedIn) return null;
        try { return await GetAccessTokenAsync(cancellationToken).ConfigureAwait(false); }
        catch (TwitchAuthException) { return null; }
    }

    public void Dispose()
    {
        CancelPendingLogin();
        _refreshLock.Dispose();
    }
}

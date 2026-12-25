using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace TwitchOverlayHelper.Twitch;

/// <summary>The code the user types on twitch.tv/activate while the app polls for approval.</summary>
public sealed record DeviceCodePrompt(string DeviceCode, string UserCode, string VerificationUri, int ExpiresInSeconds, int IntervalSeconds);

public sealed record TwitchTokens(string AccessToken, string RefreshToken, string[] Scopes);

public sealed record TwitchIdentity(string UserId, string Login, string[] Scopes)
{
    /// <summary>How long the validated token still works. Zero when Twitch did not say.</summary>
    public TimeSpan ExpiresIn { get; init; }
}

public class TwitchAuthException(string message) : Exception(message);

/// <summary>
/// Twitch could not answer right now (rate limit, an outage or no network) rather than rejecting the login.
/// The saved credentials are still good and must survive, so the user is not signed out by a hiccup.
/// </summary>
public sealed class TwitchAuthTransientException(string message) : TwitchAuthException(message);

/// <summary>
/// Device Code Flow. Chosen over the authorization-code flow because it needs no client secret
/// and no redirect URI, which is the only shape that fits a desktop app we ship as a single exe.
/// </summary>
public sealed class TwitchAuth(HttpClient httpClient, IReadOnlyList<string>? scopes = null)
{
    // Per instance because the app logs in twice: as the streamer with RequiredScopes, and as a
    // chat bot that must not be asked for more than BotScopes.
    private readonly IReadOnlyList<string> _scopes = scopes is { Count: > 0 } ? scopes : RequiredScopes;

    private const string NoAnswer = "Twitch svarar inte just nu. Försök igen om en stund.";

    /// <summary>Channel point redemptions, in your own channel only.</summary>
    public const string RedemptionsScope = "channel:read:redemptions";

    /// <summary>
    /// Creating channel point rewards and answering their redemptions – fulfilled, or cancelled,
    /// which is what hands the viewer their points back.
    ///
    /// <para>Twitch only lets an app answer redemptions of rewards that same app created, so a
    /// reward set up by hand in the creator dashboard can never be refunded from this app.</para>
    /// </summary>
    public const string ManageRedemptionsScope = "channel:manage:redemptions";

    /// <summary>Shoutouts, in channels you moderate. The read scope is enough; we never send one.</summary>
    public const string ShoutoutsScope = "moderator:read:shoutouts";

    /// <summary>Power-ups and cheers through channel.bits.use, in your own channel only.</summary>
    public const string BitsScope = "bits:read";

    /// <summary>Hype trains, in your own channel only.</summary>
    public const string HypeTrainScope = "channel:read:hype_train";

    /// <summary>
    /// The emotes this account may send anywhere – subscriber and follower emotes above all. The
    /// channel's own emotes and the global ones need no scope.
    /// </summary>
    public const string EmotesScope = "user:read:emotes";

    /// <summary>
    /// What the app asks Twitch for at login. Every one of these is optional at run time: a login
    /// that lacks a scope keeps working with the feature behind that scope switched off.
    /// </summary>
    public static readonly string[] RequiredScopes =
    [
        "chat:read",
        "chat:edit",
        "moderator:manage:banned_users",
        "moderator:manage:chat_messages",
        "channel:manage:raids",
        "user:read:follows",
        RedemptionsScope,
        ManageRedemptionsScope,
        ShoutoutsScope,
        BitsScope,
        HypeTrainScope,
        EmotesScope
    ];

    /// <summary>
    /// All a chat bot needs: read the room it is in, and write in it. Deliberately nothing else,
    /// so the bot's stored token carries no moderator powers.
    /// </summary>
    public static readonly string[] BotScopes = ["chat:read", "chat:edit"];

    public static string ScopeString => string.Join(' ', RequiredScopes);

    /// <summary>
    /// Which of <see cref="RequiredScopes"/> a stored login does not have. A refresh only hands
    /// back the scopes the token was originally granted, so a login can lack scopes added later.
    /// </summary>
    public static IReadOnlyList<string> MissingScopes(IEnumerable<string>? granted) =>
        MissingScopes(granted, RequiredScopes);

    /// <summary>Which of <paramref name="wanted"/> a login does not have; used for the bot's narrower set.</summary>
    public static IReadOnlyList<string> MissingScopes(IEnumerable<string>? granted, IReadOnlyList<string> wanted)
    {
        var have = new HashSet<string>(granted ?? [], StringComparer.OrdinalIgnoreCase);
        return wanted.Where(scope => !have.Contains(scope)).ToArray();
    }

    /// <summary>The feature behind a scope, worded for someone deciding whether to log in again.</summary>
    public static string DescribeScope(string scope) => scope switch
    {
        RedemptionsScope => "inlösta belöningar",
        ManageRedemptionsScope => "återbetalning av pet-belöningar",
        ShoutoutsScope => "shoutouts",
        BitsScope => "power-ups och förstorade emotes",
        HypeTrainScope => "hypetåg",
        EmotesScope => "dina egna emotes i emote-väljaren",
        "chat:read" => "läsa chatten",
        "chat:edit" => "skriva i chatten",
        "moderator:manage:banned_users" => "timeout och ban",
        "moderator:manage:chat_messages" => "ta bort meddelanden",
        "channel:manage:raids" => "starta raid",
        "user:read:follows" => "kanallistan i raid-väljaren",
        _ => scope
    };

    public async Task<DeviceCodePrompt> StartDeviceFlowAsync(string clientId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(clientId)) throw new TwitchAuthException("Fyll i Client ID först.");

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId.Trim(),
            ["scopes"] = string.Join(' ', _scopes)
        });
        (HttpStatusCode status, JsonElement json) = await PostAsync("device", content, cancellationToken).ConfigureAwait(false);
        if (status != HttpStatusCode.OK)
            throw Failure(status, json, "Twitch nekade inloggningen. Kontrollera att Client ID hör till en app av typen “Public”.");

        return new DeviceCodePrompt(
            json.GetProperty("device_code").GetString()!,
            json.GetProperty("user_code").GetString()!,
            json.TryGetProperty("verification_uri", out JsonElement uri) ? uri.GetString()! : "https://www.twitch.tv/activate",
            json.TryGetProperty("expires_in", out JsonElement expires) ? expires.GetInt32() : 1800,
            Math.Max(1, json.TryGetProperty("interval", out JsonElement interval) ? interval.GetInt32() : 5));
    }

    /// <summary>
    /// Polls until the user approves, the code expires, or the caller cancels. Polls Twitch could not
    /// answer are skipped over.
    /// </summary>
    public async Task<TwitchTokens> AwaitApprovalAsync(string clientId, DeviceCodePrompt prompt, CancellationToken cancellationToken = default)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(prompt.ExpiresInSeconds);
        var delay = TimeSpan.FromSeconds(prompt.IntervalSeconds);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId.Trim(),
                ["device_code"] = prompt.DeviceCode,
                ["scopes"] = string.Join(' ', _scopes),
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code"
            });
            HttpStatusCode status;
            JsonElement json;
            try { (status, json) = await PostAsync("token", content, cancellationToken).ConfigureAwait(false); }
            catch (TwitchAuthTransientException) { continue; }

            if (status == HttpStatusCode.OK) return ReadTokens(json);

            string message = DescribeError(json, string.Empty);
            // "authorization_pending" simply means the user has not finished on twitch.tv yet.
            if (status == HttpStatusCode.BadRequest && message.Contains("pending", StringComparison.OrdinalIgnoreCase)) continue;
            // Twitch reports this the OAuth way, with an underscore; the spaced form is accepted too.
            if (message.Contains("slow_down", StringComparison.OrdinalIgnoreCase)
                || message.Contains("slow down", StringComparison.OrdinalIgnoreCase)) { delay += TimeSpan.FromSeconds(2); continue; }
            if (IsTransient(status)) continue;
            throw new TwitchAuthException(message.Length > 0 ? message : "Inloggningen avbröts av Twitch.");
        }

        throw new TwitchAuthException("Koden hann gå ut. Försök logga in igen.");
    }

    public async Task<TwitchTokens> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellationToken = default)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId.Trim(),
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token"
        });
        (HttpStatusCode status, JsonElement json) = await PostAsync("token", content, cancellationToken).ConfigureAwait(false);
        if (status != HttpStatusCode.OK)
            throw Failure(status, json, "Den sparade inloggningen gick inte att förnya. Logga in igen.");
        return ReadTokens(json);
    }

    /// <summary>Resolves who the token belongs to; Helix moderation calls need the moderator's own user id.</summary>
    public async Task<TwitchIdentity> ValidateAsync(string accessToken, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://id.twitch.tv/oauth2/validate");
        request.Headers.TryAddWithoutValidation("Authorization", "OAuth " + accessToken);
        (HttpStatusCode status, JsonElement json) = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (status != HttpStatusCode.OK)
            throw Failure(status, json, "Twitch godkände inte den sparade inloggningen.");

        return new TwitchIdentity(
            json.GetProperty("user_id").GetString()!,
            json.GetProperty("login").GetString()!,
            json.TryGetProperty("scopes", out JsonElement scopes) && scopes.ValueKind == JsonValueKind.Array
                ? scopes.EnumerateArray().Select(s => s.GetString() ?? string.Empty).ToArray()
                : [])
        {
            ExpiresIn = TimeSpan.FromSeconds(json.TryGetProperty("expires_in", out JsonElement expires) ? expires.GetInt32() : 0)
        };
    }

    public async Task RevokeAsync(string clientId, string accessToken, CancellationToken cancellationToken = default)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId.Trim(),
            ["token"] = accessToken
        });
        try { await PostAsync("revoke", content, cancellationToken).ConfigureAwait(false); }
        catch (TwitchAuthTransientException) { /* Logging out locally must succeed even if Twitch is unreachable. */ }
    }

    private async Task<(HttpStatusCode Status, JsonElement Json)> PostAsync(string endpoint, HttpContent content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://id.twitch.tv/oauth2/" + endpoint) { Content = content };
        return await SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends one request and returns whatever Twitch answered. Throws
    /// <see cref="TwitchAuthTransientException"/> when no answer came: no network, or a timeout.
    /// </summary>
    private async Task<(HttpStatusCode Status, JsonElement Json)> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return (response.StatusCode, await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new TwitchAuthTransientException(NoAnswer);
        }
    }

    /// <summary>
    /// Separates "Twitch says no" from "Twitch is busy". Only the former means the stored login is
    /// dead; treating a 429 or a 503 as final would sign the user out over a passing outage.
    /// </summary>
    private static TwitchAuthException Failure(HttpStatusCode status, JsonElement json, string fallback) =>
        IsTransient(status)
            ? new TwitchAuthTransientException(DescribeError(json, NoAnswer))
            : new TwitchAuthException(DescribeError(json, fallback));

    private static bool IsTransient(HttpStatusCode status) =>
        status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int)status >= 500;

    private static TwitchTokens ReadTokens(JsonElement json) => new(
        json.GetProperty("access_token").GetString()!,
        json.TryGetProperty("refresh_token", out JsonElement refresh) ? refresh.GetString() ?? string.Empty : string.Empty,
        json.TryGetProperty("scope", out JsonElement scope) && scope.ValueKind == JsonValueKind.Array
            ? scope.EnumerateArray().Select(s => s.GetString() ?? string.Empty).ToArray()
            : []);

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        try { return JsonDocument.Parse(body.Length == 0 ? "{}" : body).RootElement.Clone(); }
        catch (JsonException) { return JsonDocument.Parse("{}").RootElement.Clone(); }
    }

    private static string DescribeError(JsonElement json, string fallback)
    {
        if (json.TryGetProperty("message", out JsonElement message) && message.ValueKind == JsonValueKind.String)
        {
            string text = message.GetString() ?? string.Empty;
            if (text.Length > 0) return text;
        }
        if (json.TryGetProperty("error", out JsonElement error) && error.ValueKind == JsonValueKind.String)
            return error.GetString() ?? fallback;
        return fallback;
    }
}

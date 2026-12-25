using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TwitchOverlayHelper.Bot;
using TwitchOverlayHelper.Models;
using TwitchOverlayHelper.Twitch;

namespace TwitchOverlayHelper.Tests;

/// <summary>A loopback WebSocket server; <paramref name="serve"/> gets each socket and its number, counted from 1.</summary>
internal sealed class FakeSocketServer(Func<WebSocket, int, Task> serve) : IAsyncDisposable
{
    private WebApplication? _app;
    private int _connections;

    public int Connections => Volatile.Read(ref _connections);

    public string Url { get; private set; } = string.Empty;

    public async Task<FakeSocketServer> StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Map("/", async (HttpContext http) =>
        {
            using WebSocket socket = await http.WebSockets.AcceptWebSocketAsync();
            await serve(socket, Interlocked.Increment(ref _connections));
        });
        await _app.StartAsync();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
            .Addresses.Single().Replace("http://", "ws://", StringComparison.Ordinal);
        return this;
    }

    public static Task SendAsync(WebSocket socket, string text) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>The next message, or null once the client is gone.</summary>
    public static async Task<string?> ReceiveAsync(WebSocket socket)
    {
        byte[] buffer = new byte[8192];
        try
        {
            WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, CancellationToken.None);
            return result.MessageType == WebSocketMessageType.Close ? null : Encoding.UTF8.GetString(buffer, 0, result.Count);
        }
        catch (WebSocketException) { return null; }
    }

    public async ValueTask DisposeAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        try { await _app!.StopAsync(deadline.Token); } catch (OperationCanceledException) { }
        await _app!.DisposeAsync();
    }
}

/// <summary>Answers Twitch's login service through <see cref="TwitchAuthHandler"/> and Helix from a queue of statuses, 202 when it is empty.</summary>
internal sealed class FakeTwitchHttp : HttpMessageHandler
{
    private readonly HttpMessageInvoker _login;

    public FakeTwitchHttp() => _login = new HttpMessageInvoker(Auth);

    public TwitchAuthHandler Auth { get; } = new();

    public ConcurrentQueue<HttpStatusCode> HelixStatuses { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        request.RequestUri!.Host == "id.twitch.tv"
            ? _login.SendAsync(request, cancellationToken)
            : Task.FromResult(new HttpResponseMessage(HelixStatuses.TryDequeue(out HttpStatusCode status) ? status : HttpStatusCode.Accepted)
            {
                Content = new StringContent("{}")
            });
}

public sealed class TwitchConnectionTests
{
    private const string Welcome = """{"metadata":{"message_type":"session_welcome"},"payload":{"session":{"id":"s1"}}}""";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static TwitchSession LoggedIn(HttpMessageHandler http)
    {
        var store = new TokenStore(TokenPath());
        return new TwitchSession(new HttpClient(http), store);
    }

    private static string TokenPath()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".bin");
        new TokenStore(path).Save(new StoredCredentials("refresh", "client", "streamern", "42", TwitchAuth.RequiredScopes));
        return path;
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Patience);
        while (!condition() && !deadline.IsCancellationRequested) await Task.Delay(20);
        return condition();
    }

    private static async Task ReadToEndAsync(WebSocket socket)
    {
        while (await FakeSocketServer.ReceiveAsync(socket) is not null) { }
    }

    private static Task<FakeSocketServer> SilentChatAsync() =>
        new FakeSocketServer((socket, _) => ReadToEndAsync(socket)).StartAsync();

    private static Task<FakeSocketServer> EventSubAsync() => new FakeSocketServer(async (socket, _) =>
    {
        await FakeSocketServer.SendAsync(socket, Welcome);
        await ReadToEndAsync(socket);
    }).StartAsync();

    [Fact]
    public async Task ConnectAsync_ShouldReplaceTheAnonymousConnection_WhenATokenBecomesAvailable()
    {
        await using FakeSocketServer server = await SilentChatAsync();
        await using var sut = new TwitchChatClient { ServerUri = new Uri(server.Url), TokenRetryInterval = TimeSpan.FromMilliseconds(50) };
        int asked = 0;

        await sut.ConnectAsync("kanalen", "streamern", _ => Task.FromResult(++asked < 3 ? null : "token"), "42");

        (await EventuallyAsync(() => sut.CanSend)).Should().BeTrue();
        server.Connections.Should().Be(2);
    }

    [Fact]
    public async Task ConnectAsync_ShouldStayAnonymous_WhenNoLoginWasAskedFor()
    {
        await using FakeSocketServer server = await SilentChatAsync();
        await using var sut = new TwitchChatClient { ServerUri = new Uri(server.Url), TokenRetryInterval = TimeSpan.FromMilliseconds(20) };

        await sut.ConnectAsync("kanalen");
        await EventuallyAsync(() => server.Connections == 1);
        await Task.Delay(200);

        server.Connections.Should().Be(1);
        sut.CanSend.Should().BeFalse();
    }

    [Fact]
    public async Task SendMessageAsync_ShouldEchoLaterLinesAtOnce_WhenAnEarlierLineWentUnanswered()
    {
        int lines = 0;
        await using FakeSocketServer server = await new FakeSocketServer(async (socket, _) =>
        {
            while (await FakeSocketServer.ReceiveAsync(socket) is { } received)
                if (received.StartsWith("PRIVMSG", StringComparison.Ordinal) && ++lines > 1)
                    await FakeSocketServer.SendAsync(socket, $"@id=m{lines};display-name=Benji;badges= :tmi.twitch.tv USERSTATE #kanalen\r\n");
        }).StartAsync();
        await using var sut = new TwitchChatClient { ServerUri = new Uri(server.Url) };
        var echoes = new ConcurrentQueue<ChatMessage>();
        sut.MessageReceived += echoes.Enqueue;
        await sut.ConnectAsync("kanalen", "streamern", _ => Task.FromResult<string?>("token"), "42");
        await EventuallyAsync(() => sut.CanSend);
        await sut.SendMessageAsync("obesvarad");

        await sut.SendMessageAsync("andra").WaitAsync(TimeSpan.FromSeconds(3));
        await sut.SendMessageAsync("tredje").WaitAsync(TimeSpan.FromSeconds(3));

        echoes.Select(echo => echo.Text).Should().Equal("andra", "tredje");
        // The ids cannot be told apart from the missing answer's, so they must not reach Helix.
        echoes.Should().OnlyContain(echo => echo.IsLocalEcho);
    }

    [Fact]
    public async Task ApplyAsync_ShouldConnectTheBotLater_WhenTwitchCannotGiveItATokenAtFirst()
    {
        await using FakeSocketServer server = await SilentChatAsync();
        var http = new FakeTwitchHttp();
        http.Auth.QueueTokenResponse(HttpStatusCode.ServiceUnavailable, "{}");
        http.Auth.QueueTokenResponse(HttpStatusCode.ServiceUnavailable, "{}");
        var chat = new TwitchChatClient { ServerUri = new Uri(server.Url), TokenRetryInterval = TimeSpan.FromMilliseconds(50) };
        await using var sut = new BotAccount(new HttpClient(http), TokenPath(), chat);
        var statuses = new ConcurrentQueue<string>();
        sut.StatusChanged += statuses.Enqueue;

        await sut.ApplyAsync("kanalen", wanted: true);

        (await EventuallyAsync(() => sut.CanSend)).Should().BeTrue();
        (await EventuallyAsync(() => statuses.LastOrDefault() == "Boten är ansluten som streamern i #kanalen.")).Should().BeTrue();
    }

    [Fact]
    public async Task EventSub_ShouldTryAgain_WhenTheTokenCannotBeRefreshedRightNow()
    {
        await using FakeSocketServer server = await EventSubAsync();
        var http = new FakeTwitchHttp();
        http.Auth.QueueTokenResponse(HttpStatusCode.ServiceUnavailable, "{}");
        TwitchSession session = LoggedIn(http);
        await using var sut = new TwitchEventSubClient(session, new TwitchApiClient(new HttpClient(http), session)) { SocketUrl = server.Url };
        EventSubCoverage covered = EventSubCoverage.Nothing;
        sut.CoverageChanged += coverage => covered = coverage;

        await sut.StartAsync("42");

        (await EventuallyAsync(() => covered.Redemptions)).Should().BeTrue();
        sut.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task EventSub_ShouldStop_WhenTheLoginIsRejected()
    {
        await using FakeSocketServer server = await EventSubAsync();
        var http = new FakeTwitchHttp();
        http.Auth.QueueTokenResponse(HttpStatusCode.BadRequest, """{"message":"Invalid refresh token"}""");
        TwitchSession session = LoggedIn(http);
        await using var sut = new TwitchEventSubClient(session, new TwitchApiClient(new HttpClient(http), session)) { SocketUrl = server.Url };

        await sut.StartAsync("42");

        (await EventuallyAsync(() => !sut.IsRunning)).Should().BeTrue();
        server.Connections.Should().Be(1);
    }

    [Fact]
    public async Task EventSub_ShouldReconnect_WhenTwitchGoesSilent()
    {
        await using FakeSocketServer server = await EventSubAsync();
        var http = new FakeTwitchHttp();
        TwitchSession session = LoggedIn(http);
        await using var sut = new TwitchEventSubClient(session, new TwitchApiClient(new HttpClient(http), session))
        {
            SocketUrl = server.Url,
            SilenceLimit = TimeSpan.FromMilliseconds(500)
        };

        await sut.StartAsync("42");

        (await EventuallyAsync(() => server.Connections >= 2)).Should().BeTrue();
    }

    [Fact]
    public async Task EventSub_ShouldAskForTheTopicAgain_WhenTwitchWasTooBusyToAnswer()
    {
        await using FakeSocketServer server = await EventSubAsync();
        var http = new FakeTwitchHttp();
        http.HelixStatuses.Enqueue(HttpStatusCode.ServiceUnavailable);
        TwitchSession session = LoggedIn(http);
        await using var sut = new TwitchEventSubClient(session, new TwitchApiClient(new HttpClient(http), session))
        {
            SocketUrl = server.Url,
            SubscribeRetryInterval = TimeSpan.FromMilliseconds(100)
        };
        var coverages = new ConcurrentQueue<EventSubCoverage>();
        sut.CoverageChanged += coverages.Enqueue;

        await sut.StartAsync("42");

        (await EventuallyAsync(() => coverages.Count == 2)).Should().BeTrue();
        coverages.Select(coverage => coverage.Redemptions).Should().Equal(false, true);
        coverages.Should().OnlyContain(coverage => coverage.HypeTrain);
        server.Connections.Should().Be(1);
    }
}

public sealed class ReconnectBackoffTests
{
    private readonly ReconnectBackoff _sut = new(stepSeconds: 2, maxSeconds: 5);

    [Fact]
    public void AfterFailure_ShouldWaitLongerUpToTheMaximum_WhenAttemptsKeepFailing()
    {
        double[] waits = [.. Enumerable.Range(0, 4).Select(_ => _sut.AfterFailure(TimeSpan.FromSeconds(1)).TotalSeconds)];

        waits.Should().Equal(2, 4, 5, 5);
    }

    [Fact]
    public void AfterFailure_ShouldStartOver_WhenTheConnectionHadHeld()
    {
        _sut.AfterFailure(TimeSpan.FromSeconds(1));
        _sut.AfterFailure(TimeSpan.FromSeconds(1));

        _sut.AfterFailure(TimeSpan.FromHours(1)).Should().Be(TimeSpan.FromSeconds(2));
    }
}

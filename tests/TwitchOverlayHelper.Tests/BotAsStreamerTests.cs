using AwesomeAssertions;
using TwitchOverlayHelper.Bot;
using TwitchOverlayHelper.Models;
using TwitchOverlayHelper.Settings;

namespace TwitchOverlayHelper.Tests;

/// <summary>
/// The bot writing as the streamer. One account carries both, so the only thing that tells them
/// apart is that the bot is in the middle of writing the line when the chat hands it back.
/// </summary>
public sealed class BotAsStreamerTests : IAsyncDisposable
{
    private readonly AppSettings _settings = new();
    private readonly List<string> _written = [];
    private readonly List<bool> _echoesSeenAsOwn = [];
    private readonly BotSender _sender;
    private readonly BotService _sut;

    public BotAsStreamerTests()
    {
        _settings.Normalize();
        _settings.Bot.Mode = BotMode.Streamer;
        _sender = new BotSender(WriteAndEcho, () => 20);
        _sut = new BotService(_settings, _sender, new BotContext(() => [], () => "streamern"));
    }

    public async ValueTask DisposeAsync()
    {
        _sut.Dispose();
        await _sender.DisposeAsync();
    }

    [Fact]
    public void IsOwnMessage_ShouldBeFalse_WhenTheStreamerTypedTheLine()
    {
        _sut.IsOwnMessage(FromStreamer("hej allihop")).Should().BeFalse();
    }

    [Fact]
    public async Task OnChatMessage_ShouldAnswer_WhenTheStreamerTypesACommand()
    {
        _settings.Bot.Commands.Add(new BotCommand { Command = "!discord", Response = "exempel.se/discord" });

        _sut.OnChatMessage(FromStreamer("!discord"));

        (await Written(1)).Should().Equal("exempel.se/discord");
    }

    [Theory]
    [InlineData("!discord igen", "en vanlig rad")]
    [InlineData("/me vinkar till chatten", "en action")]
    [InlineData("första raden\nandra raden", "en rad med radbrytning")]
    public async Task IsOwnMessage_ShouldBeTrue_WhenTheChatHandsBackTheBotsLine(string line, string because)
    {
        _sender.Enqueue(line);
        await Written(1);

        _echoesSeenAsOwn.Should().Equal([true], because);
    }

    [Fact]
    public async Task IsOwnMessage_ShouldBeTrue_WhenTheChatHandsBackALineItCutShort()
    {
        _sender.Enqueue(new string('a', 495));
        await Written(1);

        _echoesSeenAsOwn.Should().Equal(true);
    }

    [Fact]
    public async Task OnChatMessage_ShouldNotAnswerTheBotsOwnLine_WhenItReadsLikeACommand()
    {
        _settings.Bot.Commands.Add(new BotCommand { Command = "!discord", Response = "!discord ligger på exempel.se", CooldownSeconds = 0 });

        _sut.OnChatMessage(FromStreamer("!discord"));
        await Written(1);
        await Task.Delay(100);

        _written.Should().ContainSingle();
    }

    /// <summary>Hands a line back the way the chat connection does: before the send returns, reshaped.</summary>
    private Task WriteAndEcho(string text, CancellationToken token)
    {
        string echo = text.Replace('\n', ' ');
        if (echo.Length > 480) echo = echo[..480];
        if (echo.StartsWith("/me ", StringComparison.Ordinal)) echo = echo[4..];
        ChatMessage message = FromStreamer(echo);
        lock (_written)
        {
            _echoesSeenAsOwn.Add(_sut.IsOwnMessage(message));
            _written.Add(text);
        }
        _sut.OnChatMessage(message);
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<string>> Written(int count)
    {
        for (int waited = 0; waited < 3000; waited += 20)
        {
            lock (_written)
                if (_written.Count >= count) return _written.ToArray();
            await Task.Delay(20);
        }
        lock (_written) return _written.ToArray();
    }

    private static ChatMessage FromStreamer(string text) =>
        new(Guid.NewGuid().ToString("N"), "Streamern", text, null, [], false, false, DateTimeOffset.Now)
        {
            UserLogin = "streamern",
            UserId = "1"
        };
}

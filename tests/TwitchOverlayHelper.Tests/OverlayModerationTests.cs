using System.Windows.Controls;
using AwesomeAssertions;
using TwitchOverlayHelper.Models;
using TwitchOverlayHelper.Nicknames;
using TwitchOverlayHelper.Overlay;
using TwitchOverlayHelper.Settings;
using TwitchOverlayHelper.Twitch;

namespace TwitchOverlayHelper.Tests;

public sealed class OverlayModerationTests
{
    [Fact]
    public Task ApplyModeration_ShouldRemoveTheLineAndTheQuoteOfIt_WhenAMessageIsDeleted() => WpfThread.RunAsync(() =>
    {
        var sut = new OverlayWindow(new AppSettings(), new TwitchBadgeCatalog(), new NicknameBook());
        sut.AddMessage(Message("borttagen"));
        sut.AddMessage(Message("svar") with { Reply = new ChatReply("borttagen", "7", "kajsa", "Kajsa", "elakt") });

        sut.ApplyModeration(new ChatModerationEvent(ChatEventKind.MessageDeleted, "borttagen", null, null, null, DateTimeOffset.Now));

        ChatMessage left = Shown(sut).Should().ContainSingle().Subject;
        left.Id.Should().Be("svar");
        left.Reply.Should().BeNull();
        sut.Close();
        return Task.CompletedTask;
    });

    private static ChatMessage Message(string id) =>
        new(id, "Pelle", "hej", null, [], IsFirstMessage: false, IsHighlighted: false, DateTimeOffset.Now);

    private static IEnumerable<ChatMessage> Shown(OverlayWindow overlay) =>
        overlay.MessagePanel.Children.OfType<Border>().Select(card => ((ChatTimelineItem)card.Tag).Message!);
}

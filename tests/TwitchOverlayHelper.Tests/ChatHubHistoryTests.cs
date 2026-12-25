using System.Net.Http;
using AwesomeAssertions;
using TwitchOverlayHelper.Models;
using TwitchOverlayHelper.Nicknames;
using TwitchOverlayHelper.Pets;
using TwitchOverlayHelper.Settings;
using TwitchOverlayHelper.Twitch;
using TwitchOverlayHelper.Web;

namespace TwitchOverlayHelper.Tests;

/// <summary>
/// The timeline the hub keeps: what survives a channel being set, and what counts as a change worth
/// writing to disk. Both are about the restart – the saved history is put back before anything is
/// connected, and it has to still be there once the stream starts.
/// </summary>
public sealed class ChatHubHistoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 9, 21, 0, 0, TimeSpan.Zero);

    /// <summary>Shared so the pets that ship with the app are written out once, not once per test.</summary>
    private static readonly string PetsFolder = Path.Combine(Path.GetTempPath(), "toh-tests-pets");

    private static ChatHub Hub(string channel)
    {
        var settings = new AppSettings { Channel = channel };
        settings.Normalize();
        return new ChatHub(settings, new TwitchBadgeCatalog(), new TwitchSession(new HttpClient()),
            new PetRegistry(), new PetCatalog(PetsFolder), new NicknameBook());
    }

    private static ChatMessage Message(string id, string text) =>
        new(id, "Kajsa", text, "#A970FF", [], false, false, Now) { UserId = "7", UserLogin = "kajsa" };

    private static ChatMessage MessageAt(string id, DateTimeOffset at) =>
        new(id, "Kajsa", "hej", "#A970FF", [], false, false, at) { UserId = "7", UserLogin = "kajsa" };

    private static ChatMessage ReplyTo(ChatMessage parent) =>
        new("svar", "Ove", "va?", "#1F9D55", [], false, false, Now)
        {
            UserId = "9",
            UserLogin = "ove",
            Reply = new ChatReply(parent.Id, parent.UserId, parent.UserLogin, parent.DisplayName, parent.Text)
        };

    public static TheoryData<ChatModerationEvent> ActionsAgainstTheParent =>
    [
        new ChatModerationEvent(ChatEventKind.MessageDeleted, "a", null, "kajsa", null, Now),
        new ChatModerationEvent(ChatEventKind.UserPurged, null, "7", null, 600, Now),
        new ChatModerationEvent(ChatEventKind.UserPurged, null, null, "kajsa", 600, Now)
    ];

    [Theory]
    [MemberData(nameof(ActionsAgainstTheParent))]
    public void PublishModeration_ShouldTakeTheQuoteOutOfTheReply_WhenTheAnsweredLineIsRemoved(ChatModerationEvent moderation)
    {
        ChatHub hub = Hub("kanalen");
        ChatMessage parent = Message("a", "något fult");
        hub.PublishMessage(parent);
        hub.PublishMessage(ReplyTo(parent));

        hub.PublishModeration(moderation);

        ChatMessage reply = hub.SnapshotHistory().Should().ContainSingle().Which.Message!;
        reply.Text.Should().Be("va?");
        reply.Reply.Should().BeNull();
    }

    [Fact]
    public void PublishModeration_ShouldLeaveTheQuote_WhenSomeoneElsesLineIsRemoved()
    {
        ChatHub hub = Hub("kanalen");
        hub.PublishMessage(ReplyTo(Message("a", "hej")));

        hub.PublishModeration(new ChatModerationEvent(ChatEventKind.MessageDeleted, "b", null, "lisa", null, Now));

        hub.SnapshotHistory().Should().ContainSingle().Which.Message!.Reply.Should().NotBeNull();
    }

    [Fact]
    public async Task MergeHistory_ShouldKeepEveryLiveLine_WhenChatArrivesDuringTheMerge()
    {
        ChatHub hub = Hub("kanalen");
        DateTimeOffset now = DateTimeOffset.Now;
        ChatTimelineItem[] fetched = [ChatTimelineItem.Of(MessageAt("tidigare", now.AddMinutes(-5)))];
        string[] live = Enumerable.Range(0, 150).Select(i => $"live-{i}").ToArray();

        Task chat = Task.Run(() =>
        {
            foreach (string id in live)
            {
                hub.PublishMessage(MessageAt(id, now));
                Thread.SpinWait(2000);
            }
        });
        while (!chat.IsCompleted) hub.MergeHistory(fetched);
        await chat;

        hub.SnapshotHistory().Select(item => item.Message!.Id).Should().Contain(live).And.Contain("tidigare");
    }

    [Fact]
    public void ConnectingToTheChannelTheHistoryCameFromKeepsIt()
    {
        ChatHub hub = Hub("kanalen");
        hub.ReplaceHistory([ChatTimelineItem.Of(Message("a", "hej"))]);

        // What the app does on the first connect after a restart: same room, same lines.
        hub.SetChannel("kanalen");

        ChatTimelineItem kept = Assert.Single(hub.SnapshotHistory());
        Assert.Equal("a", kept.Message?.Id);
    }

    [Fact]
    public void ConnectingToAnotherChannelDropsTheRestoredHistory()
    {
        ChatHub hub = Hub("kanalen");
        hub.ReplaceHistory([ChatTimelineItem.Of(Message("a", "hej"))]);

        hub.SetChannel("annan");

        Assert.Empty(hub.SnapshotHistory());
    }

    [Fact]
    public void SampleLinesAreNeverHandedOutForSaving()
    {
        ChatHub hub = Hub("kanalen");
        hub.ShowSamples();

        Assert.Empty(hub.SnapshotHistory());
    }

    [Fact]
    public void RestoredLinesSurviveTheFirstRealMessage()
    {
        ChatHub hub = Hub("kanalen");
        hub.ReplaceHistory([ChatTimelineItem.Of(Message("a", "hej"))]);

        hub.PublishMessage(Message("b", "och hej igen"));

        Assert.Equal(["a", "b"], hub.SnapshotHistory().Select(item => item.Message?.Id));
    }

    [Fact]
    public void SampleLinesGoWhenTheFirstRealMessageArrives()
    {
        ChatHub hub = Hub("kanalen");
        hub.ShowSamples();

        hub.PublishMessage(Message("b", "hej"));

        ChatTimelineItem only = Assert.Single(hub.SnapshotHistory());
        Assert.Equal("b", only.Message?.Id);
    }

    // The samples were never part of what gets written to disk, so taking them down cannot be a
    // change to it: a version bump here would rewrite the file for something that was never in it.
    [Fact]
    public void TakingThePreviewDownIsNotAChangeWorthSaving()
    {
        ChatHub hub = Hub("kanalen");
        hub.ShowSamples();
        long before = hub.HistoryVersion;

        hub.ClearSamples();

        Assert.Equal(before, hub.HistoryVersion);
        Assert.Empty(hub.SnapshotHistory());
    }

    // Once the preview is down, the lines that follow are the timeline and nothing may wipe them.
    [Fact]
    public void LinesAfterThePreviewIsDownAreKept()
    {
        ChatHub hub = Hub("kanalen");
        hub.ShowSamples();
        hub.ClearSamples();

        hub.PublishMessage(Message("a", "hej"));
        hub.PublishMessage(Message("b", "hej igen"));

        Assert.Equal(["a", "b"], hub.SnapshotHistory().Select(item => item.Message?.Id));
    }

    /// <summary>
    /// The broadcaster typing /clear reaches us as a CLEARCHAT with no target, and it has to empty
    /// the timeline the same way it empties the chat everyone else is looking at – including the
    /// copy on disk, or the room would be full again after the next restart.
    /// </summary>
    [Fact]
    public void ClearingTheRoomEmptiesTheTimeline()
    {
        ChatHub hub = Hub("kanalen");
        hub.PublishMessage(Message("a", "hej"));
        hub.PublishMessage(Message("b", "hej igen"));
        long before = hub.HistoryVersion;

        hub.PublishModeration(new ChatModerationEvent(ChatEventKind.ChatCleared, null, null, null, null, Now));

        Assert.Empty(hub.SnapshotHistory());
        // The file has to be rewritten, or a restart brings the cleared lines straight back.
        Assert.NotEqual(before, hub.HistoryVersion);
    }

    // A timeout takes back what somebody said, not the fact that they subscribed – so the cards stay
    // where every view already leaves them.
    [Fact]
    public void ClearingTheRoomLeavesTheEventCardsStanding()
    {
        ChatHub hub = Hub("kanalen");
        hub.PublishMessage(Message("a", "hej"));
        hub.PublishEvent(new ChatEvent(ChatEventType.Subscription, "sub-1", "Kajsa", Now) { UserLogin = "kajsa" });

        hub.PublishModeration(new ChatModerationEvent(ChatEventKind.ChatCleared, null, null, null, null, Now));

        ChatTimelineItem only = Assert.Single(hub.SnapshotHistory());
        Assert.Equal("sub-1", only.Event?.Id);
    }

    [Fact]
    public void MarkingAMessageCountsAsAChangeWorthSaving()
    {
        ChatHub hub = Hub("kanalen");
        hub.PublishMessage(Message("a", "hej"));
        long before = hub.HistoryVersion;

        // A Gigantify marker on a line already in the history. Nothing else will arrive in a quiet
        // chat, so this has to be what tells the saver the file is out of date.
        hub.PublishMessageUpdate(Message("a", "hej") with { GigantifiedEmoteId = "25" });

        Assert.NotEqual(before, hub.HistoryVersion);
        Assert.Equal("25", Assert.Single(hub.SnapshotHistory()).Message?.GigantifiedEmoteId);
    }

    [Fact]
    public void AMarkerForALineThatIsGoneChangesNothing()
    {
        ChatHub hub = Hub("kanalen");
        hub.PublishMessage(Message("a", "hej"));
        long before = hub.HistoryVersion;

        hub.PublishMessageUpdate(Message("borta", "hej") with { GigantifiedEmoteId = "25" });

        Assert.Equal(before, hub.HistoryVersion);
    }

    /// <summary>
    /// What the dock's earlier-sitting button does: this morning's lines go, tonight's stay. The
    /// cutoff is the first line of the current sitting, so that line itself has to survive.
    /// </summary>
    [Fact]
    public void HidingTheEarlierSittingKeepsTheCurrentOne()
    {
        ChatHub hub = Hub("kanalen");
        DateTimeOffset evening = Now;
        hub.ReplaceHistory([
            ChatTimelineItem.Of(MessageAt("morgon-1", evening.AddHours(-9))),
            ChatTimelineItem.Of(MessageAt("morgon-2", evening.AddHours(-8))),
            ChatTimelineItem.Of(MessageAt("kvall-1", evening)),
        ]);

        Assert.Equal(2, hub.TrimHistoryBefore(evening));

        Assert.Equal(["kvall-1"], hub.SnapshotHistory().Select(item => item.Message?.Id));
    }

    // Hidden has to stay hidden across a restart, and in a quiet chat nothing else will bump the
    // version for us – so without this the lines would be back the next time the app starts.
    [Fact]
    public void HidingAnEarlierSittingIsAChangeWorthSaving()
    {
        ChatHub hub = Hub("kanalen");
        hub.ReplaceHistory([
            ChatTimelineItem.Of(MessageAt("morgon", Now.AddHours(-9))),
            ChatTimelineItem.Of(MessageAt("kvall", Now)),
        ]);
        long before = hub.HistoryVersion;
        int trimmed = 0;
        hub.HistoryTrimmed += () => trimmed++;

        hub.TrimHistoryBefore(Now);

        Assert.NotEqual(before, hub.HistoryVersion);
        // The window listens for this to redraw the overlay and write the file at once.
        Assert.Equal(1, trimmed);
    }

    // Nothing to hide must stay nothing to hide: a version bump would rewrite the file, and the
    // announcement would send the overlay through a redraw for no reason at all.
    [Fact]
    public void HidingNothingChangesNothing()
    {
        ChatHub hub = Hub("kanalen");
        hub.ReplaceHistory([ChatTimelineItem.Of(MessageAt("kvall", Now))]);
        long before = hub.HistoryVersion;
        int trimmed = 0;
        hub.HistoryTrimmed += () => trimmed++;

        Assert.Equal(0, hub.TrimHistoryBefore(Now.AddHours(-9)));

        Assert.Equal(before, hub.HistoryVersion);
        Assert.Equal(0, trimmed);
    }

    // The samples are a preview of the reading settings, all made in the same moment. Trimming them
    // would empty the column and leave the dock looking broken before anything is even connected.
    [Fact]
    public void TheSampleLinesAreNeverTrimmed()
    {
        ChatHub hub = Hub("kanalen");
        hub.ShowSamples();

        Assert.Equal(0, hub.TrimHistoryBefore(DateTimeOffset.Now.AddHours(1)));
    }
}

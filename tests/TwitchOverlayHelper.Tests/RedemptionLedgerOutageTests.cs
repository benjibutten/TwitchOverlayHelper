using System.Net;
using AwesomeAssertions;
using TwitchOverlayHelper.Pets;
using TwitchOverlayHelper.Twitch;

namespace TwitchOverlayHelper.Tests;

/// <summary>
/// Channel points across an outage. Two promises: what was delivered is never paid back, and what
/// was refused is paid back exactly once.
/// </summary>
public sealed class RedemptionLedgerOutageTests : IDisposable
{
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    // The timer interval is an hour, so every round is one the test drives itself, and the pause
    // between tries is short enough to be over by the next round.
    private static readonly RedemptionLedgerTimings Timings = new(
        AckGrace: TimeSpan.FromMilliseconds(60),
        OverlayGrace: TimeSpan.FromMilliseconds(60),
        Interval: TimeSpan.FromHours(1),
        ReceiptWindow: TimeSpan.FromSeconds(5))
    {
        LongestRetryPause = TimeSpan.FromMilliseconds(1)
    };

    private readonly FakeRedemptionGateway _gateway = new();
    private readonly PetRegistry _registry = new();
    private readonly List<RedemptionNotice> _notices = [];
    private readonly List<string> _settled = [];
    private readonly RedemptionLedger _sut;

    public RedemptionLedgerOutageTests()
    {
        _sut = new RedemptionLedger(_gateway, _registry, _ => { }, Timings);
        _sut.Answered += _notices.Add;
        _sut.Settled += _settled.Add;
    }

    public void Dispose() => _sut.Dispose();

    [Fact]
    public async Task AnswerNow_ShouldRefundExactlyOnce_WhenTwitchComesBackAfterALongOutage()
    {
        TwitchIsDown();
        await _sut.RefundNow("r1", "reward-1", "Kajsa", 500, "det var fullt på gräsmattan");
        await RunRounds(12);

        TwitchIsBack();
        await RunRounds(3);

        _gateway.Refunded.Should().Equal("r1");
        _notices.Should().ContainSingle().Which.Refunded.Should().BeTrue();
        _sut.PendingCount.Should().Be(0);
    }

    [Fact]
    public async Task TickAsync_ShouldBookThePetAsDelivered_WhenItsTimeRanOutDuringALongOutage()
    {
        TwitchIsDown();
        TrackDeliveredPet("r1");
        await RunRounds(12);

        TwitchIsBack();
        await RunRounds(3);

        _gateway.Fulfilled.Should().Equal("r1");
        _gateway.Refunded.Should().BeEmpty();
    }

    [Fact]
    public async Task SweepAsync_ShouldNotRefundADeliveredPet_WhenItsAnswerIsStillWaiting()
    {
        TwitchIsDown();
        TrackDeliveredPet("r1");
        await RunRounds(12);

        // The reconnect: the queue still lists the redemption, since Twitch was never told.
        TwitchIsBack();
        Queue("r1");
        await _sut.SweepAsync(["reward-1"], DateTimeOffset.UtcNow);
        await RunRounds(1);

        _gateway.Answers.Should().ContainSingle().Which.Status.Should().Be(RedemptionStatus.Fulfilled);
    }

    [Fact]
    public async Task SweepAsync_ShouldNotTouchARedemption_WhenItHasJustBeenAnswered()
    {
        TrackDeliveredPet("r1");
        await RunRounds(1);

        // Twitch's list can lag behind an answer it has already taken.
        Queue("r1");
        await _sut.SweepAsync(["reward-1"], DateTimeOffset.UtcNow);

        _gateway.Answers.Should().ContainSingle().Which.Status.Should().Be(RedemptionStatus.Fulfilled);
    }

    [Fact]
    public async Task SweepAsync_ShouldNotRefundADeliveredPet_WhenTwitchRefusedItsAnswer()
    {
        _gateway.FailNext = () => new TwitchNotPermittedException("Twitch nekade åtgärden – logga in igen.");
        TrackDeliveredPet("r1");
        await RunRounds(1);

        TwitchIsBack();
        Queue("r1");
        await _sut.SweepAsync(["reward-1"], DateTimeOffset.UtcNow);

        _gateway.Refunded.Should().BeEmpty();
    }

    [Fact]
    public async Task SweepAsync_ShouldRefundOnce_WhenTwitchFirstRefusedTheRefund()
    {
        _gateway.FailNext = () => new TwitchNotPermittedException("Twitch nekade åtgärden – logga in igen.");
        await _sut.RefundNow("r1", "reward-1", "Kajsa", 500, "det var fullt på gräsmattan");

        TwitchIsBack();
        Queue("r1");
        await _sut.SweepAsync(["reward-1"], DateTimeOffset.UtcNow);
        await RunRounds(2);

        _gateway.Refunded.Should().Equal("r1");
    }

    [Fact]
    public async Task SweepAsync_ShouldReportItselfUnfinishedAndStillRefundOnce_WhenTheRefundFails()
    {
        Queue("r1");
        TwitchIsDown();

        bool complete = await _sut.SweepAsync(["reward-1"], DateTimeOffset.UtcNow);
        TwitchIsBack();
        await RunRounds(3);

        complete.Should().BeFalse();
        _gateway.Refunded.Should().Equal("r1");
    }

    [Theory]
    [InlineData(RedemptionStatus.Canceled)]
    [InlineData(RedemptionStatus.Fulfilled)]
    public async Task TickAsync_ShouldStopAskingWithoutAnnouncingAnything_WhenTwitchHasAlreadySettledIt(RedemptionStatus verdict)
    {
        TwitchIsDown();
        await _sut.AnswerNow("r1", "reward-1", "Kajsa", 500, verdict, "det var fullt på gräsmattan");
        TwitchAnswers(HttpStatusCode.NotFound);
        await RunRounds(5);

        Calls.Should().Be(1);
        _sut.PendingCount.Should().Be(0);
        _settled.Should().Equal("r1");
        _notices.Should().BeEmpty("nobody knows which way it was settled");
    }

    [Fact]
    public async Task SweepAsync_ShouldNotRefundADeliveredPet_WhenTwitchHadAlreadySettledIt()
    {
        TwitchAnswers(HttpStatusCode.NotFound);
        TrackDeliveredPet("r1");
        await RunRounds(1);

        TwitchIsBack();
        Queue("r1");
        await _sut.SweepAsync(["reward-1"], DateTimeOffset.UtcNow);

        _gateway.Answers.Should().BeEmpty();
    }

    [Fact]
    public async Task SweepAsync_ShouldRefundOnce_WhenTwitchDidNotFindItButStillListsIt()
    {
        TwitchAnswers(HttpStatusCode.NotFound);
        await _sut.RefundNow("r1", "reward-1", "Kajsa", 500, "det var fullt på gräsmattan");

        TwitchIsBack();
        Queue("r1");
        await _sut.SweepAsync(["reward-1"], DateTimeOffset.UtcNow);
        await RunRounds(2);

        _gateway.Refunded.Should().Equal("r1");
    }

    [Fact]
    public async Task TickAsync_ShouldStopAskingAndLeaveItUnsettled_WhenTwitchCannotReadTheRequest()
    {
        TwitchAnswers(HttpStatusCode.BadRequest);
        await _sut.RefundNow("r1", "reward-1", "Kajsa", 500, "det var fullt på gräsmattan");
        await RunRounds(5);

        Calls.Should().Be(1);
        _sut.PendingCount.Should().Be(0);
        _settled.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task TickAsync_ShouldKeepAsking_WhenTwitchIsBusy(HttpStatusCode status)
    {
        TwitchAnswers(status);
        await _sut.RefundNow("r1", "reward-1", "Kajsa", 500, "det var fullt på gräsmattan");
        await RunRounds(8);

        TwitchIsBack();
        await RunRounds(1);

        _gateway.Refunded.Should().Equal("r1");
        _settled.Should().Equal("r1");
    }

    [Fact]
    public async Task RefundAll_ShouldLeaveADecidedVerdictAlone_WhenTwitchHasNotTakenItYet()
    {
        TwitchIsDown();
        await _sut.AnswerNow("spin", "reward-2", "Kajsa", 5000, RedemptionStatus.Fulfilled, "vinsten är bokförd", "spin");
        TrackPet("pet", "viewer-8", FiveMinutes);
        TwitchIsBack();

        _sut.RefundAll("pets stängdes av");
        await RunRounds(1);

        _gateway.Fulfilled.Should().Equal("spin");
        _gateway.Refunded.Should().Equal("pet");
    }

    [Fact]
    public async Task PetEvicted_ShouldOnlyRefundThePetOnTheLawn_WhenAnEarlierOneWasDelivered()
    {
        TwitchIsDown();
        TrackDeliveredPet("first");
        await RunRounds(1);
        TrackPet("second", "viewer-7", FiveMinutes);
        TwitchIsBack();

        _sut.PetEvicted("viewer-7");
        await RunRounds(1);

        _gateway.Fulfilled.Should().Equal("first");
        _gateway.Refunded.Should().Equal("second");
    }

    [Fact]
    public async Task TickAsync_ShouldLeaveANewPetStanding_WhenTheRefundOfTheOldOneFinallyGoesThrough()
    {
        TwitchIsDown();
        TrackPet("first", "viewer-7", FiveMinutes);
        await Task.Delay(80);
        await _sut.TickAsync();

        _registry.Spawn("viewer-7", "Kajsa", null, "robo", FiveMinutes, maxPets: 6);
        TwitchIsBack();
        await RunRounds(3);

        _gateway.Refunded.Should().Equal("first");
        _registry.Snapshot().Should().ContainSingle();
    }

    [Fact]
    public void HandleExternalUpdate_ShouldKeepThePet_WhenAnotherRedemptionIsRidingOnIt()
    {
        TrackPet("first", "viewer-7", FiveMinutes);
        TrackPet("second", "viewer-7", FiveMinutes);

        _sut.HandleExternalUpdate("second", "CANCELED");

        _registry.Snapshot().Should().ContainSingle();
        _sut.PendingCount.Should().Be(1);
    }

    [Fact]
    public async Task HandleExternalUpdate_ShouldSettleTheAnswer_WhenTwitchTookItButTheReplyWasLost()
    {
        TwitchIsDown();
        await _sut.RefundNow("r1", "reward-1", "Kajsa", 500, "det var fullt på gräsmattan");

        _sut.HandleExternalUpdate("r1", "CANCELED");
        TwitchIsBack();
        await RunRounds(3);

        _gateway.Answers.Should().BeEmpty();
        _notices.Should().ContainSingle().Which.Reason.Should().Be("det var fullt på gräsmattan");
    }

    [Fact]
    public async Task HandleExternalUpdate_ShouldAnnounceTheRefundOnce_WhenTheEventOvertakesTheReply()
    {
        var reply = new TaskCompletionSource();
        _gateway.Reply = () => reply.Task;
        Task answer = _sut.RefundNow("r1", "reward-1", "Kajsa", 500, "det var fullt på gräsmattan");

        _sut.HandleExternalUpdate("r1", "CANCELED");
        reply.SetResult();
        await answer;

        _notices.Should().ContainSingle().Which.Reason.Should().Be("det var fullt på gräsmattan");
    }

    [Fact]
    public async Task AnswerNow_ShouldAskTwitchOnce_WhenTheSameRedemptionIsHandedInWhileACallIsUnderWay()
    {
        var reply = new TaskCompletionSource();
        _gateway.Reply = () => reply.Task;

        Task first = _sut.AnswerNow("r1", "reward-1", "Kajsa", 500, RedemptionStatus.Fulfilled, "vinsten är bokförd", "spin");
        Task second = _sut.AnswerNow("r1", "reward-1", "Kajsa", 500, RedemptionStatus.Fulfilled, "vinsten är bokförd", "spin");
        reply.SetResult();
        await Task.WhenAll(first, second);

        _gateway.Answers.Should().ContainSingle();
        _notices.Should().ContainSingle();
    }

    [Fact]
    public async Task TickAsync_ShouldRefundAPetNobodyDrew_WhenAnEarlierCallIsStillHanging()
    {
        var reply = new TaskCompletionSource();
        _gateway.Reply = () => reply.Task;
        TrackDeliveredPet("slow");
        Task hanging = _sut.TickAsync();

        TrackPet("undrawn", "viewer-8", FiveMinutes);
        await Task.Delay(80);
        await _sut.TickAsync();

        _registry.Snapshot().Should().BeEmpty("the pet is judged without waiting for the call that hangs");
        reply.SetResult();
        await hanging;
        await RunRounds(1);

        _gateway.Fulfilled.Should().Equal("slow");
        _gateway.Refunded.Should().Equal("undrawn");
    }

    /// <summary>How many answers have been sent since <see cref="TwitchAnswers"/>.</summary>
    private int Calls { get; set; }

    private void TwitchAnswers(HttpStatusCode status) => _gateway.FailNext = () =>
    {
        Calls++;
        return new TwitchApiException("Twitch svarade med ett fel.", status);
    };

    private void TwitchIsDown() => _gateway.FailNext = () => new HttpRequestException("Twitch svarar inte.");

    private void TwitchIsBack() => _gateway.FailNext = null;

    private async Task RunRounds(int count)
    {
        for (int round = 0; round < count; round++)
        {
            await Task.Delay(5);
            await _sut.TickAsync();
        }
    }

    private void Queue(string redemptionId) =>
        _gateway.Queue.Add(new QueuedRedemption(redemptionId, "reward-1", "Kajsa", 500, DateTimeOffset.UtcNow.AddMinutes(-5)));

    private void TrackPet(string redemptionId, string petId, TimeSpan lifetime)
    {
        _registry.Spawn(petId, "Kajsa", null, "robo", lifetime, maxPets: 6);
        _sut.Track(redemptionId, "reward-1", petId, "Kajsa", 500, DateTimeOffset.UtcNow + lifetime);
    }

    /// <summary>A pet that was drawn and has lived its full time.</summary>
    private void TrackDeliveredPet(string redemptionId)
    {
        TrackPet(redemptionId, "viewer-7", TimeSpan.Zero);
        _sut.MarkShown("viewer-7");
    }
}

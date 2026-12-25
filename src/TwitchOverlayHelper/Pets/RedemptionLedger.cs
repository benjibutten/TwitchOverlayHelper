using System.Net;
using TwitchOverlayHelper.Diagnostics;
using TwitchOverlayHelper.Twitch;

namespace TwitchOverlayHelper.Pets;

/// <summary>
/// The two Twitch calls the ledger makes. The gateway supplies the broadcaster: there is only ever
/// one channel whose rewards this app owns.
/// </summary>
public interface IRedemptionGateway
{
    /// <summary>Fulfils or cancels one redemption; cancelling is what hands the points back.</summary>
    Task AnswerAsync(string rewardId, string redemptionId, RedemptionStatus status, CancellationToken token);

    /// <summary>What is still sitting in one reward's queue.</summary>
    Task<IReadOnlyList<QueuedRedemption>> GetUnfulfilledAsync(string rewardId, CancellationToken token);
}

/// <summary>
/// A verdict Twitch has taken, worded for the streamer.
/// <paramref name="Subject"/> is what the redemption bought: "pet", "tts" or "spin".
/// </summary>
public sealed record RedemptionNotice(bool Refunded, string ViewerName, int Cost, string Reason, string Subject = "pet");

/// <summary>
/// How long the ledger waits before it calls something undelivered.
/// </summary>
/// <param name="AckGrace">
/// How long a spawned pet has to be reported drawn before the redemption is paid back. Has to
/// cover a slow first paint and a spritesheet fetch.
/// </param>
/// <param name="OverlayGrace">
/// How long every pet overlay may be gone before the pets on screen are declared unseen. A reload
/// in OBS or a scene change drops the socket for a second or two.
/// </param>
/// <param name="ReceiptWindow">
/// How stale a receipt may be and still vouch for an entry booked just after it. Short, because
/// pet ids are viewer ids and come round again: a receipt from the viewer's last redemption must
/// not answer for this one.
/// </param>
public sealed record RedemptionLedgerTimings(TimeSpan AckGrace, TimeSpan OverlayGrace, TimeSpan Interval, TimeSpan ReceiptWindow)
{
    public static readonly RedemptionLedgerTimings Default =
        new(TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

    /// <summary>
    /// The longest an answer Twitch has not taken waits before it is sent again. The pauses start
    /// short and double up to this.
    /// </summary>
    public TimeSpan LongestRetryPause { get; init; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Keeps a redemption open until the pet it bought has actually been delivered, and pays it back
/// when it has not.
///
/// <para>Twitch only refunds a redemption that is still unfulfilled, and a spawn only means the
/// server sent a frame – true even when the OBS browser source never came up. So the verdict waits
/// until the pet has lived out its time, and every way it can fail to be seen before then is a
/// refund.</para>
///
/// <para>A verdict is decided once and stays pending until Twitch has taken it or says it never
/// will, however long that is: dropping one would leave a viewer without points, or let the next
/// sweep pay back a pet that was delivered.</para>
///
/// <para>Only rewards this app created ever get here: Twitch answers 403 for a reward made in the
/// dashboard, whatever the token carries.</para>
/// </summary>
public sealed class RedemptionLedger : IDisposable
{
    private sealed class Entry(string redemptionId, string rewardId, string petId, string viewerName, int cost, DateTimeOffset expiresAt)
    {
        public string RedemptionId { get; } = redemptionId;
        public string RewardId { get; } = rewardId;
        public string PetId { get; } = petId;
        public string ViewerName { get; } = viewerName;
        public int Cost { get; } = cost;
        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        public DateTimeOffset SpawnedAt { get; } = DateTimeOffset.UtcNow;
        public bool Shown { get; set; }

        /// <summary>
        /// The verdict, or null while the pet is still being watched. Once set it is final: an entry
        /// judged twice could turn a refund that failed to send into a fulfilment.
        /// </summary>
        public RedemptionStatus? Verdict { get; private set; }

        public string Reason { get; private set; } = string.Empty;

        /// <summary>A call to Twitch about this entry is under way.</summary>
        public bool Answering { get; set; }

        /// <summary>Twitch has settled the redemption, and the notice about it has been raised.</summary>
        public bool Closed { get; set; }

        public int FailedAttempts { get; set; }

        public DateTimeOffset RetryAt { get; set; }

        public void Decide(RedemptionStatus verdict, string reason) => (Verdict, Reason) = (verdict, reason);

        /// <summary>What this redemption bought; see <see cref="RedemptionNotice"/>.</summary>
        public string Subject { get; init; } = "pet";
    }

    private readonly IRedemptionGateway _gateway;
    private readonly PetRegistry _registry;
    private readonly Action<string> _despawn;
    private readonly RedemptionLedgerTimings _timings;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _pending = new(StringComparer.Ordinal);
    private readonly Timer _timer;

    // Every redemption the app is done with since the channel was joined. Twitch's queue can still
    // list one that has just been answered, and the sweep must not take it for a leftover.
    private readonly HashSet<string> _settled = new(StringComparer.Ordinal);

    // Pet ids an overlay has reported drawing, and when. The spawn frame goes out before Track is
    // called, so an overlay on the same machine can send its receipt before the entry exists.
    private readonly Dictionary<string, DateTimeOffset> _recentlyShown = new(StringComparer.Ordinal);

    // When every pet overlay went away, or null while at least one is connected.
    private DateTimeOffset? _overlayGoneSince;
    private int _ticking;
    private bool _disposed;

    public RedemptionLedger(IRedemptionGateway gateway, PetRegistry registry, Action<string> despawn, RedemptionLedgerTimings? timings = null)
    {
        _gateway = gateway;
        _registry = registry;
        _despawn = despawn;
        _timings = timings ?? RedemptionLedgerTimings.Default;
        _timer = new Timer(_ => _ = TickAsync(), null, _timings.Interval, _timings.Interval);
    }

    /// <summary>
    /// Raised with the id of a redemption Twitch has nothing left to be told about, whoever settled
    /// it and which way. Comes before <see cref="Answered"/>.
    /// </summary>
    public event Action<string>? Settled;

    /// <summary>Raised after Twitch has taken a verdict.</summary>
    public event Action<RedemptionNotice>? Answered;

    /// <summary>
    /// Tells <see cref="SweepAsync"/> that another part of the app holds a redemption (by id) and
    /// settles it itself, so the sweep leaves it alone. A reconnect mid-stream sweeps again with a
    /// fresh cutoff, which would otherwise refund a reading still waiting for the streamer's yes.
    /// </summary>
    public Func<string, bool>? ClaimedElsewhere { get; set; }

    /// <summary>How many redemptions are still waiting on a verdict, or on Twitch to take it.</summary>
    public int PendingCount
    {
        get { lock (_gate) return _pending.Count; }
    }

    /// <summary>
    /// Starts tracking the redemption behind a pet on the lawn; it stays open until the pet has
    /// lived its time. Re-redeeming extends the same pet, and each redemption keeps its own expiry.
    /// </summary>
    public void Track(string redemptionId, string rewardId, string petId, string viewerName, int cost, DateTimeOffset expiresAt)
    {
        if (redemptionId.Length == 0 || rewardId.Length == 0) return;
        var entry = new Entry(redemptionId, rewardId, petId, viewerName, cost, expiresAt);
        lock (_gate)
        {
            // The overlay's receipt for this pet may already have arrived.
            if (_recentlyShown.TryGetValue(petId, out DateTimeOffset shownAt)
                && DateTimeOffset.UtcNow - shownAt < _timings.ReceiptWindow)
            {
                entry.Shown = true;
            }
            _pending[redemptionId] = entry;
        }
    }

    /// <summary>
    /// Pays back a redemption that never became a pet at all – pets switched off, the lawn full, no
    /// overlay to draw on. Kept until Twitch has taken it, like <see cref="AnswerNow"/>.
    /// </summary>
    public Task RefundNow(string redemptionId, string rewardId, string viewerName, int cost, string reason) =>
        AnswerNow(redemptionId, rewardId, viewerName, cost, RedemptionStatus.Canceled, reason);

    /// <summary>
    /// Answers one redemption whose verdict is already decided. A failed call is repeated on the
    /// timer until Twitch takes it, so an outage does not leave the viewer with neither the thing
    /// nor the points. Handing in the same redemption again while it waits only tries once more:
    /// the first verdict stands.
    /// </summary>
    public Task AnswerNow(
        string redemptionId, string rewardId, string viewerName, int cost, RedemptionStatus status, string reason,
        string subject = "pet") =>
        AnswerDecidedAsync(redemptionId, rewardId, viewerName, cost, status, reason, subject);

    private Task<bool> AnswerDecidedAsync(
        string redemptionId, string rewardId, string viewerName, int cost, RedemptionStatus status, string reason,
        string subject = "pet")
    {
        // Twitch cannot be asked about these, so they would wait here for ever.
        if (redemptionId.Length == 0 || rewardId.Length == 0) return Task.FromResult(false);

        Entry? entry;
        lock (_gate)
        {
            if (!_pending.TryGetValue(redemptionId, out entry))
            {
                entry = new Entry(redemptionId, rewardId, string.Empty, viewerName, cost, DateTimeOffset.UtcNow) { Subject = subject };
                _pending[redemptionId] = entry;
            }
            if (entry.Verdict is null) entry.Decide(status, reason);
        }
        return AnswerAsync(entry);
    }

    /// <summary>
    /// A pet was pushed off a full lawn before its time. Any redemption still riding on it is paid
    /// back rather than left to be booked as delivered.
    ///
    /// <para>A refundable reward never evicts, but its pet can still be evicted by one that does:
    /// a non-refundable redemption, the test button or a spin win.</para>
    /// </summary>
    public void PetEvicted(string petId)
    {
        if (petId.Length == 0) return;
        foreach (Entry entry in RefuseUndecided(entry => SamePet(entry, petId), "peten fick gå hem i förtid"))
            _ = AnswerAsync(entry);
    }

    /// <summary>
    /// Pays back every pet still being watched, for when the whole lawn stops being visible – such
    /// as pets being switched off in the app, which hides the lawn while the pets go on living. A
    /// verdict already decided stands.
    /// </summary>
    public void RefundAll(string reason)
    {
        foreach (Entry entry in RefuseUndecided(_ => true, reason))
        {
            SendHome(entry);
            _ = AnswerAsync(entry);
        }
    }

    private Entry[] RefuseUndecided(Func<Entry, bool> which, string reason)
    {
        lock (_gate)
        {
            Entry[] refused = _pending.Values.Where(entry => entry.Verdict is null && which(entry)).ToArray();
            foreach (Entry entry in refused) entry.Decide(RedemptionStatus.Canceled, reason);
            return refused;
        }
    }

    /// <summary>
    /// The overlay reports it has drawn a pet. Marks every redemption riding on that pet as shown,
    /// and remembers the receipt for an entry that is tracked just after it.
    /// </summary>
    public void MarkShown(string petId)
    {
        if (petId.Length == 0) return;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            foreach (Entry entry in _pending.Values)
                if (SamePet(entry, petId)) entry.Shown = true;

            _recentlyShown[petId] = now;
            // The overlay reports every pet it draws, reconnects included, so receipts past the
            // window are pruned to keep this from growing for as long as the app runs.
            if (_recentlyShown.Count > 64)
            {
                foreach ((string id, DateTimeOffset at) in _recentlyShown.ToArray())
                    if (now - at >= _timings.ReceiptWindow) _recentlyShown.Remove(id);
            }
        }
    }

    /// <summary>
    /// How many pet overlays are connected. Zero starts the clock: once the overlay grace is out,
    /// the pets on the lawn are paid back.
    /// </summary>
    public void OverlayCountChanged(int count)
    {
        lock (_gate) _overlayGoneSince = count > 0 ? null : _overlayGoneSince ?? DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Twitch says a redemption changed status: the streamer worked the queue in the dashboard, or
    /// one of our own answers is coming back. Either way it is settled and the entry is dropped; on
    /// a refund somebody else made, its pet is taken off the lawn.
    /// </summary>
    public void HandleExternalUpdate(string redemptionId, string status)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_pending.TryGetValue(redemptionId, out entry)) return;
        }
        if (!Close(entry)) return;

        bool refunded = status.Equals("CANCELED", StringComparison.OrdinalIgnoreCase);
        // The event can overtake the reply to our own call, or arrive when that reply was lost.
        if (entry.Verdict == (refunded ? RedemptionStatus.Canceled : RedemptionStatus.Fulfilled))
        {
            Announce(entry);
            return;
        }
        if (!refunded) return;

        // A decided entry has no pet left to take down: it lived its time, and the viewer may have
        // bought a new one since.
        if (entry.Verdict is null) SendHome(entry);
        AppLog.Info($"Pets: {entry.ViewerName} fick tillbaka {entry.Cost} poäng via Twitchs egen kö.");
        Answered?.Invoke(new RedemptionNotice(true, entry.ViewerName, entry.Cost, "återbetalad i Twitch", entry.Subject));
    }

    /// <summary>
    /// Refunds everything redeemed on these rewards while nobody was listening. The pets live in
    /// memory only, so anything still unfulfilled from before the app subscribed (an exit, a crash,
    /// a spell in another channel) belongs to a pet that no longer exists.
    /// </summary>
    /// <param name="listeningSince">
    /// When EventSub confirmed it is delivering redemptions. Anything younger arrives through the
    /// normal path and is left alone.
    /// </param>
    /// <returns>
    /// True when every reward's queue was read and every leftover in it answered. False means the
    /// sweep should be run again; the answers that failed are repeated on the timer meanwhile.
    /// </returns>
    public async Task<bool> SweepAsync(IReadOnlyList<string> rewardIds, DateTimeOffset listeningSince, CancellationToken token = default)
    {
        bool complete = true;
        foreach (string rewardId in rewardIds)
        {
            IReadOnlyList<QueuedRedemption> queued;
            try
            {
                queued = await _gateway.GetUnfulfilledAsync(rewardId, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // A reward we do not own, Twitch failing, or a token being refreshed. Only the first
                // is permanent and they cannot be told apart here, so the sweep reports unfinished.
                AppLog.Warn($"Pets: kunde inte läsa kön för belöning {rewardId}: {ex.Message}");
                complete = false;
                continue;
            }

            foreach (QueuedRedemption redemption in queued)
            {
                if (redemption.RedeemedAt >= listeningSince) continue;
                // Already ours: its pet is on the lawn, or its answer is on the way or just taken.
                // The cutoff alone cannot rule this out: EventSub can deliver a redemption made a
                // moment before subscribing finished.
                lock (_gate)
                {
                    if (_pending.ContainsKey(redemption.Id) || _settled.Contains(redemption.Id)) continue;
                }
                if (ClaimedElsewhere?.Invoke(redemption.Id) == true) continue;
                if (!await AnswerDecidedAsync(redemption.Id, rewardId, redemption.UserName, redemption.Cost,
                        RedemptionStatus.Canceled, "appen var inte igång").ConfigureAwait(false))
                    complete = false;
            }
        }
        return complete;
    }

    /// <summary>
    /// Lets everything still waiting go without answering Twitch – the app is closing, or has left
    /// the channel. The redemptions stay in Twitch's queue, where the streamer can work them by hand.
    /// </summary>
    public void Reset()
    {
        lock (_gate)
        {
            _pending.Clear();
            _settled.Clear();
            _recentlyShown.Clear();
            _overlayGoneSince = null;
        }
    }

    /// <summary>
    /// One round: judges the pets being watched and sends the answers that are due. A call that
    /// overlaps a round still sending only judges.
    /// </summary>
    internal async Task TickAsync()
    {
        try
        {
            // Judged also while a slow round of calls is still going: a pet nobody drew would
            // otherwise reach the end of its time unjudged and be booked as delivered.
            Judge(DateTimeOffset.UtcNow);

            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            try
            {
                foreach (Entry entry in DueForAnswer(DateTimeOffset.UtcNow))
                    await AnswerAsync(entry).ConfigureAwait(false);
            }
            finally { Interlocked.Exchange(ref _ticking, 0); }
        }
        catch (Exception ex)
        {
            // A timer callback that throws takes the process with it.
            AppLog.Error("Pets: fel i återbetalningsrundan", ex);
        }
    }

    private void Judge(DateTimeOffset now)
    {
        List<Entry> refused = [];
        lock (_gate)
        {
            bool overlayLost = _overlayGoneSince is { } since && now - since > _timings.OverlayGrace;
            foreach (Entry entry in _pending.Values)
            {
                if (entry.Verdict is not null) continue;
                if (now >= entry.ExpiresAt)
                {
                    entry.Decide(RedemptionStatus.Fulfilled, "peten levde klart");
                    continue;
                }

                if (overlayLost) entry.Decide(RedemptionStatus.Canceled, "pet-overlayen försvann");
                // The frame went out and no overlay reported drawing it: a browser source that is
                // connected but never came up properly.
                else if (!entry.Shown && now - entry.SpawnedAt > _timings.AckGrace)
                    entry.Decide(RedemptionStatus.Canceled, "overlayen ritade aldrig peten");
                else continue;
                refused.Add(entry);
            }
        }
        foreach (Entry entry in refused) SendHome(entry);
    }

    private Entry[] DueForAnswer(DateTimeOffset now)
    {
        lock (_gate)
            return _pending.Values.Where(entry => entry.Verdict is not null && !entry.Answering && now >= entry.RetryAt).ToArray();
    }

    /// <summary>
    /// Tells Twitch the verdict on an entry. Returns whether the redemption is settled; when Twitch
    /// could not answer, the entry stays pending and the timer sends it again.
    /// </summary>
    private async Task<bool> AnswerAsync(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Answering) return false;
            entry.Answering = true;
        }

        try
        {
            await _gateway.AnswerAsync(entry.RewardId, entry.RedemptionId, entry.Verdict!.Value, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TwitchApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // Twitch finds only unfulfilled redemptions, so this one is settled: by a call of ours
            // whose reply was lost, or by somebody working Twitch's own queue. Nothing is announced,
            // because the answer does not say which way it went.
            LetGo(entry);
            AppLog.Info($"Inlösen: {entry.ViewerName}s inlösen {entry.RedemptionId} var redan avgjord i Twitch.");
            Settled?.Invoke(entry.RedemptionId);
            return true;
        }
        catch (TwitchApiException ex) when (ex is TwitchNotPermittedException || ex.Status == HttpStatusCode.BadRequest)
        {
            // Not ours to answer – the reward was made in the dashboard, the client id has changed –
            // or a request Twitch cannot read. The same call would get the same reply every time.
            LetGo(entry);
            AppLog.Warn($"Pets: Twitch nekade svaret på inlösen {entry.RedemptionId}: {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            // Deliberately a catch-all: a logout mid-round throws TwitchAuthException from a layer
            // below, and an entry left marked as being answered would never be sent again.
            lock (_gate)
            {
                entry.Answering = false;
                entry.FailedAttempts++;
                // 0, 1, 3, 7 … seconds: a hiccup is over by the next round, an outage is not.
                double pause = Math.Min(_timings.LongestRetryPause.TotalSeconds, Math.ScaleB(1, entry.FailedAttempts - 1) - 1);
                entry.RetryAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(pause);
            }
            // Logged once per answer, or an outage fills the log with the same line.
            if (entry.FailedAttempts == 1)
                AppLog.Warn($"Pets: kunde inte svara på inlösen {entry.RedemptionId}, försöker igen tills Twitch tar emot svaret: {ex.Message}");
            return false;
        }

        if (Close(entry)) Announce(entry);
        return true;
    }

    /// <summary>Takes a settled entry off the books. False when that has already been done.</summary>
    private bool Close(Entry entry)
    {
        lock (_gate)
        {
            if (entry.Closed) return false;
            entry.Closed = true;
            _pending.Remove(entry.RedemptionId);
            _settled.Add(entry.RedemptionId);
        }
        Settled?.Invoke(entry.RedemptionId);
        return true;
    }

    /// <summary>Takes an entry off the books without Twitch having taken its verdict.</summary>
    private void LetGo(Entry entry)
    {
        lock (_gate)
        {
            _pending.Remove(entry.RedemptionId);
            // What was delivered is kept out of the sweep's reach. A refund is not: if Twitch's queue
            // still lists it, the viewer has not got the points, and the sweep is what pays them.
            if (entry.Verdict == RedemptionStatus.Fulfilled) _settled.Add(entry.RedemptionId);
        }
    }

    private void Announce(Entry entry)
    {
        bool refund = entry.Verdict == RedemptionStatus.Canceled;
        AppLog.Info(refund
            ? $"Inlösen: {entry.ViewerName} fick tillbaka {entry.Cost} poäng – {entry.Reason}."
            : $"Inlösen: {entry.ViewerName}s köp markerat som klart – {entry.Reason}.");
        Answered?.Invoke(new RedemptionNotice(refund, entry.ViewerName, entry.Cost, entry.Reason, entry.Subject));
    }

    /// <summary>
    /// Takes a refunded pet off the lawn, unless another redemption by the same viewer is still
    /// riding on it.
    /// </summary>
    private void SendHome(Entry refunded)
    {
        if (refunded.PetId.Length == 0) return;
        lock (_gate)
        {
            if (_pending.Values.Any(entry => entry.Verdict is null && SamePet(entry, refunded.PetId))) return;
        }
        if (_registry.Remove(refunded.PetId)) _despawn(refunded.PetId);
    }

    private static bool SamePet(Entry entry, string petId) => string.Equals(entry.PetId, petId, StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
    }
}

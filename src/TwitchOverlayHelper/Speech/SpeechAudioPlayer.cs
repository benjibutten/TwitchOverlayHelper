using System.IO;
using System.Windows.Media;
using System.Windows.Threading;
using TwitchOverlayHelper.Diagnostics;

namespace TwitchOverlayHelper.Speech;

/// <summary>
/// Everything the app says out loud, on the machine running it. Played here rather than in the
/// dock's browser because a dock inside OBS is often muted or on another audio device than the one
/// the streamer is listening to.
///
/// <para>Names and paid readings each have their own <see cref="MediaPlayer"/>, so a click on a
/// speaker button cannot cut a reading off mid-word; the two may overlap.</para>
/// </summary>
public sealed class SpeechAudioPlayer(Dispatcher dispatcher, TimeSpan? playbackLimit = null)
{
    /// <summary>
    /// The longest a message is waited for, so a player that never reports back cannot hold the queue
    /// forever. The same limit as the OBS route.
    /// </summary>
    private readonly TimeSpan _playbackLimit = playbackLimit ?? TimeSpan.FromMinutes(5);

    private MediaPlayer? _namePlayer;
    private MediaPlayer? _messagePlayer;

    /// <summary>
    /// Starts a name clip and completes once playback has been asked for, not when it ends. A clip
    /// Windows turns out not to be able to play only leaves a line in the log.
    /// </summary>
    public Task PlayAsync(string filePath, double volume) =>
        dispatcher.InvokeAsync(() =>
        {
            if (_namePlayer is null)
            {
                _namePlayer = new MediaPlayer();
                _namePlayer.MediaFailed += (_, e) => AppLog.Warn("Uppläsning av namn: " + CannotPlay(e.ErrorException).Message);
            }
            Play(_namePlayer, filePath, volume);
        }).Task;

    /// <summary>
    /// Plays a message and completes when it has finished. Cancelling stops playback where it is.
    /// Throws <see cref="SpeechException"/> when the clip cannot be played, or never ends.
    /// </summary>
    public async Task PlayToEndAsync(string filePath, double volume, CancellationToken cancellationToken)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        await dispatcher.InvokeAsync(() =>
        {
            MediaPlayer player = _messagePlayer ??= new MediaPlayer();

            // Named so they can be taken off again: this player is reused for every reading, and
            // handlers left behind would have the previous clip's ending complete this one.
            void OnEnded(object? sender, EventArgs e) => Done();
            void OnFailed(object? sender, ExceptionEventArgs e) => Done(CannotPlay(e.ErrorException));

            void Done(SpeechException? failure = null)
            {
                player.MediaEnded -= OnEnded;
                player.MediaFailed -= OnFailed;
                if (failure is null) finished.TrySetResult();
                else finished.TrySetException(failure);
            }

            player.MediaEnded += OnEnded;
            player.MediaFailed += OnFailed;

            try
            {
                Play(player, filePath, volume);
            }
            catch
            {
                Done();
                throw;
            }

            // Registered inside the dispatcher call so the stop lands on the player that is playing,
            // and disposed by the continuation below once the clip is over either way.
            CancellationTokenRegistration stop = stopping.Token.Register(() =>
                dispatcher.InvokeAsync(() =>
                {
                    try { player.Stop(); } catch (InvalidOperationException) { }
                    Done();
                }));
            finished.Task.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        }).Task.ConfigureAwait(false);

        stopping.CancelAfter(_playbackLimit);
        await finished.Task.ConfigureAwait(false);

        if (stopping.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            throw new SpeechException("Uppspelningen på den här datorn blev aldrig klar.");
    }

    public void Close() => dispatcher.Invoke(() =>
    {
        _namePlayer?.Close();
        _namePlayer = null;
        _messagePlayer?.Close();
        _messagePlayer = null;
    });

    /// <summary>MediaPlayer belongs to the thread that created it, so this has to run on the dispatcher.</summary>
    private static void Play(MediaPlayer player, string filePath, double volume)
    {
        try
        {
            player.Volume = Math.Clamp(volume, 0, 1);
            player.Open(new Uri(filePath));
            player.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or FileNotFoundException or NotSupportedException
                                      or InvalidWmpVersionException or System.Runtime.InteropServices.COMException)
        {
            throw CannotPlay(ex);
        }
    }

    private static SpeechException CannotPlay(Exception reason) =>
        new("Ljudet kunde inte spelas upp på den här datorn: " + reason.Message);
}

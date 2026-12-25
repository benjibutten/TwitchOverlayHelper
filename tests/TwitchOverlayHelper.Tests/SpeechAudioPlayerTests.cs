using System.Text;
using System.Windows.Threading;
using AwesomeAssertions;
using TwitchOverlayHelper.Speech;

namespace TwitchOverlayHelper.Tests;

/// <summary>Against the real player, with files that are broken or silent and the volume at zero.</summary>
public sealed class SpeechAudioPlayerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("TwitchOverlayHelper-audio-test-").FullName;

    [Fact]
    public Task PlayToEndAsync_ShouldThrow_WhenTheClipCannotBePlayed() => WpfThread.RunAsync(async () =>
    {
        var sut = new SpeechAudioPlayer(Dispatcher.CurrentDispatcher, playbackLimit: TimeSpan.FromSeconds(30));

        Func<Task> act = () => sut.PlayToEndAsync(BrokenClip(), 0, CancellationToken.None);

        await act.Should().ThrowAsync<SpeechException>();
        sut.Close();
    });

    [Fact]
    public Task PlayToEndAsync_ShouldGiveUp_WhenTheClipOutlastsTheLimit() => WpfThread.RunAsync(async () =>
    {
        var sut = new SpeechAudioPlayer(Dispatcher.CurrentDispatcher, playbackLimit: TimeSpan.Zero);

        Func<Task> act = () => sut.PlayToEndAsync(SilentClip(seconds: 2), 0, CancellationToken.None);

        await act.Should().ThrowAsync<SpeechException>();
        sut.Close();
    });

    private string BrokenClip()
    {
        string path = Path.Combine(_folder, "broken.mp3");
        File.WriteAllBytes(path, new byte[4096]);
        return path;
    }

    /// <summary>A WAV file of nothing but zeros: 8 kHz, mono, 16 bits.</summary>
    private string SilentClip(int seconds)
    {
        const int bytesPerSecond = 16000;
        string path = Path.Combine(_folder, "silent.wav");
        using var writer = new BinaryWriter(File.Create(path), Encoding.ASCII);
        writer.Write("RIFF"u8);
        writer.Write(36 + seconds * bytesPerSecond);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(bytesPerSecond);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(seconds * bytesPerSecond);
        writer.Write(new byte[seconds * bytesPerSecond]);
        return path;
    }

    public void Dispose()
    {
        // The player lets go of the file a moment after it is closed.
        try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
    }
}

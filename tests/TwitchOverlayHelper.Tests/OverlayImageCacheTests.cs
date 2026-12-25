using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Windows.Media.Imaging;
using AwesomeAssertions;
using TwitchOverlayHelper.Overlay;

namespace TwitchOverlayHelper.Tests;

public sealed class OverlayImageCacheTests
{
    [Fact]
    public Task Get_ShouldDownloadAgain_WhenTheFirstDownloadFailed() => WpfThread.RunAsync(async () =>
    {
        using var server = new PictureServer { IsUp = false };
        var sut = new OverlayImageCache(retryAfter: TimeSpan.Zero);
        await FailedAsync(sut.Get(server.Url, 64));
        server.IsUp = true;

        BitmapImage second = sut.Get(server.Url, 64);
        await DownloadedAsync(second);

        server.Requests.Should().Be(2);
        sut.Get(server.Url, 64).Should().BeSameAs(second);
    });

    [Fact]
    public Task Get_ShouldNotAskAgainAtOnce_WhenThePictureIsGone() => WpfThread.RunAsync(async () =>
    {
        using var server = new PictureServer { IsUp = false };
        var sut = new OverlayImageCache();
        BitmapImage first = sut.Get(server.Url, 64);
        await FailedAsync(first);

        sut.Get(server.Url, 64).Should().BeSameAs(first);
        server.Requests.Should().Be(1);
    });

    private static Task FailedAsync(BitmapImage image)
    {
        var failed = new TaskCompletionSource();
        image.DownloadFailed += (_, _) => failed.TrySetResult();
        return failed.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static Task DownloadedAsync(BitmapImage image)
    {
        var downloaded = new TaskCompletionSource();
        image.DownloadCompleted += (_, _) => downloaded.TrySetResult();
        return downloaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    /// <summary>One picture on this machine, answered with a 404 while the server is not up.</summary>
    private sealed class PictureServer : IDisposable
    {
        private static readonly byte[] Png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _requests;

        public PictureServer()
        {
            _listener.Start();
            _ = AnswerAsync();
        }

        public bool IsUp { get; set; }
        public int Requests => Volatile.Read(ref _requests);
        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/emote.png";

        private async Task AnswerAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }

                using (client)
                {
                    NetworkStream stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII);
                    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                    Interlocked.Increment(ref _requests);
                    byte[] body = IsUp ? Png : [];
                    string status = IsUp ? "200 OK" : "404 Not Found";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {status}\r\nContent-Type: image/png\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                    await stream.WriteAsync(body);
                }
            }
        }

        public void Dispose() => _listener.Stop();
    }
}

using System.Windows.Media.Imaging;

namespace TwitchOverlayHelper.Overlay;

/// <summary>
/// The overlay's still pictures – emotes, badges and emojis – each downloaded once and shared by
/// every card that shows it. UI thread only.
/// </summary>
/// <param name="retryAfter">
/// How long a picture that failed to download stays blank before it is asked for again. A minute by
/// default, so an address that is gone does not cost a request per chat line.
/// </param>
internal sealed class OverlayImageCache(TimeSpan? retryAfter = null)
{
    private const int MaxEntries = 512;

    private readonly TimeSpan _retryAfter = retryAfter ?? TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>Insertion order, one per key, so the cap evicts the oldest rather than empties the cache.</summary>
    private readonly Queue<string> _order = new();

    private sealed class Entry(BitmapImage image)
    {
        public BitmapImage Image { get; } = image;
        public DateTimeOffset? FailedAt { get; set; }
    }

    /// <summary>
    /// The picture at this address, decoded to the given width. Comes back at once and fills in when
    /// the download is done. Throws <see cref="UriFormatException"/> when the address is not one.
    /// </summary>
    public BitmapImage Get(string url, int decodePixelWidth)
    {
        string key = decodePixelWidth + ":" + url;
        bool known = _entries.TryGetValue(key, out Entry? entry);
        if (known && !IsDueForRetry(entry!)) return entry!.Image;

        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(url, UriKind.Absolute);
        image.DecodePixelWidth = decodePixelWidth;
        image.EndInit();

        var added = new Entry(image);
        image.DownloadFailed += (_, _) => added.FailedAt = DateTimeOffset.UtcNow;
        image.DecodeFailed += (_, _) => added.FailedAt = DateTimeOffset.UtcNow;

        if (!known)
        {
            // The oldest goes, rather than the whole cache: emptying it would refetch every emote,
            // badge and emoji on screen from the CDN the moment the cap is reached.
            while (_entries.Count >= MaxEntries && _order.TryDequeue(out string? oldest)) _entries.Remove(oldest);
            _order.Enqueue(key);
        }
        _entries[key] = added;
        return image;
    }

    private bool IsDueForRetry(Entry entry) =>
        entry.FailedAt is { } failedAt && DateTimeOffset.UtcNow - failedAt >= _retryAfter;
}

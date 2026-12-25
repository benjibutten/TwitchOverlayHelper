using System.IO;
using System.Text.Json;
using TwitchOverlayHelper.Diagnostics;
using TwitchOverlayHelper.Storage;

namespace TwitchOverlayHelper.Web;

/// <summary>
/// The local file OBS is given in place of a server address. OBS never retries a page it could not
/// reach, so a source pointing straight at the server stays blank when OBS starts before the app.
/// The file is always there; it waits for the server and then opens the page.
/// </summary>
public static class ObsStartPage
{
    /// <summary>
    /// Writes the file for one page and returns its address, which stays the same even when the
    /// port or the key in <paramref name="pageUrl"/> changes. Returns <paramref name="pageUrl"/>
    /// itself when the file cannot be written.
    /// </summary>
    /// <param name="name">File name without extension, unique per page.</param>
    /// <param name="folder">Where the file goes. Defaults to the profile folder.</param>
    public static string Write(string name, string pageUrl, string? folder = null)
    {
        string path = Path.Combine(folder ?? ProfilePaths.Folder("obs"), name + ".html");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, Html(pageUrl));
            return new Uri(path).AbsoluteUri;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn($"Startsidan för OBS kunde inte skrivas ({path}): {ex.Message}");
            return pageUrl;
        }
    }

    // no-cors because the file has no origin the server would accept: whether anybody answers is
    // all it needs to know.
    private static string Html(string pageUrl) => $$"""
        <!doctype html>
        <meta charset="utf-8">
        <title>Twitch Overlay Helper</title>
        <script>
          const page = {{JsonSerializer.Serialize(pageUrl)}};
          async function open() {
            try {
              await fetch(page, { mode: "no-cors", cache: "no-store" });
              location.replace(page);
            } catch {
              setTimeout(open, 2000);
            }
          }
          open();
        </script>
        """;
}

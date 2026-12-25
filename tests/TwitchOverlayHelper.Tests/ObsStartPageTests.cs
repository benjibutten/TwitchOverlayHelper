using System.Text.Json;
using System.Text.RegularExpressions;
using AwesomeAssertions;
using TwitchOverlayHelper.Web;

namespace TwitchOverlayHelper.Tests;

public sealed class ObsStartPageTests
{
    private readonly string _folder = Path.Combine(Directory.CreateTempSubdirectory("obs-").FullName, "Pär & Åsa");

    private static string PageIn(string address)
    {
        string html = File.ReadAllText(new Uri(address).LocalPath);
        return JsonSerializer.Deserialize<string>(Regex.Match(html, "const page = (\".*\");").Groups[1].Value)!;
    }

    [Fact]
    public void Write_ShouldReturnTheAddressOfAFileThatOpensThePage_WhenTheFolderIsWritable()
    {
        const string page = "http://127.0.0.1:4747/stream.html?key=abc&x=1";

        string address = ObsStartPage.Write("streamchatt", page, _folder);

        address.Should().StartWith("file:///").And.NotContain(" ");
        PageIn(address).Should().Be(page);
    }

    [Fact]
    public void Write_ShouldKeepTheAddress_WhenThePortChanges()
    {
        string before = ObsStartPage.Write("docka", "http://127.0.0.1:4747/?key=abc", _folder);

        string after = ObsStartPage.Write("docka", "http://127.0.0.1:5000/?key=abc", _folder);

        after.Should().Be(before);
        PageIn(after).Should().Be("http://127.0.0.1:5000/?key=abc");
    }

    [Fact]
    public void Write_ShouldReturnThePageItself_WhenTheFileCannotBeWritten()
    {
        string file = Path.GetTempFileName();

        ObsStartPage.Write("docka", "http://127.0.0.1:4747/", folder: file).Should().Be("http://127.0.0.1:4747/");
    }
}

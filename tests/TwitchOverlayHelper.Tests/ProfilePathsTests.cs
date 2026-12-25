using AwesomeAssertions;
using TwitchOverlayHelper.Diagnostics;

namespace TwitchOverlayHelper.Tests;

public sealed class ProfilePathsTests
{
    [Fact]
    public void LogFolder_ShouldBeOutsideTheRealProfile_WhenTestsRun()
    {
        string realProfile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TwitchOverlayHelper");

        AppLog.Folder.Should().NotStartWith(realProfile + Path.DirectorySeparatorChar);
    }
}

using System.Runtime.CompilerServices;
using TwitchOverlayHelper.Storage;

namespace TwitchOverlayHelper.Tests;

/// <summary>Points the app's profile folder at a temporary one for the whole test run.</summary>
internal static class TestProfile
{
    // A module initializer because AppLog reads the folder once, the first time anything is logged.
    [ModuleInitializer]
    internal static void Redirect() =>
        ProfilePaths.Root = Directory.CreateTempSubdirectory("TwitchOverlayHelper.Tests-").FullName;
}

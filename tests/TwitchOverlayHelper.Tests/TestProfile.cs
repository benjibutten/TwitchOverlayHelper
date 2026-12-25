using System.Runtime.CompilerServices;
using TwitchOverlayHelper.Storage;

namespace TwitchOverlayHelper.Tests;

/// <summary>Points the app's profile folder at a temporary one for the whole test run.</summary>
internal static class TestProfile
{
    // A module initializer because AppLog reads the folder once, the first time anything is logged.
    [ModuleInitializer]
    internal static void Redirect()
    {
        string folder = Directory.CreateTempSubdirectory("TwitchOverlayHelper.Tests-").FullName;
        ProfilePaths.Root = folder;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }
}

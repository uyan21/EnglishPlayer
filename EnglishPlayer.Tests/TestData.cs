using System.IO;
using System.Runtime.CompilerServices;

namespace EnglishPlayer.Tests;

/// <summary>Everything the app would save goes to a `data` folder next to the test build (its portable mode),
/// never to the real %APPDATA% / %LOCALAPPDATA% folders.</summary>
static class TestData
{
    [ModuleInitializer]
    internal static void Init() => Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "data"));

    /// <summary>Fails the test unless the app's data folders are the test's own.</summary>
    public static void AssertIsolated()
    {
        var mine = Path.Combine(AppContext.BaseDirectory, "data");
        Assert.Equal(Path.GetFullPath(mine), Path.GetFullPath(Util.AppData));
        Assert.Equal(Path.GetFullPath(mine), Path.GetFullPath(Util.LocalData));
    }
}

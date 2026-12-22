namespace Eva.Tests;

/// <summary>Instantiates the Eva.FakeChild executable under a chosen name (Windows runs).</summary>
internal static class FakeChild
{
    private static readonly Lazy<string> SleepPath = new(() =>
        Create(Directory.CreateTempSubdirectory("eva-fakechild-").FullName, "sleep"));

    /// <summary>The "sleep N" command: coreutils on Unix, FakeChild on Windows.</summary>
    public static string Sleep => OperatingSystem.IsWindows() ? SleepPath.Value : "sleep";

    /// <summary>Copies the apphost plus its assembly into <paramref name="directory"/>.</summary>
    public static string Create(string directory, string name, string? pidFile = null, string? argsFile = null)
    {
        foreach (var file in new[] { "Eva.FakeChild.dll", "Eva.FakeChild.runtimeconfig.json", "Eva.FakeChild.deps.json" })
        {
            var target = Path.Combine(directory, file);
            if (!File.Exists(target))
                File.Copy(Path.Combine(AppContext.BaseDirectory, file), target);
        }

        var path = Path.Combine(directory, name + ".exe");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Eva.FakeChild.exe"), path);
        File.WriteAllText(path + ".cfg", $"{pidFile}\n{argsFile}\n");
        return path;
    }
}

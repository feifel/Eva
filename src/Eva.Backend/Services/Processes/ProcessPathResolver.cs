namespace Eva.Backend.Services.Processes;

/// <summary>PATH lookup + executability check for child-process commands (Linux tools
/// like <c>pw-record</c>/<c>arecord</c>, or <c>llama-server</c> when installed system-wide).</summary>
internal static class ProcessPathResolver
{
    public static string? Find(string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;

        // Absolute/relative paths resolve directly.
        if (command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar))
            return File.Exists(command) && IsExecutable(command) ? command : null;

        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar))
            return null;

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, command);
                if (File.Exists(candidate) && IsExecutable(candidate))
                    return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                continue; // malformed PATH entry
            }
        }

        return null;
    }

    public static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
            return true; // Windows resolves executability by extension at spawn time

        try
        {
            var mode = File.GetUnixFileMode(path);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }
}

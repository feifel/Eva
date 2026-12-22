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
            return ResolveFile(command);

        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar))
            return null;

        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (ResolveFile(Path.Combine(dir, command)) is { } candidate)
                    return candidate;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                continue; // malformed PATH entry
            }
        }

        return null;
    }

    /// <summary>The runnable file for <paramref name="path"/>, or <c>null</c>. On Windows
    /// a missing executable extension is completed with <c>.exe</c>.</summary>
    public static string? ResolveFile(string path)
    {
        if (File.Exists(path) && IsExecutable(path))
            return path;
        if (OperatingSystem.IsWindows() && File.Exists(path + ".exe"))
            return path + ".exe";
        return null;
    }

    public static bool IsExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // No mode bits: the extension decides. .cmd/.bat are deliberately excluded:
            // they run through cmd.exe, which ignores the usual argument escaping.
            var extension = Path.GetExtension(path);
            return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".com", StringComparison.OrdinalIgnoreCase);
        }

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

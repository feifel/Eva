namespace Eva.Tests;

/// <summary>Shared test-rig cleanup for temporary directories.</summary>
internal static class TestDirectory
{
    /// <summary>
    /// Best-effort recursive delete. Git marks loose objects and packs read-only, which
    /// makes a plain <see cref="Directory.Delete(string, bool)"/> throw on Windows, so
    /// the attribute is cleared first. Links are never followed.
    /// </summary>
    public static void Delete(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true,
            };
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                if (file.IsReadOnly)
                    file.IsReadOnly = false;
            }
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp directory must not fail the test that produced it.
        }
    }
}

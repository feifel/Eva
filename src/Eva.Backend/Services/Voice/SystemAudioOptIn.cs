namespace Eva.Backend.Services.Voice;

/// <summary>
/// The §5.4 "Include system audio" consent: a file in the machine-local data directory.
/// Deliberately NOT a setting — it must not travel with the vault to another machine and
/// is writable only through POST /api/voice/system-audio. Default off.
/// </summary>
public sealed class SystemAudioOptIn(string path)
{
    public bool Load()
    {
        try
        {
            return File.Exists(path) && File.ReadAllText(path).Trim() == "true";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Save(bool include)
    {
        if (!include)
        {
            File.Delete(path);
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "true");
    }
}

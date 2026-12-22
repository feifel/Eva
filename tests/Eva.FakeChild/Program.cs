// Optional "<exe>.cfg" next to the executable: line 1 = PID file, line 2 = argv file.
// Otherwise it just stays alive until killed (bounded as a safety net).
var config = Environment.ProcessPath + ".cfg";
if (File.Exists(config))
{
    var lines = File.ReadAllLines(config);
    if (lines.Length > 1 && lines[1].Length > 0)
        Publish(lines[1], string.Join('\n', args) + "\n");
    if (lines.Length > 0 && lines[0].Length > 0)
        Publish(lines[0], Environment.ProcessId.ToString());
}

Thread.Sleep(TimeSpan.FromSeconds(args is ["1"] ? 1 : 120));

// Write-then-rename: a polling test never sees a half-written file.
static void Publish(string path, string content)
{
    File.WriteAllText(path + ".part", content);
    File.Move(path + ".part", path, overwrite: true);
}

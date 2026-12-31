using System.Diagnostics;

namespace Eva.Backend.Services.Llm;

internal sealed class CopilotSearchCliVersionException()
    : NotSupportedException($"Windows web search requires GitHub Copilot CLI {CopilotSearchCliQualification.Version}.");

internal static class CopilotSearchCliQualification
{
    // This exact build was verified with SDK 2.0.16 and the one-tool allowlist. Do not infer
    // compatibility from semver ranges: this CLI's builtin tool visibility is a security boundary.
    internal const string Version = "1.0.130-12";

    internal static bool IsQualified(string stdout)
    {
        using var reader = new StringReader(stdout);
        return string.Equals(reader.ReadLine(), $"GitHub Copilot CLI {Version}.", StringComparison.Ordinal);
    }

    internal static async Task VerifyAsync(string cli, string home, string workspace,
        Dictionary<string, string> environment, CancellationToken ct)
    {
        var start = new ProcessStartInfo(cli)
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("--version");
        start.Environment.Clear();
        foreach (var pair in environment)
            start.Environment[pair.Key] = pair.Value;
        start.Environment["HOME"] = start.Environment["USERPROFILE"] = home;

        using var process = new Process { StartInfo = start };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var started = false;
        try
        {
            started = process.Start();
            if (!started)
                throw new CopilotSearchCliVersionException();
            var output = new char[256];
            var count = await process.StandardOutput.ReadBlockAsync(output, timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (process.ExitCode != 0 || !IsQualified(new string(output, 0, count)))
                throw new CopilotSearchCliVersionException();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new CopilotSearchCliVersionException(); // Never quote executable output or paths.
        }
        finally
        {
            if (started && !process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch (InvalidOperationException) { } // It exited before the kill.
                catch (OperationCanceledException) { }
            }
        }
    }
}

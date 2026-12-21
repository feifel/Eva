using Microsoft.Extensions.Logging;

namespace Eva.Backend.Services.Processes;

/// <summary>
/// Creates <see cref="ManagedProcessHost"/> instances with per-process loggers.
/// Registered in DI so the voice sidecar (next Phase-3 unit) and any future local
/// runtime can spawn managed children without touching Program.cs again. Hosts are
/// lazy — creating one never starts a process (§13 MockProvider discipline).
/// </summary>
public sealed class ManagedProcessHostFactory(ILoggerFactory loggerFactory)
{
    public ManagedProcessHost Create(ManagedProcessOptions options) =>
        new(options, loggerFactory.CreateLogger($"Eva.Process.{options.Name}"));
}

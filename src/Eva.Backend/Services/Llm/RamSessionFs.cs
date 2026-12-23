// The SDK marks session filesystem, permission, plugin and MCP APIs as experimental.
#pragma warning disable GHCP001, MCPSDK001
using System.Collections.Concurrent;
using System.Text;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// The Copilot runtime's session storage (event journal, workspace, temp files) kept in RAM
/// (§6.1): chat text never becomes a file. One instance per session; dropped with it.
/// </summary>
internal sealed class RamSessionFs : SessionFsProvider, ISessionFsBinaryProvider
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _directories = new(StringComparer.Ordinal);

    /// <param name="workingDirectory">The runtime checks its working directory and the parents
    /// through this filesystem too; they exist, but hold nothing.</param>
    public RamSessionFs(string workingDirectory) => _directories[Norm(workingDirectory)] = true;

    private static string Norm(string path) => path.Replace('\\', '/').TrimEnd('/');

    private byte[] Read(string path) =>
        _files.TryGetValue(Norm(path), out var bytes) ? bytes : throw new FileNotFoundException(path);

    private bool IsDirectory(string path)
    {
        var p = Norm(path);
        return _directories.ContainsKey(p) ||
               _files.Keys.Concat(_directories.Keys).Any(k => k.StartsWith(p + "/", StringComparison.Ordinal));
    }

    protected override Task<string> ReadFileAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(Encoding.UTF8.GetString(Read(path)));

    protected override Task WriteFileAsync(string path, string content, int? mode, CancellationToken cancellationToken)
    {
        _files[Norm(path)] = Encoding.UTF8.GetBytes(content);
        return Task.CompletedTask;
    }

    protected override Task AppendFileAsync(string path, string content, int? mode, CancellationToken cancellationToken)
    {
        var added = Encoding.UTF8.GetBytes(content);
        _files.AddOrUpdate(Norm(path), added, (_, old) => [.. old, .. added]);
        return Task.CompletedTask;
    }

    protected override Task<bool> ExistsAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(_files.ContainsKey(Norm(path)) || IsDirectory(path));

    protected override Task<SessionFsStatResult> StatAsync(string path, CancellationToken cancellationToken)
    {
        var isFile = _files.TryGetValue(Norm(path), out var bytes);
        if (!isFile && !IsDirectory(path))
            throw new FileNotFoundException(path);
        return Task.FromResult(new SessionFsStatResult
        {
            IsFile = isFile,
            IsDirectory = !isFile,
            Size = bytes?.Length ?? 0,
            Mtime = DateTimeOffset.UtcNow,
            Birthtime = DateTimeOffset.UtcNow,
        });
    }

    protected override Task MakeDirectoryAsync(string path, bool recursive, int? mode, CancellationToken cancellationToken)
    {
        _directories[Norm(path)] = true;
        return Task.CompletedTask;
    }

    protected override Task<IList<string>> ReadDirectoryAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult<IList<string>>([.. Children(path).Select(c => c.Name)]);

    protected override Task<IList<SessionFsReaddirWithTypesEntry>> ReadDirectoryWithTypesAsync(
        string path, CancellationToken cancellationToken) =>
        Task.FromResult(Children(path));

    private IList<SessionFsReaddirWithTypesEntry> Children(string path)
    {
        if (!IsDirectory(path))
            throw new DirectoryNotFoundException(path);
        var prefix = Norm(path) + "/";
        return [.. _files.Keys.Concat(_directories.Keys)
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => k[prefix.Length..].Split('/')[0])
            .Distinct()
            .Select(name => new SessionFsReaddirWithTypesEntry
            {
                Name = name,
                Type = _files.ContainsKey(prefix + name)
                    ? SessionFsReaddirWithTypesEntryType.File
                    : SessionFsReaddirWithTypesEntryType.Directory,
            })];
    }

    protected override Task RemoveAsync(string path, bool recursive, bool force, CancellationToken cancellationToken)
    {
        var p = Norm(path);
        var found = _files.TryRemove(p, out _) | _directories.TryRemove(p, out _);
        foreach (var key in _files.Keys.Where(k => k.StartsWith(p + "/", StringComparison.Ordinal)))
            found |= _files.TryRemove(key, out _);
        foreach (var key in _directories.Keys.Where(k => k.StartsWith(p + "/", StringComparison.Ordinal)))
            found |= _directories.TryRemove(key, out _);
        return found || force ? Task.CompletedTask : throw new FileNotFoundException(path);
    }

    protected override Task RenameAsync(string src, string dest, CancellationToken cancellationToken)
    {
        var from = Norm(src);
        var to = Norm(dest);
        if (_files.TryRemove(from, out var bytes))
        {
            _files[to] = bytes;
            return Task.CompletedTask;
        }
        if (!IsDirectory(from))
            throw new FileNotFoundException(src);
        foreach (var key in _files.Keys.Where(k => k.StartsWith(from + "/", StringComparison.Ordinal)))
            if (_files.TryRemove(key, out var moved))
                _files[to + key[from.Length..]] = moved;
        _directories.TryRemove(from, out _);
        _directories[to] = true;
        return Task.CompletedTask;
    }

    Task<byte[]> ISessionFsBinaryProvider.ReadFileBytesAsync(string path, CancellationToken cancellationToken) =>
        Task.FromResult(Read(path).ToArray());

    Task ISessionFsBinaryProvider.WriteFileBytesAsync(
        string path, ReadOnlyMemory<byte> content, int? mode, CancellationToken cancellationToken)
    {
        _files[Norm(path)] = content.ToArray();
        return Task.CompletedTask;
    }
}

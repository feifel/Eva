using System.Text.Json;
using Eva.Backend.Services.Storage.Vault;

namespace Eva.Backend.Services.Storage;

/// <summary>Durable conversation record — one vault file per conversation (§6.7:
/// `conversations/` "one file per conversation … must preserve message order").</summary>
public sealed record ConversationRecord(
    string Id,
    string Provider,
    string? ExternalConversationId,
    string? Title,
    string CreatedAt,
    IReadOnlyList<ConversationMessageRecord> Messages)
{
    public ConversationRecord WithMessages(IReadOnlyList<ConversationMessageRecord> messages) =>
        this with { Messages = messages };

    public ConversationRecord WithTitle(string title) => this with { Title = title };
}

/// <summary>One message inside a <see cref="ConversationRecord"/>.</summary>
public sealed record ConversationMessageRecord(
    string Id,
    string Role,
    string Content,
    string CreatedAt,
    string? AttachmentJson);

/// <summary>
/// Conversations with durable vault persistence (§6.7) + the rebuildable SQLite cache.
///
/// Vault layout: ONE JSON FILE PER CONVERSATION at `conversations/&lt;id&gt;.json`
/// (camelCase JSON: id, provider, externalConversationId, title, createdAt,
/// messages[{id, role, content, createdAt, attachmentJson}]) — the exact shape
/// <see cref="Vault.VaultCacheBuilder"/> already imports on rebuild, so a wiped cache
/// regains full conversation history + FTS from the vault.
///
/// Write order (§6.7, the same vault-first discipline the whole storage layer uses):
/// the vault is the
/// durable source and is written FIRST; the cache is updated after a successful vault
/// write and may always be rebuilt. Git commits are BATCHED (§6.7): the user message of
/// a turn is written without committing; the completed assistant answer commits the turn
/// (one commit per turn = bounded batch). Anything left uncommitted (e.g. after a crash
/// mid-turn) is flushed by <see cref="VaultStore.CommitPendingAsync"/> at startup.
/// </summary>
public sealed class ConversationStore
{
    private static readonly JsonSerializerOptions VaultJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly ConversationRepository _repository;
    private readonly VaultStore _vault;

    public ConversationStore(ConversationRepository repository, VaultStore vault)
    {
        _repository = repository;
        _vault = vault;
    }

    public static string VaultPath(string id) => $"conversations/{id}.json";

    // -- durable writes ---------------------------------------------------------------

    /// <summary>Creates a new (empty) conversation: vault file + cache row.</summary>
    public async Task<ConversationRecord> CreateAsync(
        string provider, string? title, CancellationToken ct = default)
    {
        var record = new ConversationRecord(
            Id: Guid.NewGuid().ToString("N"),
            Provider: provider,
            ExternalConversationId: null,
            Title: string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            CreatedAt: DateTimeOffset.UtcNow.ToString("O"),
            Messages: []);

        await WriteToVaultAsync(record, $"conversations: create {record.Id}", commit: true, ct);
        await UpsertConversationCacheAsync(record, ct);
        return record;
    }

    /// <summary>
    /// Appends the user message of a turn. The durable file is written WITHOUT a Git
    /// commit (batched — the completed assistant answer commits the turn).
    /// </summary>
    public async Task<ConversationMessageRecord> AppendUserMessageAsync(
        ConversationRecord conversation, string content, string? attachmentJson, CancellationToken ct = default)
    {
        var current = await GetRecordAsync(conversation.Id, ct)
                      ?? throw new KeyNotFoundException($"conversation '{conversation.Id}' not found in vault");

        var message = NewMessage("user", content, attachmentJson);
        var updated = current.WithMessages([.. current.Messages, message]);

        await WriteToVaultAsync(updated, $"conversations: user message {updated.Id}", commit: false, ct);
        await UpsertConversationCacheAsync(updated, ct);
        await _repository.UpsertMessageAsync(ToRow(updated.Id, message), ct);
        return message;
    }

    /// <summary>
    /// Appends the assembled assistant answer and COMMITS the turn (bounded batch per
    /// §6.7). Persisted once, only when the stream completed.
    /// </summary>
    public async Task<ConversationMessageRecord> AppendAssistantMessageAsync(
        ConversationRecord conversation, string content, string? attachmentJson, CancellationToken ct = default)
    {
        var current = await GetRecordAsync(conversation.Id, ct)
                      ?? throw new KeyNotFoundException($"conversation '{conversation.Id}' not found in vault");

        var message = NewMessage("assistant", content, attachmentJson);
        var updated = current.WithMessages([.. current.Messages, message]);

        await WriteToVaultAsync(updated, $"conversations: turn {updated.Id}", commit: true, ct);
        await UpsertConversationCacheAsync(updated, ct);
        await _repository.UpsertMessageAsync(ToRow(updated.Id, message), ct);
        return message;
    }

    /// <summary>Sets the conversation title (vault + cache).</summary>
    public async Task<ConversationRecord> SetTitleAsync(
        ConversationRecord conversation, string title, CancellationToken ct = default)
    {
        var current = await GetRecordAsync(conversation.Id, ct)
                      ?? throw new KeyNotFoundException($"conversation '{conversation.Id}' not found in vault");
        var updated = current.WithTitle(title.Trim());

        await WriteToVaultAsync(updated, $"conversations: rename {updated.Id}", commit: true, ct);
        await UpsertConversationCacheAsync(updated, ct);
        return updated;
    }

    // -- reads ------------------------------------------------------------------------

    /// <summary>Sidebar listing from the cache (newest first); message bodies are not
    /// loaded here — the thread view uses <see cref="GetMessagesAsync"/>.</summary>
    public async Task<IReadOnlyList<ConversationRecord>> ListAsync(CancellationToken ct = default)
    {
        var rows = await _repository.ListAsync(ct);
        return rows
            .Select(row => new ConversationRecord(
                row.Id, row.Provider, row.ExternalConversationId, row.Title,
                row.CreatedAt ?? string.Empty, []))
            .ToList();
    }

    /// <summary>Cache lookup (existence check for API preflight).</summary>
    public async Task<ConversationRecord?> GetAsync(string conversationId, CancellationToken ct = default)
    {
        var row = await _repository.GetAsync(conversationId, ct);
        return row is null
            ? null
            : new ConversationRecord(row.Id, row.Provider, row.ExternalConversationId, row.Title,
                row.CreatedAt ?? string.Empty, []);
    }

    /// <summary>Reads the durable vault file (the source of truth) for a conversation.</summary>
    public async Task<ConversationRecord?> GetRecordAsync(string conversationId, CancellationToken ct = default)
    {
        var json = await _vault.ReadRecordAsync(VaultPath(conversationId), ct);
        if (json is null)
            return null;
        try
        {
            return JsonSerializer.Deserialize<ConversationRecord>(json, VaultJson);
        }
        catch (JsonException)
        {
            return null; // corrupt file — surfaced as missing; rebuild won't import it either
        }
    }

    public Task<IReadOnlyList<MessageRow>> GetMessagesAsync(string conversationId, CancellationToken ct = default) =>
        _repository.GetByConversationAsync(conversationId, ct);

    public Task<IReadOnlyList<MessageRow>> SearchMessagesAsync(string query, int limit, CancellationToken ct = default) =>
        _repository.SearchAsync(query, limit, ct);

    /// <summary>FTS5 search with conversation titles resolved in the same query (no N+1).</summary>
    public Task<IReadOnlyList<MessageSearchRow>> SearchMessagesWithTitlesAsync(
        string query, int limit, CancellationToken ct = default) =>
        _repository.SearchWithTitlesAsync(query, limit, ct);

    // -- mapping ----------------------------------------------------------------------

    private static ConversationMessageRecord NewMessage(string role, string content, string? attachmentJson) =>
        new(
            Id: Guid.NewGuid().ToString("N"),
            Role: role,
            Content: content,
            CreatedAt: DateTimeOffset.UtcNow.ToString("O"),
            AttachmentJson: attachmentJson);

    private MessageRow ToRow(string conversationId, ConversationMessageRecord message) =>
        new(message.Id, conversationId, message.Role, message.Content, message.CreatedAt, message.AttachmentJson);

    private Task UpsertConversationCacheAsync(ConversationRecord record, CancellationToken ct) =>
        _repository.UpsertConversationAsync(
            new ConversationRow(record.Id, record.Provider, record.ExternalConversationId, record.Title, record.CreatedAt),
            ct);

    private async Task WriteToVaultAsync(
        ConversationRecord record, string commitMessage, bool commit, CancellationToken ct)
    {
        await _vault.WriteRecordAsync(
            VaultPath(record.Id),
            JsonSerializer.Serialize(record, VaultJson),
            commitMessage,
            commit: commit,
            ct: ct);
    }
}

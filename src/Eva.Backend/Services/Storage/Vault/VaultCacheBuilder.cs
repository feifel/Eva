using System.Text.Json;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eva.Backend.Services.Storage.Vault;

/// <summary>
/// Rebuilds the SQLite cache entirely from the durable Git vault (§6.7: "The cache may be
/// regenerated from the vault"). Wipes cache tables, re-imports worklog JSONL, todo/wiki
/// Markdown (YAML frontmatter), conversation JSON and settings JSON, then records the
/// per-file hashes used for external-change detection.
/// </summary>
public sealed class VaultCacheBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly EvaCache _cache;
    private readonly VaultStore _vault;
    private readonly ILogger<VaultCacheBuilder> _logger;

    public VaultCacheBuilder(EvaCache cache, VaultStore vault, ILogger<VaultCacheBuilder>? logger = null)
    {
        _cache = cache;
        _vault = vault;
        _logger = logger ?? NullLogger<VaultCacheBuilder>.Instance;
    }

    public async Task<RebuildResult> RebuildFromVaultAsync(CancellationToken ct = default)
    {
        await _cache.InitializeAsync(ct);

        var worklogEntries = 0;
        var segments = 0;
        var todos = 0;
        var todoActions = 0;
        var conversations = 0;
        var messages = 0;
        var transcripts = 0;
        var voiceProposals = 0;
        var wikiEntries = 0;
        var wikiInbox = 0;
        var requests = 0;
        var requestActions = 0;
        var skills = 0;
        var settingsCount = 0;
        var recordsHashed = 0;

        await using var conn = _cache.CreateConnection();
        await using var tx = conn.BeginTransaction();

        // Hash writes go through the SAME connection/transaction as the record imports —
        // a second connection would deadlock on the write lock ("database is locked").
        async Task SetHashAsync(string relativePath, string content)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO record_hashes(path, hash, updated_at) VALUES ($path, $hash, $now)
                ON CONFLICT(path) DO UPDATE SET hash = excluded.hash, updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$path", relativePath);
            cmd.Parameters.AddWithValue("$hash", RecordHashing.Compute(content));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Wipe rebuildable tables (settings are refreshed, not wiped — settings.json is
        // the durable source and is re-imported below). Order matters: FKs are enforced
        // on every connection (EvaCache connection string), so children go first.
        foreach (var table in new[]
                 {
                     "worklog_entries", "segments", "messages", "conversations",
                     "todo_actions", "todos", "voice_proposals", "transcripts",
                     "wiki_entries", "wiki_inbox", "record_hashes",
                     // v7 request pipeline (§6.10): children first — request_actions has
                     // an FK onto requests, which FK enforcement rejects otherwise.
                     "request_actions", "requests", "skills",
                 })
        {
            await using var wipe = conn.CreateCommand();
            wipe.Transaction = tx;
            wipe.CommandText = $"DELETE FROM {table};";
            await wipe.ExecuteNonQueryAsync(ct);
        }

        // -- worklog/*.jsonl ------------------------------------------------------
        foreach (var file in EnumerateVaultFiles("worklog", "*.jsonl", SearchOption.AllDirectories))
        {
            // segments-*.jsonl are SEGMENT records, not entries — imported below.
            if (Path.GetFileName(file).StartsWith("segments-", StringComparison.Ordinal))
                continue;

            var relative = ToVaultRelative(file);
            foreach (var line in await File.ReadAllLinesAsync(file, ct))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                JsonElement entry;
                try { entry = JsonDocument.Parse(line).RootElement; }
                catch (JsonException) { continue; }

                var id = GetString(entry, "id");
                var started = GetString(entry, "started_at", "startedAt");
                if (id is null || started is null)
                    continue;

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO worklog_entries(id, started_at, ended_at, project, task, activity,
                        source, window_title, process_name, confidence, notes,
                        kind, jira_ticket, capture_path)
                    VALUES ($id, $started, $ended, $project, $task, $activity, $source, $window, $process, $conf, $notes,
                        $kind, $jiraTicket, $capturePath);
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$started", started);
                AddParam(cmd, "$ended", GetString(entry, "ended_at", "endedAt"));
                AddParam(cmd, "$project", GetString(entry, "project"));
                AddParam(cmd, "$task", GetString(entry, "task"));
                AddParam(cmd, "$activity", GetString(entry, "activity"));
                AddParam(cmd, "$source", GetString(entry, "source") ?? "manual");
                AddParam(cmd, "$window", GetString(entry, "window_title", "windowTitle"));
                AddParam(cmd, "$process", GetString(entry, "process_name", "processName"));
                if (TryGetDouble(entry, "confidence", out var conf))
                    cmd.Parameters.AddWithValue("$conf", conf);
                else
                    cmd.Parameters.AddWithValue("$conf", DBNull.Value);
                AddParam(cmd, "$notes", GetString(entry, "notes"));
                // v10 (Wave 3a, §6.1): the tolerant kind read — legacy lines without a
                // "kind" key rebuild as "activity" (the pre-Wave-3 tick entries), never
                // as NULL, so the rebuilt cache and the tolerant JSONL reader agree.
                AddParam(cmd, "$kind", Eva.Backend.Services.Worklog.WorklogEntryRecord.NormalizeKind(
                    GetString(entry, "kind")));
                AddParam(cmd, "$jiraTicket", GetString(entry, "jira_ticket", "jiraTicket"));
                AddParam(cmd, "$capturePath", GetString(entry, "capture_path", "capturePath"));
                await cmd.ExecuteNonQueryAsync(ct);
                worklogEntries++;
            }
            await SetHashAsync(relative, await File.ReadAllTextAsync(file, ct));
            recordsHashed++;
        }

        // -- worklog/segments-*.jsonl (segment/break timeline, §5.4) -----------------
        foreach (var file in EnumerateVaultFiles("worklog", "segments-*.jsonl", SearchOption.AllDirectories))
        {
            var relative = ToVaultRelative(file);
            foreach (var line in await File.ReadAllLinesAsync(file, ct))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                JsonElement segment;
                try { segment = JsonDocument.Parse(line).RootElement; }
                catch (JsonException) { continue; }

                var id = GetString(segment, "id");
                var kind = GetString(segment, "kind");
                var started = GetString(segment, "started_at", "startedAt");
                if (id is null || kind is null || started is null)
                    continue;

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO segments(id, kind, started_at, ended_at, trigger)
                    VALUES ($id, $kind, $started, $ended, $trigger);
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$kind", kind);
                cmd.Parameters.AddWithValue("$started", started);
                AddParam(cmd, "$ended", GetString(segment, "ended_at", "endedAt"));
                AddParam(cmd, "$trigger", GetString(segment, "trigger") ?? "toggle");
                await cmd.ExecuteNonQueryAsync(ct);
                segments++;
            }
            await SetHashAsync(relative, await File.ReadAllTextAsync(file, ct));
            recordsHashed++;
        }

        // -- voice/transcripts/*.jsonl (Phase 5 Unit 2, §5.4) --------------------------
        //    One JSONL line per STT transcript (snake_case, the worklog JSONL policy).
        //    extracted_at stays NULL — the watermark is cache-only metadata; a rebuilt
        //    cache re-processes the transcripts and the extraction pass's title-dedupe
        //    keeps the proposal set stable (§16).
        foreach (var file in EnumerateVaultFiles("voice/transcripts", "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            var relative = ToVaultRelative(file);
            foreach (var line in await File.ReadAllLinesAsync(file, ct))
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                JsonElement entry;
                try { entry = JsonDocument.Parse(line).RootElement; }
                catch (JsonException) { continue; }

                var id = GetString(entry, "id");
                var started = GetString(entry, "started_at", "startedAt");
                var text = GetString(entry, "text");
                if (id is null || started is null || text is null)
                    continue;

                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO transcripts(id, started_at, ended_at, language, text,
                        created_at, extracted_at, vault_path)
                    VALUES ($id, $started, $ended, $language, $text, $created, NULL, $vault);
                    """;
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.AddWithValue("$started", started);
                AddParam(cmd, "$ended", GetString(entry, "ended_at", "endedAt"));
                AddParam(cmd, "$language", GetString(entry, "language"));
                cmd.Parameters.AddWithValue("$text", text);
                AddParam(cmd, "$created", GetString(entry, "ended_at", "endedAt") ?? started);
                cmd.Parameters.AddWithValue("$vault", relative);
                await cmd.ExecuteNonQueryAsync(ct);
                transcripts++;
            }
            await SetHashAsync(relative, await File.ReadAllTextAsync(file, ct));
            recordsHashed++;
        }

        // -- voice/proposals.json (mutable proposal state, §5.4) --------------------------
        //    The whole array is imported (status flips + edits rewrite the file).
        //    Corrupt/unreadable files are skipped — the cache never sinks the vault (§6.7).
        var proposalsPath = Path.Combine(_vault.RootPath, "voice", "proposals.json");
        if (File.Exists(proposalsPath))
        {
            try
            {
                using var proposalsDoc = JsonDocument.Parse(await File.ReadAllTextAsync(proposalsPath, ct));
                if (proposalsDoc.RootElement.ValueKind == JsonValueKind.Object &&
                    proposalsDoc.RootElement.TryGetProperty("proposals", out var proposalsArray) &&
                    proposalsArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var element in proposalsArray.EnumerateArray())
                    {
                        var id = GetString(element, "id");
                        var title = GetString(element, "title");
                        if (id is null || title is null)
                            continue;

                        // transcriptIds is a JSON array — re-serialized verbatim for the
                        // cache column (VoiceTodoProposalService.ParseTranscriptIds reads it).
                        string? transcriptIds = null;
                        if (element.TryGetProperty("transcriptIds", out var idsNode) &&
                            idsNode.ValueKind == JsonValueKind.Array)
                            transcriptIds = idsNode.GetRawText();

                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = """
                            INSERT OR REPLACE INTO voice_proposals(id, status, title, notes, due,
                                transcript_ids, transcript_excerpt, todo_id, created_at, decided_at, vault_path)
                            VALUES ($id, $status, $title, $notes, $due, $transcript_ids,
                                    $excerpt, $todo, $created, $decided, $vault);
                            """;
                        cmd.Parameters.AddWithValue("$id", id);
                        AddParam(cmd, "$status", GetString(element, "status"));
                        cmd.Parameters.AddWithValue("$title", title);
                        AddParam(cmd, "$notes", GetString(element, "notes"));
                        AddParam(cmd, "$due", GetString(element, "due"));
                        AddParam(cmd, "$transcript_ids", transcriptIds);
                        AddParam(cmd, "$excerpt", GetString(element, "transcriptExcerpt", "transcript_excerpt"));
                        AddParam(cmd, "$todo", GetString(element, "todoId", "todo_id"));
                        AddParam(cmd, "$created", GetString(element, "createdAt", "created_at"));
                        AddParam(cmd, "$decided", GetString(element, "decidedAt", "decided_at"));
                        cmd.Parameters.AddWithValue("$vault", "voice/proposals.json");
                        await cmd.ExecuteNonQueryAsync(ct);
                        voiceProposals++;
                    }
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "voice/proposals.json is not valid JSON — skipped");
            }

            await SetHashAsync("voice/proposals.json", await File.ReadAllTextAsync(proposalsPath, ct));
            recordsHashed++;
        }

        // -- todos/*.md -----------------------------------------------------------
        foreach (var file in EnumerateVaultFiles("todos", "*.md", SearchOption.AllDirectories))
        {
            var text = await File.ReadAllTextAsync(file, ct);
            var (fields, body) = Frontmatter.Parse(text);
            var id = Frontmatter.Get(fields, "id") ?? Path.GetFileNameWithoutExtension(file);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO todos(id, title, body, status, due, created_at, updated_at, source,
                    project, vault_path, attachment_path, attachment_kind, attachment_mime_type,
                    attachment_size_bytes, attachment_name, wiki_path)
                VALUES ($id, $title, $body, $status, $due, $created, $updated, $source,
                    $project, $vault, $attach, $attach_kind, $attach_mime, $attach_size, $attach_name, $wiki);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            AddParam(cmd, "$title", Frontmatter.Get(fields, "title"));
            AddParam(cmd, "$body", body);
            AddParam(cmd, "$status", Frontmatter.Get(fields, "status"));
            AddParam(cmd, "$due", Frontmatter.Get(fields, "due"));
            AddParam(cmd, "$created", Frontmatter.Get(fields, "created_at", "created"));
            AddParam(cmd, "$updated", Frontmatter.Get(fields, "updated_at", "updated"));
            AddParam(cmd, "$source", Frontmatter.Get(fields, "source"));
            AddParam(cmd, "$project", Frontmatter.Get(fields, "project"));
            cmd.Parameters.AddWithValue("$vault", ToVaultRelative(file));
            AddParam(cmd, "$attach", Frontmatter.Get(fields, "attachment_path", "attachment"));
            AddParam(cmd, "$attach_kind", Frontmatter.Get(fields, "attachment_kind"));
            AddParam(cmd, "$attach_mime", Frontmatter.Get(fields, "attachment_mime_type"));
            var attachmentSize = TryGetLong(fields, "attachment_size_bytes");
            cmd.Parameters.AddWithValue("$attach_size", attachmentSize.HasValue
                ? attachmentSize.Value
                : DBNull.Value);
            AddParam(cmd, "$attach_name", Frontmatter.Get(fields, "attachment_name"));
            AddParam(cmd, "$wiki", Frontmatter.Get(fields, "wiki_path", "wiki"));
            await cmd.ExecuteNonQueryAsync(ct);
            todos++;

            // The durable `actions:` list (JSON flow sequence — YAML-compatible) is the
            // source of truth for todo_actions; mirror it on every import. A corrupt
            // list is skipped (the todo itself still imports — the cache never sinks
            // the durable record, §6.7).
            var actionsJson = Frontmatter.Get(fields, "actions");
            if (!string.IsNullOrWhiteSpace(actionsJson))
            {
                foreach (var action in TodoFrontmatter.ParseActions(actionsJson))
                {
                    await using var actionCmd = conn.CreateCommand();
                    actionCmd.Transaction = tx;
                    actionCmd.CommandText = """
                        INSERT OR REPLACE INTO todo_actions(id, todo_id, handler_id, title, body, context,
                            status, created_at, executed_at, outcome_text, error, conversation_id)
                        VALUES ($id, $todo, $handler, $title, $body, $context,
                                $status, $created, $executed, $outcome, $error, $conversation);
                        """;
                    actionCmd.Parameters.AddWithValue("$id", action.Id);
                    actionCmd.Parameters.AddWithValue("$todo", id);
                    actionCmd.Parameters.AddWithValue("$handler", action.HandlerId);
                    AddParam(actionCmd, "$title", action.Title);
                    AddParam(actionCmd, "$body", action.Body);
                    AddParam(actionCmd, "$context", action.Context);
                    actionCmd.Parameters.AddWithValue("$status", TodoVocabulary.ToWire(action.Status));
                    actionCmd.Parameters.AddWithValue("$created",
                        action.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                    AddParam(actionCmd, "$executed",
                        action.ExecutedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                    AddParam(actionCmd, "$outcome", action.OutcomeText);
                    AddParam(actionCmd, "$error", action.Error);
                    AddParam(actionCmd, "$conversation", action.ConversationId);
                    await actionCmd.ExecuteNonQueryAsync(ct);
                    todoActions++;
                }
            }

            var relative = ToVaultRelative(file);
            await SetHashAsync(relative, text);
            recordsHashed++;
        }

        // -- conversations/*.json --------------------------------------------------
        foreach (var file in EnumerateVaultFiles("conversations", "*.json", SearchOption.AllDirectories))
        {
            ConversationFile? doc;
            try { doc = JsonSerializer.Deserialize<ConversationFile>(await File.ReadAllTextAsync(file, ct), JsonOptions); }
            catch (JsonException) { continue; }
            if (doc?.Id is null)
                continue;

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO conversations(id, provider, external_conversation_id, title, created_at)
                    VALUES ($id, $provider, $external, $title, $created);
                    """;
                cmd.Parameters.AddWithValue("$id", doc.Id);
                cmd.Parameters.AddWithValue("$provider", doc.Provider ?? "local");
                AddParam(cmd, "$external", doc.ExternalConversationId);
                AddParam(cmd, "$title", doc.Title);
                AddParam(cmd, "$created", doc.CreatedAt);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            conversations++;

            foreach (var m in doc.Messages ?? [])
            {
                if (m.Id is null || m.Content is null)
                    continue;
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO messages(id, conversation_id, role, content, created_at, attachment_json)
                    VALUES ($id, $conv, $role, $content, $created, $attach);
                    """;
                cmd.Parameters.AddWithValue("$id", m.Id);
                cmd.Parameters.AddWithValue("$conv", doc.Id);
                cmd.Parameters.AddWithValue("$role", m.Role ?? "user");
                cmd.Parameters.AddWithValue("$content", m.Content);
                AddParam(cmd, "$created", m.CreatedAt);
                AddParam(cmd, "$attach", m.AttachmentJson);
                await cmd.ExecuteNonQueryAsync(ct);
                messages++;
            }

            var relative = ToVaultRelative(file);
            await SetHashAsync(relative, await File.ReadAllTextAsync(file, ct));
            recordsHashed++;
        }

        // -- wiki/*.md + wiki/inbox/*.md -------------------------------------------
        //    Accepted entries mirror the durable file COMPLETELY (body included — the
        //    FTS leg and chat-context assembly never read the vault per query).
        //    Embedding columns stay NULL/'none'/0: Unit 2 fills them (BLOB + manual
        //    cosine — sqlite-vec spike verdict, see EvaCache.WikiSchemaStatements).
        //    `context` parses leniently ("true"/"1" = on); anything else is off.
        foreach (var file in EnumerateVaultFiles("wiki", "*.md", SearchOption.TopDirectoryOnly))
        {
            var (fields, body) = Frontmatter.Parse(await File.ReadAllTextAsync(file, ct));
            var id = Frontmatter.Get(fields, "id") ?? Path.GetFileNameWithoutExtension(file);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO wiki_entries(id, title, path, tags, created_at, updated_at,
                    body, context, source, source_context,
                    embedding, embedding_model, embedding_dimensions)
                VALUES ($id, $title, $path, $tags, $created, $updated,
                        $body, $context, $source, $source_context,
                        NULL, 'none', 0);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            AddParam(cmd, "$title", Frontmatter.Get(fields, "title"));
            cmd.Parameters.AddWithValue("$path", ToVaultRelative(file));
            AddParam(cmd, "$tags", Frontmatter.Get(fields, "tags"));
            AddParam(cmd, "$created", Frontmatter.Get(fields, "created_at", "created"));
            AddParam(cmd, "$updated", Frontmatter.Get(fields, "updated_at", "updated"));
            AddParam(cmd, "$body", body);
            cmd.Parameters.AddWithValue("$context",
                IsTruthyFlag(fields, "context") ? 1 : 0);
            AddParam(cmd, "$source", Frontmatter.Get(fields, "source"));
            AddParam(cmd, "$source_context", Frontmatter.Get(fields, "source_context"));
            await cmd.ExecuteNonQueryAsync(ct);
            wikiEntries++;

            var relative = ToVaultRelative(file);
            await SetHashAsync(relative, await File.ReadAllTextAsync(file, ct));
            recordsHashed++;
        }

        foreach (var file in EnumerateVaultFiles("wiki/inbox", "*.md", SearchOption.AllDirectories))
        {
            var (fields, _) = Frontmatter.Parse(await File.ReadAllTextAsync(file, ct));
            var id = Frontmatter.Get(fields, "id") ?? Path.GetFileNameWithoutExtension(file);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO wiki_inbox(id, title, path, source, source_context, confidence,
                    created_at, updated_at)
                VALUES ($id, $title, $path, $source, $context, $conf, $created, $updated);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            AddParam(cmd, "$title", Frontmatter.Get(fields, "title"));
            cmd.Parameters.AddWithValue("$path", ToVaultRelative(file));
            AddParam(cmd, "$source", Frontmatter.Get(fields, "source"));
            AddParam(cmd, "$context", Frontmatter.Get(fields, "source_context"));
            if (TryGetDouble(fields, "confidence", out var conf))
                cmd.Parameters.AddWithValue("$conf", conf);
            else
                cmd.Parameters.AddWithValue("$conf", DBNull.Value);
            AddParam(cmd, "$created", Frontmatter.Get(fields, "created_at", "created"));
            AddParam(cmd, "$updated", Frontmatter.Get(fields, "updated_at", "updated"));
            await cmd.ExecuteNonQueryAsync(ct);
            wikiInbox++;

            var relative = ToVaultRelative(file);
            await SetHashAsync(relative, await File.ReadAllTextAsync(file, ct));
            recordsHashed++;
        }

        // -- requests/<Type>/Data/yyyy/MM/dd/#####/ (Phase 10B, §6.10) ----------------------
        //    The request pipeline mirror: one row per data folder (metadata.json = current
        //    state) + one row per action-NN.md + the hash rows for external-change
        //    detection. Status derivation: the POINTER's location IS the status (§6.10) —
        //    a pointer in 01/02/03 wins; terminal states (no pointer) come from
        //    metadata.json. Data folders without a parseable metadata.json are skipped
        //    (the cache never sinks the vault, §6.7).
        var requestsRoot = Path.Combine(_vault.RootPath, "requests");
        if (Directory.Exists(requestsRoot))
        {
            foreach (var taskTypeDir in Directory.EnumerateDirectories(requestsRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                var taskType = Path.GetFileName(taskTypeDir);

                // Pointer map: requestId → stage status (01→requested, 02→proposed,
                // 03→approved; action pointers map onto their request).
                var pointerStatus = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (folder, status) in new[]
                         {
                             ("01-Requests", "requested"),
                             ("02-AiActionProposals", "proposed"),
                             ("03-ApprovedActions", "approved"),
                         })
                {
                    var pointerDir = Path.Combine(taskTypeDir, "Workflow", folder);
                    if (!Directory.Exists(pointerDir))
                        continue;
                    foreach (var pointer in Directory.EnumerateFiles(pointerDir, "*.ptr"))
                    {
                        var stem = Path.GetFileNameWithoutExtension(pointer);
                        var actionIdx = stem.IndexOf("-action-", StringComparison.Ordinal);
                        if (actionIdx > 0)
                            stem = stem[..actionIdx];
                        if (Eva.Backend.Services.Requests.RequestIds.IsValid(stem))
                            pointerStatus[stem] = status;
                    }
                }

                var dataRoot = Path.Combine(taskTypeDir, "Data");
                if (!Directory.Exists(dataRoot))
                    continue;

                foreach (var dateDir in Directory.EnumerateDirectories(dataRoot).OrderBy(d => d, StringComparer.Ordinal))
                foreach (var monthDir in Directory.EnumerateDirectories(dateDir).OrderBy(d => d, StringComparer.Ordinal))
                foreach (var dayDir in Directory.EnumerateDirectories(monthDir).OrderBy(d => d, StringComparer.Ordinal))
                foreach (var dataFolder in Directory.EnumerateDirectories(dayDir).OrderBy(d => d, StringComparer.Ordinal))
                {
                    // The folder name is the 5-digit SEQUENCE (id[11..]) — the full id
                    // (yyyy-MM-dd-#####) lives in metadata.json, not in the folder name.
                    var folderName = Path.GetFileName(dataFolder);
                    if (folderName.Length != Eva.Backend.Services.Requests.RequestIds.SequenceWidth ||
                        !int.TryParse(folderName, out _))
                        continue;

                    var metadataPath = Path.Combine(dataFolder, "metadata.json");
                    if (!File.Exists(metadataPath))
                        continue;

                    string metadataText;
                    try { metadataText = await File.ReadAllTextAsync(metadataPath, ct); }
                    catch (IOException) { continue; }

                    var relativeFolder = ToVaultRelative(dataFolder);
                    var record = Eva.Backend.Services.Requests.RequestMetadataFile.Parse(
                        metadataText, taskType, relativeFolder);

                    if (record is not null)
                    {
                        // The pointer location is authoritative for non-terminal states
                        // (§6.10); terminal states (no pointer) fall back to metadata.
                        // Keyed by the FULL request id — the pointer map stores ids, the
                        // data-folder name is only the sequence.
                        var status = pointerStatus.GetValueOrDefault(record.Id,
                            record.Status.ToString().ToLowerInvariant());
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = """
                            INSERT OR REPLACE INTO requests(id, task_type, path, external_id, status,
                                priority, subject, created_at, updated_at, source_ref,
                                body, source_kind,
                                todo_due, todo_done, todo_project,
                                todo_att_kind, todo_att_mime, todo_att_size, todo_att_name)
                            VALUES ($id, $taskType, $path, $externalId, $status,
                                    $priority, $subject, $created, $updated, $sourceRef,
                                    $body, $sourceKind,
                                    $todoDue, $todoDone, $todoProject,
                                    $todoAttKind, $todoAttMime, $todoAttSize, $todoAttName);
                            """;
                        cmd.Parameters.AddWithValue("$id", record.Id);
                        cmd.Parameters.AddWithValue("$taskType", taskType);
                        cmd.Parameters.AddWithValue("$path", relativeFolder);
                        AddParam(cmd, "$externalId", record.ExternalId);
                        cmd.Parameters.AddWithValue("$status", status);
                        AddParam(cmd, "$priority", record.Priority);
                        AddParam(cmd, "$subject", record.Subject);
                        cmd.Parameters.AddWithValue("$created",
                            record.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                        cmd.Parameters.AddWithValue("$updated",
                            File.GetLastWriteTimeUtc(metadataPath).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                        AddParam(cmd, "$sourceRef", record.Source.Reference);
                        // Wave 5a: the body rides request.md (the "## Body" section — the
                        // /api/todos list + LIKE q-search read it from the mirror); a
                        // missing/unreadable request.md degrades to NULL (never sinks the row).
                        string? requestBody = null;
                        try
                        {
                            var requestMdPath = Path.Combine(dataFolder, "request.md");
                            if (File.Exists(requestMdPath))
                                requestBody = Eva.Backend.Services.Requests.RequestDescriptionFile
                                    .TryParseBody(await File.ReadAllTextAsync(requestMdPath, ct));
                        }
                        catch (IOException) { /* degrade to NULL — the vault stays authoritative */ }
                        AddParam(cmd, "$body", requestBody);
                        AddParam(cmd, "$sourceKind", record.Source.Kind);
                        AddParam(cmd, "$todoDue", record.TodoDue);
                        cmd.Parameters.AddWithValue("$todoDone",
                            record.TodoDone.HasValue ? (record.TodoDone.Value ? 1L : 0L) : (object)DBNull.Value);
                        AddParam(cmd, "$todoProject", record.TodoProject);
                        AddParam(cmd, "$todoAttKind", record.TodoAttachmentKind);
                        AddParam(cmd, "$todoAttMime", record.TodoAttachmentMimeType);
                        cmd.Parameters.AddWithValue("$todoAttSize",
                            record.TodoAttachmentSizeBytes.HasValue
                                ? record.TodoAttachmentSizeBytes.Value
                                : (object)DBNull.Value);
                        AddParam(cmd, "$todoAttName", record.TodoAttachmentName);
                        await cmd.ExecuteNonQueryAsync(ct);
                        requests++;

                        await SetHashAsync(ToVaultRelative(metadataPath), metadataText);
                        recordsHashed++;

                        foreach (var optional in new[] { "request.md", "proposal.md", "log.jsonl" })
                        {
                            var optionalPath = Path.Combine(dataFolder, optional);
                            if (File.Exists(optionalPath))
                            {
                                await SetHashAsync(ToVaultRelative(optionalPath),
                                    await File.ReadAllTextAsync(optionalPath, ct));
                                recordsHashed++;
                            }
                        }

                        // action-NN.md files (the pipeline actions, §6.10) — only for a
                        // parseable request: request_actions has an FK onto requests(id).
                        foreach (var actionFile in Directory.EnumerateFiles(dataFolder, "action-*.md")
                                     .OrderBy(f => f, StringComparer.Ordinal))
                        {
                            string actionText;
                            try { actionText = await File.ReadAllTextAsync(actionFile, ct); }
                            catch (IOException) { continue; }

                            var action = Eva.Backend.Services.Requests.RequestActionFile.Parse(
                                actionText, Path.GetFileNameWithoutExtension(actionFile));
                            await using var actionCmd = conn.CreateCommand();
                            actionCmd.Transaction = tx;
                            actionCmd.CommandText = """
                                INSERT OR REPLACE INTO request_actions(id, task_type, request_id, skill, status,
                                    summary, approved_at, executed_at, outcome, conversation_id,
                                    selected, removed)
                                VALUES ($id, $taskType, $requestId, $skill, $status,
                                        $summary, $approvedAt, $executedAt, $outcome, $conversationId,
                                        $selected, $removed);
                                """;
                            actionCmd.Parameters.AddWithValue("$id", action.Id);
                            actionCmd.Parameters.AddWithValue("$taskType", taskType);
                            actionCmd.Parameters.AddWithValue("$requestId", record.Id);
                            actionCmd.Parameters.AddWithValue("$skill", action.Skill);
                            actionCmd.Parameters.AddWithValue("$status",
                                Eva.Backend.Services.Requests.RequestVocabulary.ToWire(action.Status));
                            AddParam(actionCmd, "$summary", action.Summary);
                            AddParam(actionCmd, "$approvedAt",
                                action.ApprovedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                            AddParam(actionCmd, "$executedAt",
                                action.ExecutedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
                            AddParam(actionCmd, "$outcome", action.Result);
                            // Wave 5a: the chat-confirm binding rides the action payload.
                            AddParam(actionCmd, "$conversationId",
                                Eva.Backend.Services.Requests.RequestActionPayload
                                    .TryGetContextValue(action.Payload, "conversationId", out var convId)
                                    ? convId
                                    : null);
                            // Wave 12 (v12): the persisted review fields ride the rebuild
                            // too — the cache mirror stays a faithful projection of the
                            // action-NN.md frontmatter (selected/removed).
                            actionCmd.Parameters.AddWithValue("$selected", action.Selected ? 1L : 0L);
                            actionCmd.Parameters.AddWithValue("$removed", action.Removed ? 1L : 0L);
                            await actionCmd.ExecuteNonQueryAsync(ct);
                            requestActions++;

                            await SetHashAsync(ToVaultRelative(actionFile), actionText);
                            recordsHashed++;
                        }
                    }
                    else
                    {
                        _logger.LogWarning("requests: metadata.json in '{Folder}' is unparseable — request skipped", relativeFolder);
                    }
                }
            }
        }

        // -- skills/<Name>/Skill.md (Phase 10C mirror, §6.10) ---------------------------------
        //    The cache mirror of the vault skill contracts — parsed with the SAME
        //    SkillFiles parser the discovery service uses (one format, one source of
        //    truth). Tolerant: an unparseable file or a frontmatter name that disagrees
        //    with the folder is skipped (logged), never aborts the rebuild.
        //    implemented_by is NOT NULL (§6.7) — a Skill.md without one is skipped.
        var skillsRoot = Path.Combine(_vault.RootPath, "skills");
        if (Directory.Exists(skillsRoot))
        {
            foreach (var skillDir in Directory.EnumerateDirectories(skillsRoot).OrderBy(d => d, StringComparer.Ordinal))
            {
                var skillPath = Path.Combine(skillDir, "Skill.md");
                if (!File.Exists(skillPath))
                    continue;

                string skillText;
                try { skillText = await File.ReadAllTextAsync(skillPath, ct); }
                catch (IOException) { continue; }

                var skill = Eva.Backend.Services.Skills.SkillFiles.Parse(
                    skillText, Path.GetFileName(skillDir), ToVaultRelative(skillPath));
                if (skill is not null)
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT OR REPLACE INTO skills(name, path, purpose, when_to_use, task_types, implemented_by)
                        VALUES ($name, $path, $purpose, $whenToUse, $taskTypes, $implementedBy);
                        """;
                    cmd.Parameters.AddWithValue("$name", skill.Name);
                    cmd.Parameters.AddWithValue("$path", skill.Path);
                    AddParam(cmd, "$purpose", skill.Purpose);
                    AddParam(cmd, "$whenToUse", skill.WhenToUse);
                    AddParam(cmd, "$taskTypes",
                        Eva.Backend.Services.Skills.SkillFiles.FormatTaskTypes(skill.TaskTypes));
                    cmd.Parameters.AddWithValue("$implementedBy", skill.ImplementedBy);
                    await cmd.ExecuteNonQueryAsync(ct);
                    skills++;
                }
                else
                {
                    _logger.LogWarning(
                        "skills: '{Folder}/Skill.md' is unparseable or its frontmatter name does not match the folder — skipped",
                        Path.GetFileName(skillDir));
                }

                await SetHashAsync(ToVaultRelative(skillPath), skillText);
                recordsHashed++;
            }
        }

        // (Wave 2b: templates/*.json import is REMOVED — the template system is gone,
        // §5.3 retired. The vault `templates/` folder stays on disk as user data; the
        // cache never mirrors it anymore.)


        // -- settings/settings.json -------------------------------------------------
        var settingsPath = Path.Combine(_vault.RootPath, "settings", "settings.json");
        if (File.Exists(settingsPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(settingsPath, ct));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = """
                            INSERT INTO settings(key, value) VALUES ($key, $value)
                            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                            """;
                        cmd.Parameters.AddWithValue("$key", prop.Name);
                        cmd.Parameters.AddWithValue("$value", prop.Value.ToString());
                        await cmd.ExecuteNonQueryAsync(ct);
                        settingsCount++;
                    }
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "settings.json is not valid JSON — skipped");
            }

            await SetHashAsync("settings/settings.json", await File.ReadAllTextAsync(settingsPath, ct));
            recordsHashed++;
        }

        await tx.CommitAsync(ct);
        _logger.LogInformation(
            "Vault rebuild complete: {Worklog} worklog entries, {Segments} segments, {Todos} todos, " +
            "{TodoActions} todo actions, {Conversations} conversations, {Messages} messages, " +
            "{Transcripts} transcripts, {VoiceProposals} voice proposals, " +
            "{Wiki} wiki entries, {Inbox} inbox, {Requests} requests, {RequestActions} request actions, " +
            "{Skills} skills, {Settings} settings",
            worklogEntries, segments, todos, todoActions, conversations, messages,
            transcripts, voiceProposals, wikiEntries, wikiInbox, requests, requestActions,
            skills, settingsCount);

        return new RebuildResult(worklogEntries, todos, todoActions, conversations, messages,
            wikiEntries, wikiInbox, settingsCount, recordsHashed, transcripts, voiceProposals,
            requests, requestActions, skills);
    }

    /// <summary>
    /// Enumerates a vault subdirectory, yielding NOTHING when the directory is missing
    /// (a vault may legitimately lack e.g. worklog/ or wiki/inbox/ — that is not an error).
    /// </summary>
    private IEnumerable<string> EnumerateVaultFiles(string relative, string pattern, SearchOption option)
    {
        var dir = Path.Combine(_vault.RootPath, relative);
        return Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, pattern, option)
            : Array.Empty<string>();
    }

    private string ToVaultRelative(string fullPath) =>
        Path.GetRelativePath(_vault.RootPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');

    private static void AddParam(Microsoft.Data.Sqlite.SqliteCommand cmd, string name, string? value) =>
        cmd.Parameters.AddWithValue(name, (object?)value ?? DBNull.Value);

    private static string? GetString(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (element.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString();
        }
        return null;
    }

    private static bool TryGetDouble(JsonElement element, string key, out double value)
    {
        value = 0;
        if (element.TryGetProperty(key, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out var d))
            {
                value = d;
                return true;
            }
            if (prop.ValueKind == JsonValueKind.String &&
                double.TryParse(prop.GetString(), System.Globalization.CultureInfo.InvariantCulture, out var sd))
            {
                value = sd;
                return true;
            }
        }
        return false;
    }

    private static bool TryGetDouble(IReadOnlyDictionary<string, string> fields, string key, out double value)
    {
        value = 0;
        if (fields.TryGetValue(key, out var raw) &&
            double.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            value = parsed;
            return true;
        }
        return false;
    }

    private static long? TryGetLong(IReadOnlyDictionary<string, string> fields, string key)
    {
        if (fields.TryGetValue(key, out var raw) &&
            long.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    /// <summary>Lenient truthy parse for boolean-ish frontmatter flags ("true"/"1"/"yes"/"on").</summary>
    private static bool IsTruthyFlag(IReadOnlyDictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var raw) &&
        (raw.Trim() is "true" or "1" ||
         bool.TryParse(raw.Trim(), out var parsed) && parsed);

    private sealed record ConversationFile(
        string? Id,
        string? Provider,
        string? ExternalConversationId,
        string? Title,
        string? CreatedAt,
        List<ConversationMessageFile>? Messages);

    private sealed record ConversationMessageFile(
        string? Id,
        string? Role,
        string? Content,
        string? CreatedAt,
        string? AttachmentJson);
}

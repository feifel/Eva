using Eva.Backend.Services.Todos;

namespace Eva.Backend.Services.Voice;

/// <summary>
/// The transcript-extraction prompt + strict JSON parser for
/// <see cref="VoiceTodoExtractionService"/> (§5.4: "an LLM pass over recent transcripts
/// proposes todo entries"). Same defensive discipline as the todo-action proposal parser
/// (<see cref="Actions.TodoProposalParser"/>): code fences are stripped, every schema
/// deviation raises <see cref="VoiceExtractionException"/> — the caller skips the batch
/// and marks it processed (malformed answers never crash-loop), while provider failures
/// leave the transcripts unextracted for a later retry.
///
/// ONE deliberate difference from the action-proposal parser: an EMPTY proposals list is
/// VALID here — speech that contains no todo must yield zero proposals, not an error.
/// </summary>
public static class VoiceTodoExtractionPrompts
{
    /// <summary>
    /// Machine-readable marker on the first prompt line. <see cref="Llm.MockLlmProvider"/>
    /// dispatches on it to answer extraction requests with a deterministic, transcript-aware
    /// JSON proposal (tests + demos + the QA harness run the whole pipeline without a model,
    /// §13) — ordinary chat turns never contain it, so chat behavior is untouched.
    /// </summary>
    public const string RequestMarker = "EVA-VOICE-TODO-EXTRACTION-REQUEST";

    /// <summary>Per-transcript text budget inside one batch (longer transcripts are cut with an ellipsis).</summary>
    public const int MaxTranscriptCharsInBatch = 1500;

    /// <summary>Upper bound of transcripts per extraction pass (the char budget usually binds first).</summary>
    public const int MaxTranscriptsPerBatch = 20;

    /// <summary>
    /// Builds the extraction request for one batch of transcripts (temperature 0 on the
    /// caller side). Each excerpt is tagged <c>[T&lt;transcript-id&gt;]</c> so the model
    /// can attribute a proposal to its source.
    /// </summary>
    public static string Build(IReadOnlyList<(string TranscriptId, string Text)> batch)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(RequestMarker).Append('\n');
        sb.Append("Extract todo items from these voice-transcript excerpts. A transcript is what the user SAID into the microphone; propose only explicit or clearly implied actionable tasks.\n");
        sb.Append("\n");
        foreach (var (transcriptId, text) in batch)
        {
            sb.Append('[').Append("T").Append(transcriptId).Append("] ").Append(text.ReplaceLineEndings(" ")).Append('\n');
        }
        sb.Append("\n");
        sb.Append("Return ONLY a JSON object (no commentary, no code fence):\n");
        sb.Append("{\"proposals\":[{\"title\":\"<short actionable title>\",\"notes\":\"<optional context>\",\"due\":\"<optional ISO date YYYY-MM-DD>\"}]}\n");
        sb.Append("\n");
        sb.Append("Rules:\n");
        sb.Append("- an empty proposals list [] is a VALID answer when the speech contains no todo.\n");
        sb.Append("- titles are short, actionable and self-contained (max 2000 characters).\n");
        sb.Append("- notes are optional additional context (max 8000 characters).\n");
        sb.Append("- due is optional; use YYYY-MM-DD only when the user named a date or deadline.\n");
        sb.Append("- never invent tasks that are not grounded in the transcripts.\n");
        return sb.ToString();
    }
}

/// <summary>Raised on ANY schema violation of an extraction answer → the batch is skipped + logged.</summary>
public sealed class VoiceExtractionException(string message) : Exception(message);

/// <summary>One extracted todo proposal (the strict-JSON shape of the extraction answer).</summary>
/// <param name="Due">Normalized ISO date (yyyy-MM-dd) or null.</param>
public sealed record VoiceProposalDraft(string Title, string? Notes, string? Due);

/// <summary>
/// Strict parser for the extraction JSON answer. Throws <see cref="VoiceExtractionException"/>
/// on any schema violation. An empty <c>proposals</c> array is valid (zero proposals).
/// </summary>
public static class VoiceTodoExtractionParser
{
    public static IReadOnlyList<VoiceProposalDraft> Parse(string content)
    {
        var text = Eva.Backend.Services.Vision.VisionResponseParser.StripCodeFence(content);

        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(text);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new VoiceExtractionException($"extraction model did not return a JSON object: {Snippet(ex.Message)}");
        }

        if (root is not System.Text.Json.Nodes.JsonObject obj ||
            obj["proposals"] is not System.Text.Json.Nodes.JsonArray proposals)
            throw new VoiceExtractionException(
                "extraction model returned a shape other than {\"proposals\": [...]}");

        var result = new List<VoiceProposalDraft>();
        foreach (var node in proposals.OfType<System.Text.Json.Nodes.JsonNode>())
        {
            if (node is not System.Text.Json.Nodes.JsonObject entry)
                throw new VoiceExtractionException("an extraction entry is not a JSON object");

            result.Add(ParseEntry(entry));
        }
        return result;
    }

    private static VoiceProposalDraft ParseEntry(System.Text.Json.Nodes.JsonObject entry)
    {
        // -- title (required, non-empty, capped) -------------------------------------------
        if (entry["title"] is not System.Text.Json.Nodes.JsonValue titleNode ||
            !titleNode.TryGetValue<string>(out var titleRaw) ||
            string.IsNullOrWhiteSpace(titleRaw))
            throw new VoiceExtractionException("an extraction entry is missing a non-empty title");
        titleRaw = titleRaw.Trim();
        // Review10E: cap instead of reject — one oversized title must not discard the
        // WHOLE batch (the service's batch-level strict parse would otherwise skip every
        // good draft of the tick). Same defect class as the collector capping fix: cap
        // and file, never fail forever; the ellipsis fits INSIDE the limit.
        if (titleRaw.Length > TodoLimits.MaxTitleLength)
            titleRaw = string.Concat(titleRaw.AsSpan(0, TodoLimits.MaxTitleLength - 1), "…");

        // -- notes (optional, string or null, capped) ---------------------------------------
        string? notes = null;
        if (entry["notes"] is { } notesNode && notesNode is not null)
        {
            if (notesNode is not System.Text.Json.Nodes.JsonValue notesValue ||
                !notesValue.TryGetValue<string>(out var notesRaw))
                throw new VoiceExtractionException("an extraction notes field must be a string or null");
            notes = string.IsNullOrWhiteSpace(notesRaw) ? null : notesRaw.Trim();
            if (notes is { Length: > 4 } && notes.Length > TodoLimits.MaxBodyLength)
                throw new VoiceExtractionException("an extraction notes field exceeds the size limit");
        }

        // -- due (optional, ISO date via the shared normalizer) ------------------------------
        string? due = null;
        if (entry["due"] is { } dueNode && dueNode is not null)
        {
            if (dueNode is not System.Text.Json.Nodes.JsonValue dueValue ||
                !dueValue.TryGetValue<string>(out var dueRaw))
                throw new VoiceExtractionException("an extraction due field must be a string or null");
            try
            {
                due = TodoVocabulary.NormalizeDue(dueRaw);
            }
            catch (ArgumentException ex)
            {
                throw new VoiceExtractionException($"an extraction due field is invalid: {ex.Message}");
            }
        }

        return new VoiceProposalDraft(titleRaw, notes, due);
    }

    private static string Snippet(string s)
    {
        s = s.Trim();
        return s.Length <= 200 ? s : string.Concat(s.AsSpan(0, 200), "…");
    }
}

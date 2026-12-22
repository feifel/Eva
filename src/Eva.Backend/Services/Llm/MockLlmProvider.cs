using System.Runtime.CompilerServices;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Voice;
using Eva.Backend.Services.Wiki;

namespace Eva.Backend.Services.Llm;

/// <summary>
/// Deterministic mock LLM — echo + "mock" marker. Everything (tests, UI development,
/// demos) runs without models or cloud services (binding rule, MockProvider-first).
///
/// Todo-proposal requests (the <see cref="TodoProposalPrompts.RequestMarker"/> line
/// that <see cref="Todos.TodoProposalService"/> puts on every proposal prompt) get a
/// VALID, todo-aware JSON proposal instead of the echo — so the whole proposal
/// pipeline (strict parse → validate → attach) is exercised end-to-end without a
/// model (§13). Voice transcript-extraction requests
/// (<see cref="Voice.VoiceTodoExtractionPrompts.RequestMarker"/>, Phase 5 Unit 2) get a
/// deterministic transcript-derived todo proposal the same way. The markers never occur
/// in ordinary chat text, so chat behavior is byte-for-byte unchanged.
/// </summary>
public sealed class MockLlmProvider : ILlmProvider
{
    public LlmProviderInfo Info { get; } = new(
        Id: "mock",
        DisplayName: "Mock LLM",
        Models: ["mock-1"],
        SupportsStreaming: true,
        SupportsVision: false,
        IsLocal: true);

    public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        var text = Echo(request);
        return Task.FromResult(new LlmResponse(
            Text: text,
            ProviderId: Info.Id,
            ModelId: Info.Models[0],
            FinishReason: "stop",
            CreatedAt: DateTimeOffset.UtcNow));
    }

    public async IAsyncEnumerable<LlmChunk> StreamAsync(
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var text = Echo(request);
        // Deterministic chunking: split into words so streaming consumers see >1 chunk.
        var words = text.Split(' ');
        for (var i = 0; i < words.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var piece = i == 0 ? words[i] : " " + words[i];
            var isFinal = i == words.Length - 1;
            yield return new LlmChunk(piece, IsFinal: isFinal, FinishReason: isFinal ? "stop" : null);
            await Task.Yield();
        }
    }

    private static string Echo(LlmRequest request)
    {
        var lastUser = request.Messages.LastOrDefault(m => m.Role == "user")?.Content
                       ?? request.Messages.LastOrDefault()?.Content
                       ?? string.Empty;

        // Voice transcript-extraction requests (§5.4, Phase 5 Unit 2): deterministic,
        // transcript-aware todo proposals — checked BEFORE the action-proposal marker so
        // the two marker families can never cross-dispatch.
        if (lastUser.Contains(VoiceTodoExtractionPrompts.RequestMarker, StringComparison.Ordinal))
            return BuildVoiceTodoProposal(lastUser);

        // Wiki draft requests (§5.5 tab 4 / template 3, Phase 6 Unit 1): a
        // deterministic, wiki-draft-parseable JSON answer — the whole template-3
        // pipeline (strict parse → inbox proposal → preview) runs without a model.
        if (lastUser.Contains(WikiDraftPrompts.RequestMarker, StringComparison.Ordinal))
            return BuildWikiDraft(lastUser);

        // Proposal requests: deterministic, todo-aware JSON (never the echo — the
        // proposal parser would reject it and everything would fall back, hiding the
        // mock path from tests).
        if (lastUser.Contains(TodoProposalPrompts.RequestMarker, StringComparison.Ordinal))
            return BuildTodoProposal(lastUser);

        return $"mock: {lastUser}".Trim();
    }

    /// <summary>
    /// Parses the structured <c>todo.*</c> lines out of the proposal prompt and answers
    /// with the same shape a real provider must: due date → <c>todo.schedule_reminder</c>
    /// (09:00 UTC, mirroring the fallback convention), else <c>text.copy</c>. The "Mock:"
    /// title prefix keeps mock-path proposals distinguishable from fallback ones in
    /// tests. ANY parsing surprise degrades to a generic-but-VALID proposal — the mock
    /// must never emit malformed JSON.
    /// </summary>
    private static string BuildTodoProposal(string prompt)
    {
        try
        {
            var title = ExtractValue(prompt, "todo.title:");
            var due = ExtractValue(prompt, "todo.due:");

            if (due is not null && due != "-" &&
                DateOnly.TryParse(due, System.Globalization.CultureInfo.InvariantCulture, out var dueDate))
            {
                var dueAt = new DateTimeOffset(dueDate.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero);
                return System.Text.Json.JsonSerializer.Serialize(new
                {
                    proposals = new[]
                    {
                        new
                        {
                            handler = ActionHandlerIds.TodoScheduleReminder,
                            title = $"Mock: remind me about '{title ?? "the todo"}'",
                            context = new { dueAt = dueAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture) },
                        },
                    },
                });
            }

            return System.Text.Json.JsonSerializer.Serialize(new
            {
                proposals = new[]
                {
                    new
                    {
                        handler = ActionHandlerIds.TextCopy,
                        title = $"Mock: copy '{title ?? "the todo"}'",
                        context = new { text = title ?? "mock copy text" },
                    },
                },
            });
        }
        catch (Exception)
        {
            // Last resort: a generic but schema-valid proposal.
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                proposals = new[]
                {
                    new
                    {
                        handler = ActionHandlerIds.TextCopy,
                        title = "Mock: copy the todo",
                        context = new { text = "mock copy text" },
                    },
                },
            });
        }
    }

    private static string? ExtractValue(string prompt, string key)
    {
        foreach (var line in prompt.Split('\n'))
        {
            if (line.StartsWith(key, StringComparison.Ordinal))
            {
                var value = line[key.Length..].Trim();
                return value.Length == 0 ? null : value;
            }
        }
        return null;
    }

    /// <summary>
    /// Builds the deterministic answer to a voice transcript-extraction request
    /// (<see cref="Voice.VoiceTodoExtractionPrompts.RequestMarker"/>): the first
    /// transcript excerpt's opening words become a "Mock:"-prefixed todo title, so the
    /// whole extraction pipeline (parse → dedupe → propose → accept) is exercised
    /// end-to-end without a model (§13). ANY parsing surprise degrades to a generic but
    /// schema-valid proposal — the mock must never emit malformed JSON.
    /// </summary>
    private static string BuildVoiceTodoProposal(string prompt)
    {
        try
        {
            // Excerpt lines look like "[T<transcript-id>] <text>".
            foreach (var line in prompt.Split('\n'))
            {
                if (!line.StartsWith("[T", StringComparison.Ordinal))
                    continue;
                var bracket = line.IndexOf(']');
                if (bracket < 0 || bracket + 2 >= line.Length)
                    continue;
                var text = line[(bracket + 2)..].Trim();
                if (text.Length == 0)
                    continue;

                // First ~80 chars, cut at the last space — a readable deterministic title.
                var budget = Math.Min(80, text.Length);
                var cut = text.AsSpan(0, budget);
                var lastSpace = cut.LastIndexOf(' ');
                if (lastSpace > 20)
                    cut = cut[..lastSpace];
                var title = "Mock: " + cut.ToString().TrimEnd(',', ';', ':');
                return System.Text.Json.JsonSerializer.Serialize(new
                {
                    proposals = new[]
                    {
                        new
                        {
                            title,
                            notes = "Mock note — derived from the voice transcript (deterministic mock path).",
                        },
                    },
                });
            }
        }
        catch (Exception)
        {
            // fall through to the generic proposal
        }

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            proposals = new[]
            {
                new
                {
                    title = "Mock: review the voice transcript",
                    notes = "Mock note — no transcript excerpt found (deterministic mock path).",
                },
            },
        });
    }

    /// <summary>
    /// Builds the deterministic answer to a wiki draft request
    /// (<see cref="Wiki.WikiDraftPrompts.RequestMarker"/>): the "User request:" line of
    /// the prompt becomes a "Mock:"-prefixed title and a deterministic body, so the
    /// whole template-3 pipeline (strict parse → inbox proposal → preview) is exercised
    /// end-to-end without a model (§13). ANY parsing surprise degrades to a generic but
    /// schema-valid draft — the mock must never emit malformed JSON.
    /// </summary>
    private static string BuildWikiDraft(string prompt)
    {
        try
        {
            const string key = "User request: ";
            string? topic = null;
            foreach (var line in prompt.Split('\n'))
            {
                if (line.StartsWith(key, StringComparison.Ordinal))
                {
                    topic = line[key.Length..].Trim();
                    break;
                }
            }

            if (string.IsNullOrEmpty(topic))
                topic = "the attached context";

            // First ~80 chars, cut at the last space — a readable deterministic title.
            var budget = Math.Min(80, topic.Length);
            var cut = topic.AsSpan(0, budget);
            var lastSpace = cut.LastIndexOf(' ');
            if (lastSpace > 20)
                cut = cut[..lastSpace];
            var title = "Mock: " + cut.ToString().TrimEnd(',', ';', ':');

            return System.Text.Json.JsonSerializer.Serialize(new
            {
                title,
                tags = new[] { "mock" },
                body = $"Mock wiki body for: {topic}\n\n" +
                       "Deterministic mock answer — the template-3 pipeline (strict parse → " +
                       "inbox proposal → preview) ran without a model (§13).",
            });
        }
        catch (Exception)
        {
            // Last resort: a generic but schema-valid draft.
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                title = "Mock: wiki draft",
                tags = Array.Empty<string>(),
                body = "Mock wiki body — no user request found (deterministic mock path).",
            });
        }
    }
}

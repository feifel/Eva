using System.Runtime.CompilerServices;
using System.Text;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Skills;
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
/// deterministic transcript-derived todo proposal the same way. Request proposal
/// requests (<see cref="Requests.RequestProposalPrompts.RequestMarker"/>, Phase 10C —
/// the §6.10 Proposer) get a deterministic, skill-contract-valid proposal the same way,
/// so the full pipeline (prompt → parse → validate → transition) runs without a model.
/// The markers never occur in ordinary chat text, so chat behavior is byte-for-byte
/// unchanged.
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

        // Request proposal requests (§6.10 Proposer, Phase 10C): a deterministic,
        // contract-valid JSON answer — the whole proposer chain (prompt assembly →
        // strict parse → skill-contract validation → transition) runs without a model.
        if (lastUser.Contains(RequestProposalPrompts.RequestMarker, StringComparison.Ordinal))
            return BuildRequestProposal(lastUser);

        // WorkLogSubmission cleanup requests (Wave 6, §16 "proposal.md = AI cleanup"):
        // a deterministic, formatting-only rewrite of the worklog section — so the whole
        // cleanup leg (prompt → provider → proposal.md) runs without a model (§13).
        // Honest by construction: the same trim/blank-collapse pass as the refiner —
        // it never fabricates words. A malformed prompt (no worklog tags) degrades to
        // the raw prompt text minus the marker line — never an empty proposal.
        if (lastUser.Contains(WorkLogSubmissionPrompts.CleanupMarker, StringComparison.Ordinal))
        {
            var worklog = WorkLogSubmissionPrompts.ExtractWorklog(lastUser);
            return worklog is not null
                ? Refine(worklog)
                : Refine(lastUser[WorkLogSubmissionPrompts.CleanupMarker.Length..]);
        }

        // Proposal requests: deterministic, todo-aware JSON (never the echo — the
        // proposal parser would reject it and everything would fall back, hiding the
        // mock path from tests).
        if (lastUser.Contains(TodoProposalPrompts.RequestMarker, StringComparison.Ordinal))
            return BuildTodoProposal(lastUser);

        // Refine requests (§5.2 ▾ "Refine the prompt text with AI", Wave 4-prep):
        // deterministic formatting-only rewrite — trim every line, drop blank lines —
        // so the whole refine leg (prompt → provider → outcome shaping) runs without
        // a model (§13). The text is unchanged when it is already clean; the
        // endpoint's `refined` flag still distinguishes the mock success path from
        // the service-level fallback.
        if (lastUser.Contains(PromptRefinePrompts.RequestMarker, StringComparison.Ordinal))
            return Refine(PromptRefinePrompts.Extract(lastUser) ?? lastUser);

        return $"mock: {lastUser}".Trim();
    }

    /// <summary>The mock refiner: deterministic formatting pass — trim every line,
    /// drop blank lines (each kept line already ends with '\n', so a blank would
    /// otherwise survive as an extra separator) — honest, observable, never
    /// fabricates words.</summary>
    private static string Refine(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
                continue; // blank lines collapse — no extra separator needed
            sb.Append(line).Append('\n');
        }

        return sb.ToString().Trim();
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

    /// <summary>
    /// Builds the deterministic answer to a request proposal request
    /// (<see cref="RequestProposalPrompts.RequestMarker"/>, §6.10): a
    /// <c>todo.create</c> action whose summary carries the request subject — or the
    /// first discovered skill when todo.create is absent — so the FULL proposer chain
    /// (prompt → parse → skill-contract validation → proposal.md/action stubs →
    /// pointer 01 → 02) runs without a model (§13). The skill is picked from the
    /// prompt's <c>available-skill:</c> lines, so the answer always passes the
    /// discovered-skill validation; ANY parsing surprise degrades to a generic but
    /// contract-valid answer — the mock must never emit malformed JSON.
    /// </summary>
    private static string BuildRequestProposal(string prompt)
    {
        try
        {
            var subject = ExtractValue(prompt, "request.subject:");

            var skills = new List<string>();
            foreach (var line in prompt.Split('\n'))
            {
                if (!line.StartsWith(RequestProposalPrompts.AvailableSkillLine, StringComparison.Ordinal))
                    continue;
                var name = line[RequestProposalPrompts.AvailableSkillLine.Length..].Trim();
                if (name.Length > 0 && !skills.Contains(name, StringComparer.Ordinal))
                    skills.Add(name);
            }

            string skill;
            if (skills.Contains("todo.create", StringComparer.Ordinal))
            {
                skill = "todo.create";
            }
            else if (skills.Count > 0)
            {
                skill = skills[0];
            }
            else
            {
                // No discovered skill listed — NoAction is the honest answer; a vault
                // without NoAction fails validation on the proposer side (correctly).
                skill = SkillRecord.NoActionName;
            }

            var summary = skill == SkillRecord.NoActionName
                ? $"Mock: no action needed for '{TruncateSubject(subject)}'"
                : $"Mock: follow up on '{TruncateSubject(subject)}'";

            return System.Text.Json.JsonSerializer.Serialize(new
            {
                actions = new[]
                {
                    new
                    {
                        skill,
                        summary,
                        payload = "",
                    },
                },
            });
        }
        catch (Exception)
        {
            // Last resort: a generic but contract-valid answer.
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                actions = new[]
                {
                    new
                    {
                        skill = SkillRecord.NoActionName,
                        summary = "Mock: review the request",
                        payload = "",
                    },
                },
            });
        }
    }

    /// <summary>First ~80 chars of the subject, cut at the last space — a readable deterministic summary.</summary>
    private static string TruncateSubject(string? subject)
    {
        var text = string.IsNullOrWhiteSpace(subject) ? "the request" : subject.Trim();
        var budget = Math.Min(80, text.Length);
        var cut = text.AsSpan(0, budget);
        var lastSpace = cut.LastIndexOf(' ');
        if (lastSpace > 20)
            cut = cut[..lastSpace];
        return cut.ToString().TrimEnd(',', ';', ':');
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

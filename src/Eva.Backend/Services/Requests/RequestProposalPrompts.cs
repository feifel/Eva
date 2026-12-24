using System.Text;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Skills;
using Eva.Backend.Services.Vision;

namespace Eva.Backend.Services.Requests;

/// <summary>
/// The proposal prompt + strict JSON parser for <see cref="RequestProposerService"/> —
/// the same defensive-parser discipline as <see cref="TodoProposalPrompts"/>: code
/// fences are stripped, EVERY deviation from the skill contract (non-JSON, missing
/// keys, unknown skill, task-type mismatch, unresolvable implementedBy, oversized
/// fields) raises <see cref="ProposalException"/> and the caller takes the retry path
/// (§6.10: LLM output is untrusted — never blindly persisted, §9).
///
/// The prompt is assembled from THREE vault sources (§6.10): the global policy
/// (<c>Agents.md</c>), the task-type-filtered <c>Skill.md</c> contracts (discovery) and
/// the request itself (<c>request.md</c> + metadata). The request body is user/adapter
/// data — it rides the prompt as quoted content and can never change the output
/// contract; validation happens after the parse, not inside it.
/// </summary>
public static class RequestProposalPrompts
{
    /// <summary>
    /// Machine-readable marker on the first prompt line. <see cref="Llm.MockLlmProvider"/>
    /// dispatches on it to answer proposal requests with a deterministic, contract-valid
    /// JSON answer (the full chain runs without a model, §13) — ordinary chat turns never
    /// contain it, so chat behavior is untouched.
    /// </summary>
    public const string RequestMarker = "EVA-REQUEST-PROPOSAL";

    /// <summary>
    /// The per-skill machine line the mock extracts (<c>available-skill: &lt;name&gt;</c>).
    /// Distinct from the JSON contract's <c>"skill"</c> key, so the two can never collide.
    /// </summary>
    public const string AvailableSkillLine = "available-skill: ";

    // -- prompt budget (§8: bounded prompts; review 10C-MINOR-1) ------------------------------------
    //    Every component is capped so the total stays under MaxPromptChars with room to
    //    spare; the request markdown (the only unbounded user/adapter input) gets the
    //    REMAINING budget dynamically. Precedent: VoiceTodoExtractionPrompts caps its
    //    batch the same way.

    /// <summary>Hard cap for one assembled proposal prompt (chars).</summary>
    public const int MaxPromptChars = 128 * 1024;

    /// <summary>Cap for the <c>Agents.md</c> policy block (chars).</summary>
    public const int MaxAgentsMdChars = 16 * 1024;

    /// <summary>Cap for the request markdown body (chars) — also bounded by the remaining prompt budget.</summary>
    public const int MaxRequestMarkdownChars = 32 * 1024;

    /// <summary>Cap for ONE skill's block in the prompt (chars).</summary>
    public const int MaxSkillCharsInPrompt = 4 * 1024;

    /// <summary>Top-N skills per prompt (discovery order is deterministic: folder-name ordinal).</summary>
    public const int MaxSkillsInPrompt = 16;

    /// <summary>Appended to every truncated component — an explicit, greppable marker.</summary>
    public const string TruncationMarker = "…[truncated]";

    /// <summary>Builds the proposal request for one request (temperature 0 on the caller side).</summary>
    public static string Build(
        string taskType,
        string agentsMd,
        IReadOnlyList<SkillRecord> skills,
        RequestRecord request,
        string? requestMarkdown)
    {
        var sb = new StringBuilder();
        sb.Append(RequestMarker).Append('\n');

        if (!string.IsNullOrWhiteSpace(agentsMd))
        {
            sb.Append("\n<policy>\n").Append(Truncate(agentsMd.Trim(), MaxAgentsMdChars)).Append("\n</policy>\n");
        }

        sb.Append("\n## Available skills for task type '").Append(taskType).Append("'\n");
        var skillsIncluded = 0;
        foreach (var skill in skills)
        {
            if (skillsIncluded >= MaxSkillsInPrompt)
            {
                sb.Append("\n(").Append(skills.Count - skillsIncluded)
                  .Append(" further skills omitted — prompt budget)\n");
                break;
            }
            sb.Append(Truncate(BuildSkillBlock(skill), MaxSkillCharsInPrompt));
            skillsIncluded++;
        }

        // The request header is fixed-size; the markdown body gets the REMAINING budget
        // (capped at MaxRequestMarkdownChars) so the assembled prompt never exceeds
        // MaxPromptChars — the output contract below stays intact.
        var requestHeader = new StringBuilder();
        requestHeader.Append("\n## Request\n");
        requestHeader.Append("request.id: ").Append(request.Id).Append('\n');
        requestHeader.Append("request.taskType: ").Append(request.TaskType).Append('\n');
        requestHeader.Append("request.subject: ").Append(request.Subject).Append('\n');
        requestHeader.Append("request.priority: ").Append(request.Priority).Append('\n');
        if (request.Participants.Count > 0)
            requestHeader.Append("request.from: ").Append(string.Join(", ", request.Participants)).Append('\n');
        requestHeader.Append("request.receivedAt: ")
          .Append(request.CreatedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture))
          .Append('\n');

        var outputSection = "\n## Output\n" +
            "Return ONLY a JSON object (no commentary, no code fence):\n" +
            "{\"actions\":[{\"skill\":\"<name>\",\"summary\":\"<short imperative>\",\"payload\":\"<YAML or empty>\"}]}\n" +
            "\nRules:\n" +
            "- skill must be the exact name of one of the available-skill values above.\n" +
            $"- at least 1 action, at most {RequestLimits.MaxActions}; prefer the NoAction skill when unsure.\n" +
            $"- summary is one short line (max {RequestLimits.MaxSummaryLength} characters).\n" +
            $"- payload follows the skill's Input contract (YAML text, max {RequestLimits.MaxPayloadLength} characters; empty string when the skill needs no payload).\n";

        sb.Append(requestHeader);
        // fixedChars covers everything EXCEPT the markdown body; the two surrounding
        // newlines are accounted for so the assembled prompt never exceeds the budget.
        var fixedChars = sb.Length + outputSection.Length + 2;
        var markdownBudget = Math.Min(
            MaxRequestMarkdownChars,
            MaxPromptChars - fixedChars - 2);
        if (!string.IsNullOrWhiteSpace(requestMarkdown) && markdownBudget > TruncationMarker.Length)
        {
            sb.Append('\n').Append(Truncate(requestMarkdown.Trim(), markdownBudget)).Append('\n');
        }
        sb.Append(outputSection);
        return sb.ToString();
    }

    /// <summary>One skill's prompt block: machine line + purpose/whenToUse/taskTypes/implementedBy + sections.</summary>
    private static string BuildSkillBlock(SkillRecord skill)
    {
        var sb = new StringBuilder();
        sb.Append('\n').Append("### Skill: ").Append(skill.Name).Append('\n');
        sb.Append(AvailableSkillLine).Append(skill.Name).Append('\n');
        sb.Append("purpose: ").Append(skill.Purpose).Append('\n');
        sb.Append("whenToUse: ").Append(skill.WhenToUse).Append('\n');
        sb.Append("taskTypes: ").Append(SkillFiles.FormatTaskTypes(skill.TaskTypes)).Append('\n');
        sb.Append("implementedBy: ").Append(skill.ImplementedBy).Append('\n');
        AppendSection(sb, "Input contract", skill.InputContract);
        AppendSection(sb, "Validation rules", skill.ValidationRules);
        AppendSection(sb, "Safety", skill.Safety);
        return sb.ToString();
    }

    /// <summary>Truncates to <paramref name="maxChars"/> including the marker (never exceeds the cap).</summary>
    private static string Truncate(string text, int maxChars)
    {
        maxChars = Math.Max(0, maxChars);
        if (text.Length <= maxChars)
            return text;
        if (maxChars <= TruncationMarker.Length)
            return TruncationMarker[..maxChars];
        return text[..(maxChars - TruncationMarker.Length)].TrimEnd() + TruncationMarker;
    }

    private static void AppendSection(StringBuilder sb, string name, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        sb.Append(name).Append(":\n").Append(text.Trim()).Append('\n');
    }
}

/// <summary>
/// Strict parser for the proposal JSON. Throws <see cref="ProposalException"/> on ANY
/// contract violation — the caller (RequestProposerService) turns that into the retry
/// path (pointer stays in 01, <c>proposal.failed</c> logged, quarantine after N).
/// </summary>
public static class RequestProposalParser
{
    /// <summary>
    /// Parses + validates the LLM answer against the DISCOVERED skills: every proposed
    /// skill must be one of <paramref name="skills"/> (exact name), must apply to
    /// <paramref name="taskType"/>, and must have a resolvable <c>implementedBy</c>
    /// (registered handler id or the NoAction sentinel).
    /// </summary>
    public static IReadOnlyList<ProposeActionInput> Parse(
        string content, string taskType, IReadOnlyList<SkillRecord> skills)
    {
        var text = VisionResponseParser.StripCodeFence(content);

        System.Text.Json.Nodes.JsonNode? root;
        try
        {
            root = System.Text.Json.Nodes.JsonNode.Parse(text);
        }
        catch (Exception ex)
        {
            throw new ProposalException($"proposal answer is not valid JSON: {ex.Message}");
        }
        if (root is not System.Text.Json.Nodes.JsonObject obj)
            throw new ProposalException("proposal answer must be a JSON object");

        if (obj["actions"] is not System.Text.Json.Nodes.JsonArray actionsNode)
            throw new ProposalException("proposal answer must carry an 'actions' array");
        if (actionsNode.Count == 0)
            throw new ProposalException("proposal answer must propose at least one action (use NoAction when nothing fits)");
        if (actionsNode.Count > RequestLimits.MaxActions)
            throw new ProposalException($"proposal answer has {actionsNode.Count} actions (max {RequestLimits.MaxActions})");

        var result = new List<ProposeActionInput>(actionsNode.Count);
        foreach (var node in actionsNode)
        {
            if (node is not System.Text.Json.Nodes.JsonObject action)
                throw new ProposalException("every action must be a JSON object");

            var skillName = GetString(action, "skill");
            if (string.IsNullOrWhiteSpace(skillName))
                throw new ProposalException("every action needs a non-empty 'skill'");
            skillName = skillName.Trim();

            var skill = skills.FirstOrDefault(s =>
                string.Equals(s.Name, skillName, StringComparison.Ordinal));
            if (skill is null)
                throw new ProposalException(
                    $"unknown skill '{skillName}' — propose only the discovered skills " +
                    $"({string.Join(", ", skills.Select(s => s.Name))})");

            if (!skill.AppliesTo(taskType))
                throw new ProposalException(
                    $"skill '{skillName}' does not apply to task type '{taskType}'");

            if (!skill.HasResolvableImplementation)
                throw new ProposalException(
                    $"skill '{skillName}' declares implementedBy '{skill.ImplementedBy}' which " +
                    "is not a registered handler — the executor could not resolve it");

            var summary = GetString(action, "summary");
            if (string.IsNullOrWhiteSpace(summary))
                throw new ProposalException($"action '{skillName}' needs a non-empty 'summary'");
            // One-line normalization (review 10C-MINOR-2): a multi-line summary would
            // inject REAL sections into action-NN.md on re-parse (the format is
            // heading-delimited). Collapse CR/LF to spaces instead of rejecting —
            // see RequestText for the rationale (retry budget > formatting quirk).
            summary = RequestText.OneLine(summary);
            if (summary.Length == 0)
                throw new ProposalException($"action '{skillName}' summary is blank after normalization");
            if (summary.Length > RequestLimits.MaxSummaryLength)
                throw new ProposalException(
                    $"action '{skillName}' summary exceeds {RequestLimits.MaxSummaryLength} characters");

            // payload: optional STRING (never a nested object/array — the durable file
            // format is a fenced YAML block, so a structured payload is a contract
            // violation, not something to coerce).
            string? payload = null;
            if (action.TryGetPropertyValue("payload", out var payloadNode) &&
                payloadNode is not null)
            {
                if (payloadNode is not System.Text.Json.Nodes.JsonValue valueNode ||
                    valueNode.GetValueKind() is not (System.Text.Json.JsonValueKind.String or System.Text.Json.JsonValueKind.Null))
                    throw new ProposalException(
                        $"action '{skillName}' payload must be a string (YAML text) or empty");
                payload = valueNode.GetValueKind() == System.Text.Json.JsonValueKind.String
                    ? valueNode.GetValue<string>()
                    : null;
                if (payload is { Length: > RequestLimits.MaxPayloadLength })
                    throw new ProposalException(
                        $"action '{skillName}' payload exceeds {RequestLimits.MaxPayloadLength} characters");
                if (string.IsNullOrWhiteSpace(payload))
                    payload = null;
            }

            result.Add(new ProposeActionInput(skillName, summary, payload));
        }

        return result;
    }

    private static string? GetString(System.Text.Json.Nodes.JsonObject obj, string key) =>
        obj.TryGetPropertyValue(key, out var node) && node is System.Text.Json.Nodes.JsonValue value &&
        value.GetValueKind() == System.Text.Json.JsonValueKind.String
            ? value.GetValue<string>()
            : null;
}

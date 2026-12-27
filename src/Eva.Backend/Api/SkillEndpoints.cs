using Eva.Backend.Services.Skills;

namespace Eva.Backend.Api;

/// <summary>
/// Skill-definition API (Wave 12, SPECS §6.10 "Machine-readable field schema"):
/// <c>GET /api/skills?taskType=&lt;Type&gt;</c> returns the APPLICABLE skill definitions
/// (the <c>taskTypes</c> list incl. the <c>[*]</c> wildcard), <c>GET /api/skills/{name}</c>
/// one definition. Each definition carries the machine-readable field schema
/// (<see cref="SkillSchemaResolver.Resolve"/> — the vault file's <c>## Field schema</c>,
/// falling back to the <see cref="SkillDefaults"/> code defaults BY NAME for built-ins)
/// so the ReviewApp's action dropdown + typed fields render from one source.
/// Read-only — no vault writes, no SSE. Error shape: <c>{ "error": "..." }</c>.
/// </summary>
public static class SkillEndpoints
{
    public static IEndpointRouteBuilder MapSkillEndpoints(this RouteGroupBuilder api)
    {
        // -- applicable definitions (taskType filter) -------------------------------------------------
        api.MapGet("/skills", async (
            string? taskType,
            SkillDiscoveryService discovery,
            CancellationToken ct) =>
        {
            string? validatedTaskType = null;
            if (!string.IsNullOrWhiteSpace(taskType))
            {
                try
                {
                    validatedTaskType = Services.Requests.TaskTypeNames.EnsureValid(taskType);
                }
                catch (ArgumentException ex)
                {
                    return Results.BadRequest(new { error = ex.Message });
                }
            }

            var skills = validatedTaskType is null
                ? await discovery.DiscoverAsync(ct)
                : await discovery.ForTaskTypeAsync(validatedTaskType, ct);
            return Results.Json(skills.Select(ToDefinitionDto).ToList());
        });

        // -- one definition --------------------------------------------------------------------------------
        api.MapGet("/skills/{name}", async (
            string name,
            SkillDiscoveryService discovery,
            CancellationToken ct) =>
        {
            if (!SkillNames.IsValid(name))
                return Results.BadRequest(new { error = $"'{name}' is not a valid skill name" });

            var skill = await discovery.FindAsync(name, ct);
            return skill is null
                ? Results.NotFound(new { error = $"skill '{name}' not found" })
                : Results.Json(ToDefinitionDto(skill));
        });

        return api;
    }

    private static SkillDefinitionDto ToDefinitionDto(SkillRecord skill) => new(
        skill.Name,
        skill.Purpose,
        skill.WhenToUse,
        skill.TaskTypes,
        skill.ImplementedBy,
        SkillSchemaResolver.Resolve(skill)?
            .Select(f => new SkillFieldDefinitionDto(
                f.Key, f.Label, f.Type, f.Required, f.MaxLength, f.Default, f.Allowed, f.Hint))
            .ToList());
}

/// <summary>GET /api/skills list item / GET /api/skills/{name} — one skill definition
/// with its EFFECTIVE field schema (vault file first, code defaults by name for
/// built-ins; null when the skill carries no schema — free-form payloads).</summary>
public sealed record SkillDefinitionDto(
    string Name,
    string Purpose,
    string WhenToUse,
    IReadOnlyList<string> TaskTypes,
    string ImplementedBy,
    IReadOnlyList<SkillFieldDefinitionDto>? Fields);

/// <summary>One typed field of a skill's field schema (Wave 12).</summary>
public sealed record SkillFieldDefinitionDto(
    string Key,
    string Label,
    string Type,
    bool Required,
    int? MaxLength,
    string? Default,
    IReadOnlyList<string>? Allowed,
    string? Hint);

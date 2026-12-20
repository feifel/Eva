using System.Runtime.CompilerServices;
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Counters;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Microsoft.AspNetCore.Mvc;

namespace Eva.Backend.Api;

/// <summary>
/// REST + SSE API under /api — the thin-client contract for the Avalonia widget and the
/// Blazor maximized view (§3 "server renders, shell displays"). Both UIs consume exactly
/// this surface, so widget and browser UI can never drift apart.
/// </summary>
public static class ApiEndpoints
{
    public const string Version = "0.1.0-phase1";

    private static readonly IReadOnlyList<(string Id, string Label)> CounterLabels =
    [
        ("mail", "E-Mails to read"),
        ("teams", "Teams messages to answer"),
        ("jira_new", "New Jira tickets"),
        ("roadmap_ready", "Roadmap Ready Tracker"),
    ];

    public static IEndpointRouteBuilder MapEvaApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/health", (EvaPaths paths) =>
            Results.Json(new HealthDto("ok", Version, paths.Port)));

        api.MapGet("/state", async (
            TemplateStore templates,
            CountersRepository counterCache,
            EvaStateService state,
            CancellationToken ct) =>
        {
            var snapshot = await BuildStateAsync(templates, counterCache, state, ct);
            return Results.Json(snapshot);
        });

        api.MapGet("/settings", async (SettingsService settings, CancellationToken ct) =>
            Results.Json(await settings.GetAllAsync(ct: ct)));

        api.MapPut("/settings", async (
            [FromBody] Dictionary<string, string> updates,
            SettingsService settings,
            EvaEventHub events,
            CancellationToken ct) =>
        {
            var merged = await settings.UpdateAsync(updates, ct);
            events.Publish(ServerEvent.StateChanged(new { settings = merged }));
            return Results.Json(merged);
        });

        api.MapGet("/templates", async (TemplateStore templates, CancellationToken ct) =>
            Results.Json((await templates.GetAllAsync(ct: ct)).Select(ToDto).ToList()));

        api.MapGet("/templates/{id}", async (
            string id,
            TemplateStore templates,
            CancellationToken ct) =>
        {
            var template = await templates.GetAsync(id, ct);
            return template is null
                ? Results.NotFound(new { error = $"template '{id}' not found" })
                : Results.Json(ToDto(template));
        });

        api.MapPost("/templates", async (
            [FromBody] TemplateUpsertDto dto,
            TemplateStore templates,
            EvaEventHub events,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Body))
                return Results.BadRequest(new { error = "name and body are required" });

            var existing = await templates.GetAllAsync(ct: ct);
            var template = new Template(
                Id: Guid.NewGuid().ToString("N"),
                Name: dto.Name.Trim(),
                Body: dto.Body,
                ContextRequirements: dto.ContextRequirements,
                Target: dto.Target,
                SortOrder: dto.SortOrder ?? existing.Count + 1,
                Enabled: dto.Enabled ?? true);
            await templates.CreateAsync(template, ct);
            events.Publish(ServerEvent.StateChanged(new { templateCreated = template.Id }));
            return Results.Created($"/api/templates/{template.Id}", ToDto(template));
        });

        api.MapPut("/templates/{id}", async (
            string id,
            [FromBody] TemplateUpsertDto dto,
            TemplateStore templates,
            EvaEventHub events,
            CancellationToken ct) =>
        {
            var existing = await templates.GetAsync(id, ct);
            if (existing is null)
                return Results.NotFound(new { error = $"template '{id}' not found" });
            if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.Body))
                return Results.BadRequest(new { error = "name and body are required" });

            var template = existing with
            {
                Name = dto.Name.Trim(),
                Body = dto.Body,
                ContextRequirements = dto.ContextRequirements ?? existing.ContextRequirements,
                Target = dto.Target ?? existing.Target,
                SortOrder = dto.SortOrder ?? existing.SortOrder,
                Enabled = dto.Enabled ?? existing.Enabled,
            };
            await templates.UpdateAsync(template, ct);
            events.Publish(ServerEvent.StateChanged(new { templateUpdated = template.Id }));
            return Results.Json(ToDto(template));
        });

        api.MapDelete("/templates/{id}", async (
            string id,
            TemplateStore templates,
            EvaEventHub events,
            CancellationToken ct) =>
        {
            var existing = await templates.GetAsync(id, ct);
            if (existing is null)
                return Results.NotFound(new { error = $"template '{id}' not found" });
            await templates.DeleteAsync(id, ct);
            events.Publish(ServerEvent.StateChanged(new { templateDeleted = id }));
            return Results.NoContent();
        });

        // -- SSE stream: heartbeats + state-changed events (Phase 1 scope) ----------
        api.MapGet("/events", async (HttpContext context, EvaEventHub hub, CancellationToken ct) =>
        {
            context.Response.Headers.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            context.Response.Headers.Connection = "keep-alive";

            var channel = hub.Subscribe();
            context.RequestAborted.Register(() => hub.Unsubscribe(channel));

            // Initial frame so clients (and the qa harness) see the stream is live
            // without waiting for the first heartbeat.
            await WriteSseAsync(context.Response,
                new ServerEvent("connected", new { }, DateTimeOffset.UtcNow), ct);

            using var heartbeat = new PeriodicTimer(TimeSpan.FromSeconds(15));
            try
            {
                while (await heartbeat.WaitForNextTickAsync(ct))
                {
                    await WriteSseAsync(context.Response, ServerEvent.Heartbeat(), ct);
                    while (channel.Reader.TryRead(out var message))
                        await WriteRawAsync(context.Response, message, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // client disconnect — normal
            }
            finally
            {
                hub.Unsubscribe(channel);
            }
        });

        return app;
    }

    /// <summary>
    /// State snapshot for the thin clients. Counters are READ ONLY from the cache
    /// (§5.6) — CounterRefreshService (BackgroundService) refreshes them on its
    /// schedule; this endpoint never writes counter rows.
    /// </summary>
    public static async Task<StateSnapshotDto> BuildStateAsync(
        TemplateStore templates,
        CountersRepository counterCache,
        EvaStateService state,
        CancellationToken ct)
    {
        var cached = await counterCache.GetAllAsync(ct);
        var counterDtos = CounterLabels.Select(label =>
        {
            if (cached.TryGetValue(label.Id, out var entry))
                return new CounterDto(label.Id, label.Label, entry.Value, entry.Stale, entry.FetchedAt);
            // Nothing cached yet (first moments after startup) — stale placeholder.
            return new CounterDto(label.Id, label.Label, null, true, DateTimeOffset.MinValue);
        }).ToList();

        var templateDtos = (await templates.GetAllAsync(onlyEnabled: true, ct: ct)).Select(ToDto).ToList();

        return new StateSnapshotDto(
            Version,
            DateTimeOffset.UtcNow,
            counterDtos,
            templateDtos,
            new RecordingStatusDto(state.ScreenRecording, state.AudioRecording));
    }

    private static TemplateDto ToDto(Template t) =>
        new(t.Id, t.Name, t.Body, t.ContextRequirements, t.Target, t.SortOrder, t.Enabled);

    private static async Task WriteSseAsync(HttpResponse response, ServerEvent evt, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(evt);
        await WriteRawAsync(response, json, ct);
    }

    private static async Task WriteRawAsync(HttpResponse response, string json, CancellationToken ct)
    {
        // SSE wire format: one `data:` frame per event, blank line terminates the frame.
        await response.WriteAsync($"data: {json}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }
}

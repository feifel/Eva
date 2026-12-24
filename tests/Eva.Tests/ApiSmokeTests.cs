using System.Net;
using System.Net.Http.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>API smoke through the real host via the shared <see cref="EvaApiFactory"/>
/// (collection "eva-api" — one hermetic host, see the factory for why).</summary>
[Collection("eva-api")]
public sealed class ApiSmokeTests
{
    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public ApiSmokeTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task Health_ReturnsOkWithPort()
    {
        var health = await _client.GetFromJsonAsync<HealthDto>("/api/health");
        Assert.NotNull(health);
        Assert.Equal("ok", health!.Status);
        Assert.Equal(5080, health.Port);
        Assert.False(string.IsNullOrWhiteSpace(health.Version));
    }

    [Fact]
    public async Task State_ReturnsPipelineBacklogCountersAndEightTemplates()
    {
        // Counters are refreshed by the scheduler on startup; give it a moment.
        StateSnapshotDto? state = null;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            state = await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");
            if (state is not null && state.Counters.All(c => c.Value is not null))
                break;
            await Task.Delay(100);
        }

        Assert.NotNull(state);

        // Phase 10E-c (§5.6/§16): mail/teams are PIPELINE BACKLOG counts — the number
        // of top-level *.ptr pointers in the factory vault's 01-Requests folders
        // (RequestBacklogCounterService is their single writer; the M365 unread counters
        // and their mocks are deregistered). No test in the collection creates
        // Mails/Teams requests through the API, so the backlog is empty — the expected
        // value is DERIVED from the vault so the assertion stays honest regardless.
        var byId = state!.Counters.ToDictionary(c => c.Id);
        Assert.Equal(CountBacklogPointers("Mails"), byId["mail"].Value);
        Assert.Equal(CountBacklogPointers("Teams"), byId["teams"].Value);

        // jira_new/roadmap_ready stay provider-driven (mock-bar values, Phase 11).
        Assert.Equal(2, byId["jira_new"].Value);
        Assert.Equal(4, byId["roadmap_ready"].Value);
        Assert.All(state.Counters, c => Assert.False(c.Stale));

        // §5.3 defaults are seeded synchronously at startup.
        Assert.Equal(8, state.Templates.Count);
        Assert.Contains(state.Templates, t => t.Name == "Read aloud");

        // Phase 1: both recording toggles off.
        Assert.False(state.Recording.ScreenRecording);
        Assert.False(state.Recording.AudioRecording);
    }

    /// <summary>The backlog of a task type in the factory vault — the SAME shape the
    /// RequestBacklogCounterService counts (top-level *.ptr in 01-Requests).</summary>
    private int CountBacklogPointers(string taskType)
    {
        var folder = Path.Combine(
            _factory.Root, "vault", RequestVaultStore.RootDirectory, taskType,
            "Workflow", RequestVaultStore.RequestedFolder);
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*" + RequestVaultStore.PointerExtension,
                  SearchOption.TopDirectoryOnly).Count()
            : 0;
    }

    [Fact]
    public async Task State_DoesNotWriteCounterRows()
    {
        // MAJOR 3: /api/state only READS the counter cache — the scheduler refreshes.
        var repository = _factory.Services.GetService<CountersRepository>();
        Assert.NotNull(repository);

        // Prime the cache via the scheduler's initial refresh, then snapshot.
        StateSnapshotDto? state = null;
        for (var attempt = 0; attempt < 50; attempt++)
        {
            state = await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");
            if (state is not null && state.Counters.Any(c => c.Value is not null))
                break;
            await Task.Delay(100);
        }

        var before = await repository!.GetAllAsync();
        Assert.NotEmpty(before);

        await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");
        await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");

        var after = await repository.GetAllAsync();
        Assert.Equal(before.Count, after.Count);
        foreach (var (id, entry) in before)
        {
            Assert.True(after.TryGetValue(id, out var afterEntry));
            Assert.Equal(entry.Value, afterEntry.Item1);
            Assert.Equal(entry.FetchedAt, afterEntry.Item2);
            Assert.Equal(entry.Stale, afterEntry.Item3);
        }
    }

    [Fact]
    public async Task Settings_PutPersistsAndMirrorsConfigFileKeys()
    {
        var put = await _client.PutAsJsonAsync("/api/settings", new Dictionary<string, string>
        {
            ["language"] = "de",
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var merged = await put.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Equal("de", merged!["language"]);

        // GET reflects the change…
        var got = await _client.GetFromJsonAsync<Dictionary<string, string>>("/api/settings");
        Assert.Equal("de", got!["language"]);

        // …and the runtime key was mirrored into the user config.json inside the temp dir.
        var configPath = Path.Combine(_factory.Root, "config", "config.json");
        Assert.True(File.Exists(configPath), "expected mirrored config.json in temp config dir");
        Assert.Contains("\"language\"", await File.ReadAllTextAsync(configPath));
    }

    [Fact]
    public async Task Templates_CrudRoundTrip()
    {
        // Create
        var create = await _client.PostAsJsonAsync("/api/templates", new TemplateUpsertDto(
            Name: "QA temp template", Body: "Do the thing: {text}", Target: "chat"));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<TemplateDto>();
        Assert.NotNull(created);
        Assert.NotEmpty(created!.Id);

        // Read (appears in the list)
        var all = await _client.GetFromJsonAsync<List<TemplateDto>>("/api/templates");
        Assert.Contains(all!, t => t.Id == created.Id);

        // Update
        var update = await _client.PutAsJsonAsync($"/api/templates/{created.Id}", new TemplateUpsertDto(
            Name: "QA temp template v2", Body: "Updated body"));
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var updated = await update.Content.ReadFromJsonAsync<TemplateDto>();
        Assert.Equal("QA temp template v2", updated!.Name);

        // Delete
        var delete = await _client.DeleteAsync($"/api/templates/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var missing = await _client.GetAsync($"/api/templates/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Templates_InvalidPayload_IsBadRequest()
    {
        var response = await _client.PostAsJsonAsync("/api/templates", new TemplateUpsertDto(
            Name: "", Body: ""));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CrossOriginRequest_IsRejected403()
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        message.Headers.Add("Origin", "http://evil.example");
        var response = await _client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Events_HoldsConnectionOpenAsSse()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        // The SSE endpoint streams indefinitely: the request must NOT complete on its own.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var response = await _client.GetAsync("/api/events", cts.Token);
            await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(cancellationToken: cts.Token);
        });
    }
}

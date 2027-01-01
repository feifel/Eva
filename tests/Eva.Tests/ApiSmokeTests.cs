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
    public async Task List_ProjectsTheSavedViewIdentity_ForJiraItems()
    {
        // Wave 7a (the 7b saved-view-chips seam — additive projection): the list
        // item's `view` field carries the matched saved-view identity of a jira item
        // (the adapter's body first line `Views: <keys>`), null without the marker.
        // NEUTRAL task type on purpose: the shared "eva-api" vault must stay untouched
        // for the backlog-owned tiles (mail/teams/jira_new/roadmap_ready) — a
        // JiraTickets/Mails probe here would race State_ReturnsPipelineBacklogCounters.
        var create = await _client.PostAsJsonAsync("/api/requests", new
        {
            taskType = "ViewProjectionProbe",
            subject = "Veracode scan findings",
            body = "Views: veracode-open, mp-unassigned\n\nThe scan flagged three findings.",
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var list = await _client.GetFromJsonAsync<List<RequestDto>>("/api/requests?taskType=ViewProjectionProbe");
        var item = Assert.Single(list!);
        Assert.Equal("veracode-open, mp-unassigned", item.View);

        // A body WITHOUT the Views marker projects null (the marker is task-type
        // agnostic — any request carrying it is projected).
        var plain = await _client.PostAsJsonAsync("/api/requests", new
        {
            taskType = "ViewProjectionProbe",
            subject = "Quarterly review",
            body = "Just a body without any marker.",
        });
        Assert.Equal(HttpStatusCode.Created, plain.StatusCode);
        var all = await _client.GetFromJsonAsync<List<RequestDto>>("/api/requests?taskType=ViewProjectionProbe");
        Assert.Null(Assert.Single(all!, r => r.Subject == "Quarterly review").View);
    }

    [Fact]
    public async Task State_ReturnsPipelineBacklogCountersAndEmptyTemplateSlot()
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

        // Phase 10E-c (§5.6/§16; count definition superseded §16 2027-01-01):
        // mail/teams/jira_new/roadmap_ready are PIPELINE PENDING counts — the number
        // of top-level *.ptr pointers across the factory vault's workflow stages
        // 01+02+03 per type (RequestBacklogCounterService is their single writer;
        // the M365 mock counters AND the Wave-7a JIRA mock providers are deregistered).
        // The refresh is EVENT-DRIVEN, so the assertion is CONVERGENT: poll until each
        // tile equals the vault-derived count (the harness's counter-backlog pattern)
        // — order-independent against the rest of the collection, honest whatever the
        // pending count happens to be.
        var tiles = new (string Tile, string TaskType)[]
        {
            ("mail", "Mails"),
            ("teams", "Teams"),
            ("jira_new", "JiraTickets"),     // Wave 7a (§14.1 row 7)
            ("roadmap_ready", "RoadmapReady"), // Wave 7a (§14.1 row 7)
        };
        StateSnapshotDto converged = state!;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            converged = state!;
            var ids = converged.Counters.ToDictionary(c => c.Id);
            if (tiles.All(t => ids.TryGetValue(t.Tile, out var c) && c.Value == CountBacklogPointers(t.TaskType)))
                break;
            await Task.Delay(100);
            state = await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");
        }

        var byId = converged.Counters.ToDictionary(c => c.Id);
        foreach (var (tile, taskType) in tiles)
            Assert.Equal(CountBacklogPointers(taskType), byId[tile]!.Value);
        Assert.All(converged.Counters, c => Assert.False(c.Stale));

        // Wave 2b: the template system is REMOVED (§5.3 retired) — the snapshot slot
        // stays for client deserialization but is always empty.
        Assert.Empty(converged.Templates);

        // Wave 2b: the Phase-4/5 recording toggles are RETIRED — both flags are
        // honestly always false (the worklog pipeline is interim always-on, §5.4).
        Assert.False(converged.Recording.ScreenRecording);
        Assert.False(converged.Recording.AudioRecording);
    }

    /// <summary>The PENDING count of a task type in the factory vault — the SAME
    /// shape the RequestBacklogCounterService counts (§16, 2027-01-01: top-level
    /// *.ptr across the three workflow stages 01+02+03, quarantine subfolders
    /// excluded, missing stage folder = 0).</summary>
    private int CountBacklogPointers(string taskType)
    {
        var workflow = Path.Combine(
            _factory.Root, "vault", RequestVaultStore.RootDirectory, taskType,
            "Workflow");
        var total = 0;
        foreach (var stage in new[]
        {
            RequestVaultStore.RequestedFolder,
            RequestVaultStore.ProposedFolder,
            RequestVaultStore.ApprovedFolder,
        })
        {
            var folder = Path.Combine(workflow, stage);
            if (Directory.Exists(folder))
                total += Directory.EnumerateFiles(folder, "*" + RequestVaultStore.PointerExtension,
                    SearchOption.TopDirectoryOnly).Count();
        }
        return total;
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
    public async Task TemplateRoutes_AreRetired()
    {
        // Wave 2b (CR 2026-12-25): the template system is REMOVED (§5.3 retired) —
        // every /api/templates* route is gone.
        var list = await _client.GetAsync("/api/templates");
        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);

        var get = await _client.GetAsync("/api/templates/any-id");
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);

        // POSTs to unknown paths answer 405 (not 404) on this host: the Blazor
        // component fallback matches the path but rejects the method — pre-existing
        // host-wide behaviour. Either status proves the old handler is gone.
        var create = await _client.PostAsJsonAsync("/api/templates", new { name = "x", body = "y" });
        Assert.Contains(create.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });

        var render = await _client.PostAsJsonAsync("/api/templates/read-aloud/render",
            new { text = "hallo" });
        Assert.Contains(render.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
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

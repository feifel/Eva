using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// The request pipeline API surface through the real host (shared hermetic
/// <see cref="EvaApiFactory"/>, collection "eva-api"): manual intake, list/filter/paging,
/// detail view, ReviewApp transitions (approve subset / reject / refine), the
/// foreign-origin guard (§9), the <c>requests:e2e</c> gate (DEFAULT OFF → 404) and the
/// full pipeline driven through the DI-resolved service (§13 MockProvider discipline —
/// no models, no adapters). The host is shared with other collection members — every
/// assertion is id-scoped.
/// </summary>
[Collection("eva-api")]
public sealed class RequestApiTests
{
    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    public RequestApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private RequestPipelineService Requests => _factory.Services.GetRequiredService<RequestPipelineService>();
    private VaultStore Vault => _factory.Services.GetRequiredService<VaultStore>();

    private async Task<RequestDto> CreateViaApiAsync(object payload)
    {
        var response = await _client.PostAsJsonAsync("/api/requests", payload);
        response.EnsureSuccessStatusCode();
        var dto = await response.Content.ReadFromJsonAsync<RequestDto>();
        Assert.NotNull(dto);
        return dto!;
    }

    /// <summary>Seeds the proposed stage through the DI-resolved service — the HTTP
    /// propose endpoint is E2E-gated (off in production config), the service method is
    /// the seam Phase 10C's proposer will ride.</summary>
    private Task<RequestRecord> ProposeViaServiceAsync(string taskType, string requestId, params ProposeActionInput[] actions) =>
        Requests.ProposeAsync(taskType, requestId, actions.Length > 0 ? actions : [new ProposeActionInput("NoAction", "seed")]);

    // -- manual intake (POST /api/requests) -------------------------------------------------------------------------

    [Fact]
    public async Task PostRequest_ManualIntake_201_LocationAndDto_CachedAndCommitted()
    {
        var baseline = await Vault.Git.CommitCountAsync();

        var response = await _client.PostAsJsonAsync("/api/requests", new
        {
            taskType = "ApiIntake",
            subject = "Manual request from the API test",
            body = "Do the thing.",
            priority = "high",
            participants = new[] { "alice@contoso.com" },
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var dto = await response.Content.ReadFromJsonAsync<RequestDto>();
        Assert.NotNull(dto);
        Assert.Equal("/api/requests/" + dto.TaskType + "/" + dto.Id, response.Headers.Location?.ToString());
        Assert.Equal("ApiIntake", dto.TaskType);
        Assert.Equal("requested", dto.Status);
        Assert.Equal("high", dto.Priority);
        Assert.Equal("Manual request from the API test", dto.Subject);
        Assert.Empty(dto.Actions);

        // Durable: the data folder + 01 pointer in ONE commit (§6.10).
        Assert.Equal(baseline + 1, await Vault.Git.CommitCountAsync());
        Assert.True(Directory.Exists(Vault.Resolve(
            $"requests/ApiIntake/Data/{dto.Id[..4]}/{dto.Id[5..7]}/{dto.Id[8..10]}/{dto.Id[11..]}")));
        Assert.True(File.Exists(Vault.Resolve(
            $"requests/ApiIntake/Workflow/01-Requests/{dto.Id}.ptr")));

        // The cache mirror agrees.
        var detail = await Requests.GetAsync("ApiIntake", dto.Id);
        Assert.NotNull(detail);
        Assert.Equal("requested", RequestVocabulary.ToWire(detail!.Request.Status));
        Assert.Contains("Do the thing.", detail.RequestMarkdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostRequest_InvalidInput_400()
    {
        var noSubject = await _client.PostAsJsonAsync("/api/requests", new { taskType = "ApiInvalid", subject = "" });
        Assert.Equal(HttpStatusCode.BadRequest, noSubject.StatusCode);

        var lowerCase = await _client.PostAsJsonAsync("/api/requests", new { taskType = "apiInvalid", subject = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, lowerCase.StatusCode);

        var traversal = await _client.PostAsJsonAsync("/api/requests", new { taskType = "../Evil", subject = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, traversal.StatusCode);
    }

    // -- list / filter / paging (GET /api/requests) ---------------------------------------------------------------------

    [Fact]
    public async Task GetRequests_FiltersAndPaging_AndRejectsBadParams()
    {
        var taskType = "ApiFilter" + Random.Shared.Next(1000, 9999);
        var first = await CreateViaApiAsync(new { taskType, subject = "first" });
        var second = await CreateViaApiAsync(new { taskType, subject = "second" });

        // Filter by task type — both visible.
        var filtered = (await _client.GetFromJsonAsync<List<RequestDto>>(
            $"/api/requests?taskType={taskType}"))!;
        Assert.Contains(filtered, r => r.Id == first.Id);
        Assert.Contains(filtered, r => r.Id == second.Id);

        // Status filter — both requested.
        var requested = (await _client.GetFromJsonAsync<List<RequestDto>>(
            $"/api/requests?status=requested&taskType={taskType}"))!;
        Assert.Equal(2, requested.Count);

        // Move one to proposed (service seam) — the status filter splits them.
        await ProposeViaServiceAsync(taskType, first.Id);
        var proposed = (await _client.GetFromJsonAsync<List<RequestDto>>(
            $"/api/requests?status=proposed&taskType={taskType}"))!;
        Assert.Equal([first.Id], proposed.Select(r => r.Id));

        // Paging: one row per page, different rows.
        var page0 = (await _client.GetFromJsonAsync<List<RequestDto>>(
            $"/api/requests?taskType={taskType}&limit=1&offset=0"))!;
        var page1 = (await _client.GetFromJsonAsync<List<RequestDto>>(
            $"/api/requests?taskType={taskType}&limit=1&offset=1"))!;
        Assert.Single(page0);
        Assert.Single(page1);
        Assert.NotEqual(page0[0].Id, page1[0].Id);
        // Newest-first: the later-created request leads (created_at DESC).
        Assert.Equal(second.Id, page0[0].Id);
        Assert.Equal(first.Id, page1[0].Id);

        // Bad params → 400.
        var badStatus = await _client.GetAsync($"/api/requests?status=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
        var badType = await _client.GetAsync($"/api/requests?taskType=bad");
        Assert.Equal(HttpStatusCode.BadRequest, badType.StatusCode);
    }

    // -- detail (GET /api/requests/{taskType}/{id}) ----------------------------------------------------------------------------------

    [Fact]
    public async Task GetRequest_Detail_CarriesActions_LogAndDescription()
    {
        var created = await CreateViaApiAsync(new
        {
            taskType = "ApiDetail",
            subject = "Detail check",
            body = "The detailed body text.",
        });

        var response = await _client.GetFromJsonAsync<RequestDetailDto>($"/api/requests/ApiDetail/{created.Id}");
        Assert.NotNull(response);
        Assert.Equal(created.Id, response!.Id);
        Assert.Equal("requested", response.Status);
        Assert.Equal("manual", response.SourceKind);
        Assert.StartsWith("manual:", response.ExternalId, StringComparison.Ordinal);
        Assert.Empty(response.Actions);

        // The durable trail starts with request.created — actor "user": manual intake
        // is a HUMAN action (§6.10 actor list; lead decision 10E-a review; the
        // collector path logs "collector").
        var createdEvent = Assert.Single(response.Log, e => e.Event == "request.created");
        Assert.Equal("user", createdEvent.Actor);

        // The description carries the submitted body.
        Assert.Contains("The detailed body text.", response.Body, StringComparison.Ordinal);

        // After a proposal the detail view shows the action.
        await ProposeViaServiceAsync("ApiDetail", created.Id, new ProposeActionInput("WikiCreateEntry", "document it"));
        var afterProposal = await _client.GetFromJsonAsync<RequestDetailDto>($"/api/requests/ApiDetail/{created.Id}");
        Assert.NotNull(afterProposal);
        var action = Assert.Single(afterProposal!.Actions);
        Assert.Equal("action-01", action.Id);
        Assert.Equal("WikiCreateEntry", action.Skill);
        Assert.Equal("proposed", action.Status);
        Assert.Contains(afterProposal.Log, e => e.Event == "proposal.created");
    }

    [Fact]
    public async Task GetRequest_UnknownOrMalformed_404()
    {
        var unknown = await _client.GetAsync("/api/requests/ApiDetail/2026-12-24-99999");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var malformed = await _client.GetAsync("/api/requests/ApiDetail/not-an-id");
        Assert.Equal(HttpStatusCode.NotFound, malformed.StatusCode);
    }

    // -- ReviewApp transitions ------------------------------------------------------------------------------------------

    [Fact]
    public async Task ApproveFlow_SubsetApprove_200_ThenRepeatIs409()
    {
        var created = await CreateViaApiAsync(new { taskType = "ApiApprove", subject = "approve me" });
        await ProposeViaServiceAsync("ApiApprove", created.Id,
            new ProposeActionInput("SkillA", "a"), new ProposeActionInput("SkillB", "b"));

        // Approve the subset [action-01].
        var response = await _client.PostAsJsonAsync(
            $"/api/requests/ApiApprove/{created.Id}/approve", new { actions = new[] { "action-01" } });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal("approved", doc.RootElement.GetProperty("status").GetString());
        }

        // Only action-01 got a pointer in 03; action-02 flips to rejected in the same
        // transition (subset semantics — review MAJOR fix: leftovers would otherwise
        // stay proposed forever and be unresolvable).
        var approvedDir = Vault.Resolve("requests/ApiApprove/Workflow/03-ApprovedActions");
        Assert.Equal(
            [created.Id + "-action-01.ptr"],
            (Directory.Exists(approvedDir)
                ? Directory.GetFiles(approvedDir).Select(f => Path.GetFileName(f)!)
                : Enumerable.Empty<string>()).ToArray());
        var detail = await Requests.GetAsync("ApiApprove", created.Id);
        var actions = detail!.Actions;
        Assert.Equal("approved", RequestVocabulary.ToWire(actions[0].Status));
        Assert.Equal("rejected", RequestVocabulary.ToWire(actions[1].Status));

        // A second approve is an illegal step → 409.
        var repeat = await _client.PostAsJsonAsync(
            $"/api/requests/ApiApprove/{created.Id}/approve", new { actions = new[] { "action-02" } });
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
    }

    [Fact]
    public async Task RejectFlow_200_PointerGone_DataFolderKept()
    {
        var created = await CreateViaApiAsync(new { taskType = "ApiReject", subject = "reject me" });
        await ProposeViaServiceAsync("ApiReject", created.Id);

        var response = await _client.PostAsync($"/api/requests/ApiReject/{created.Id}/reject", content: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal("rejected", doc.RootElement.GetProperty("status").GetString());
        }

        // No pointer in any workflow folder — but the data folder survives (audit record).
        Assert.Null(await FindAnyPointerAsync("ApiReject", created.Id));
        var dataDir = Vault.Resolve($"requests/ApiReject/Data/{created.Id[..4]}/{created.Id[5..7]}/{created.Id[8..10]}/{created.Id[11..]}");
        Assert.True(Directory.Exists(dataDir));

        // Rejecting twice is illegal → 409.
        var repeat = await _client.PostAsync($"/api/requests/ApiReject/{created.Id}/reject", content: null);
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
    }

    [Fact]
    public async Task RetryEndpoint_NonFailedIs409_UnknownIs409_HappyPathFlipsBackToApproved()
    {
        // §6.10 / SPECS2 §4: failed → approved is the manual ReviewApp retry — the
        // endpoint flips every failed action back, re-creates the 03 pointers and
        // logs `request.retried` in ONE commit (service-level behaviour is pinned in
        // RequestExecutorTests; this test pins the HTTP surface + the shapes).

        // Precondition guard: retrying a NON-failed request is illegal → 409.
        var fresh = await CreateViaApiAsync(new { taskType = "ApiRetry", subject = "not failed yet" });
        await ProposeViaServiceAsync("ApiRetry", fresh.Id);
        var wrongState = await _client.PostAsync($"/api/requests/ApiRetry/{fresh.Id}/retry", content: null);
        Assert.Equal(HttpStatusCode.Conflict, wrongState.StatusCode);

        // Unknown id → same conflict shape as the other transitions → 409.
        var unknown = await _client.PostAsync("/api/requests/ApiRetry/does-not-exist/retry", content: null);
        Assert.Equal(HttpStatusCode.Conflict, unknown.StatusCode);

        // Drive a REAL failure: an action whose skill no discovery can resolve fails
        // permanently (SPECS2 §7.3), which finalises the request as `failed`.
        var doomed = await CreateViaApiAsync(new { taskType = "ApiRetry", subject = "doomed" });
        await ProposeViaServiceAsync("ApiRetry", doomed.Id,
            new ProposeActionInput("NoSuchSkillAnywhere", "will never resolve"));
        await Requests.ApproveAsync("ApiRetry", doomed.Id, null);
        var executor = _factory.Services.GetRequiredService<RequestExecutorService>();
        var failedRun = await executor.ExecuteRequestAsync("ApiRetry", doomed.Id);
        Assert.Equal(RequestStatus.Failed, failedRun.Status);

        // The retry endpoint flips it back: 200, status approved, 03 pointers re-created.
        var retried = await _client.PostAsync($"/api/requests/ApiRetry/{doomed.Id}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        using (var doc = JsonDocument.Parse(await retried.Content.ReadAsStringAsync()))
        {
            Assert.Equal("approved", doc.RootElement.GetProperty("status").GetString());
        }
        var approvedDir = Vault.Resolve("requests/ApiRetry/Workflow/03-ApprovedActions");
        Assert.Contains(
            doomed.Id + "-action-01.ptr",
            Directory.Exists(approvedDir)
                ? Directory.GetFiles(approvedDir).Select(f => Path.GetFileName(f))
                : Enumerable.Empty<string>());

        // Now approved → a second retry is illegal again → 409.
        var repeat = await _client.PostAsync($"/api/requests/ApiRetry/{doomed.Id}/retry", content: null);
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
    }

    [Fact]
    public async Task RefineAction_OnlyProposed_409OnceApproved_400WhenEmpty()
    {
        var created = await CreateViaApiAsync(new { taskType = "ApiRefine", subject = "refine me" });
        await ProposeViaServiceAsync("ApiRefine", created.Id, new ProposeActionInput("SkillA", "original"));

        // Refine while proposed.
        var ok = await _client.PatchAsJsonAsync(
            $"/api/requests/ApiRefine/{created.Id}/actions/action-01", new { summary = "improved" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var refined = await ok.Content.ReadFromJsonAsync<RequestActionDto>();
        Assert.Equal("improved", refined!.Summary);

        // Empty body (no summary AND no payload) → 400.
        var empty = await _client.PatchAsJsonAsync(
            $"/api/requests/ApiRefine/{created.Id}/actions/action-01", new { summary = (string?)null, payload = (string?)null });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        // After approval the action is frozen → 409.
        await _client.PostAsJsonAsync($"/api/requests/ApiRefine/{created.Id}/approve", new { actions = new[] { "action-01" } });
        var frozen = await _client.PatchAsJsonAsync(
            $"/api/requests/ApiRefine/{created.Id}/actions/action-01", new { summary = "too late" });
        Assert.Equal(HttpStatusCode.Conflict, frozen.StatusCode);
    }

    // -- §9: loopback discipline ------------------------------------------------------------------------------------------

    [Fact]
    public async Task CrossOriginRequest_IsRejected403()
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/api/requests")
        {
            Content = JsonContent.Create(new { taskType = "ApiOrigin", subject = "evil" }),
        };
        message.Headers.Add("Origin", "http://evil.example");
        var response = await _client.SendAsync(message);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    // -- the E2E gate (requests:e2e — DEFAULT OFF in production config) ---------------------------------------------------

    [Fact]
    public async Task E2eEndpoints_GateOff_Return404()
    {
        var created = await CreateViaApiAsync(new { taskType = "ApiGate", subject = "gate check" });

        var propose = await _client.PostAsJsonAsync(
            $"/api/requests/ApiGate/{created.Id}/propose", new { });
        Assert.Equal(HttpStatusCode.NotFound, propose.StatusCode);
        using (var doc = JsonDocument.Parse(await propose.Content.ReadAsStringAsync()))
        {
            Assert.Contains("requests:e2e:enabled", doc.RootElement.GetProperty("error").GetString(),
                StringComparison.Ordinal);
        }

        var execute = await _client.PostAsync($"/api/requests/ApiGate/{created.Id}/execute", content: null);
        Assert.Equal(HttpStatusCode.NotFound, execute.StatusCode);
    }

    [Fact]
    public void E2eGate_ProductionDefaultOff_EnvOrConfigCanEnable()
    {
        // The DI-resolved service rides appsettings.json (default off, §13).
        Assert.False(Requests.E2eEnabled);

        // Default-false binding.
        Assert.False(RequestOptions.Bind(new ConfigurationBuilder().Build()).E2eEnabled);

        // Config/env true flips it (the env layer wins — Program.cs appends it last).
        var enabled = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["requests:e2e:enabled"] = "true" })
            .Build();
        Assert.True(RequestOptions.Bind(enabled).E2eEnabled);
    }

    [Fact]
    public async Task Propose_AndExecute_VaultFailures_MapTo409_SameShapeAsApproveRejectCreate()
    {
        // Review 10B-MINOR-6: propose/execute must catch VaultException and map it to
        // 409 — the SAME error shape approve/reject/create already use (before the fix
        // they were unhandled → 500, inconsistent with the rest of the surface).
        //
        // The E2E gate is OFF in the production config, so this drives a DERIVED host
        // with requests:e2e:enabled=true and its own directories (M365TestTokenTests
        // precedent — the eva-api collection runs serially, so the env swap is safe).
        using var dirs = new OwnDirectories();
        Environment.SetEnvironmentVariable("REQUESTS__E2E__ENABLED", "true");
        try
        {
            await using var host = _factory.WithWebHostBuilder(_ => { });
            var requests = host.Services.GetRequiredService<RequestPipelineService>();
            var repository = host.Services.GetRequiredService<RequestRepository>();
            Assert.True(requests.E2eEnabled); // the derived host's gate is ON

            // Wait for the derived host's async startup reconciliation (Program.cs:
            // `_ = Task.Run(Reconcile → CommitPending → RebuildFromVault)`) to LAND —
            // the rebuild replaces the cache mirror from the vault in one transaction
            // and would otherwise repair the corrupted row below mid-assertion (the
            // 409-mapping flake: under load the rebuild lands between the corruption
            // and the execute call, turning the expected 409 into a 200). The host
            // signals completion EXPLICITLY (StartupRebuildSignal, review 10D-m7 —
            // no polling, no fragile proxy table).
            var signal = host.Services.GetRequiredService<StartupRebuildSignal>();
            try
            {
                await signal.Completed.WaitAsync(TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
                Assert.Fail("the host's startup cache rebuild did not complete within 30 s " +
                            "(StartupRebuildSignal never marked complete)");
            }

            var created = await requests.CreateAsync(new CreateRequestInput(
                "ApiShape", "shape check", null, null, null, null));
            // Drive to APPROVED so the execute endpoint has a real 03 pointer to process
            // (the VaultException must surface from the gated apply, not from a missing
            // pointer — the executor's pointer check would short-circuit first).
            await requests.ProposeAsync("ApiShape", created.Id,
                [new ProposeActionInput("NoAction", "seed")]);
            await requests.ApproveAsync("ApiShape", created.Id, null);

            // Corrupt the cache mirror's path → every transition's context load hits a
            // vault-level VaultException (EnsureDataPath refuses the non-canonical path).
            var row = await repository.GetAsync("ApiShape", created.Id);
            Assert.NotNull(row);
            await repository.UpsertAsync(row! with { Path = "evil/path" });

            // Precondition: the corruption is visible to the host's own reads (a
            // silent no-op would make the 409 asserts below vacuous).
            var check = await repository.GetAsync("ApiShape", created.Id);
            Assert.Equal("evil/path", check!.Path);

            var client = host.CreateClient();

            var propose = await client.PostAsJsonAsync(
                $"/api/requests/ApiShape/{created.Id}/propose", new { });
            Assert.Equal(HttpStatusCode.Conflict, propose.StatusCode);
            using (var doc = JsonDocument.Parse(await propose.Content.ReadAsStringAsync()))
            {
                Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("error").GetString()));
            }

            var execute = await client.PostAsync(
                $"/api/requests/ApiShape/{created.Id}/execute", content: null);
            Assert.Equal(HttpStatusCode.Conflict, execute.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REQUESTS__E2E__ENABLED", null);
        }
    }

    // -- the full pipeline through the DI service (E2E seam, gate OFF at HTTP) ---------------------------------------------

    [Fact]
    public async Task FullPipeline_ViaDiService_CreateProposeApproveExecute()
    {
        var service = Requests;
        var record = await service.CreateAsync(new CreateRequestInput(
            "ApiPipeline", "Full HTTP-independent pipeline", "body", null, null, null));

        var proposed = await service.ProposeAsync("ApiPipeline", record.Id,
            [new ProposeActionInput("wiki.create_entry", "document the outcome")]);
        Assert.Equal(RequestStatus.Proposed, proposed.Status);

        var approved = await service.ApproveAsync("ApiPipeline", record.Id, null);
        Assert.Equal(RequestStatus.Approved, approved.Status);

        // The REAL executor (10D-1) from the DI graph: wiki.create_entry is a seeded
        // v1 skill contract (§13) resolving to the WikiInboxActionHandler — the
        // execution runs for real (no stubs, no models).
        var executor = _factory.Services.GetRequiredService<RequestExecutorService>();
        var completed = await executor.ExecuteRequestAsync("ApiPipeline", record.Id);
        Assert.Equal(RequestStatus.Completed, completed.Status);

        // Terminal state: no pointer anywhere, data folder kept, action executed.
        Assert.Null(await FindAnyPointerAsync("ApiPipeline", record.Id));
        var dataDir = Vault.Resolve($"requests/ApiPipeline/Data/{record.Id[..4]}/{record.Id[5..7]}/{record.Id[8..10]}/{record.Id[11..]}");
        Assert.True(File.Exists(Path.Combine(dataDir, "action-01.md")));
        Assert.True(Directory.Exists(dataDir));

        // The HTTP detail view agrees with the service state.
        var detail = await _client.GetFromJsonAsync<RequestDetailDto>($"/api/requests/ApiPipeline/{record.Id}");
        Assert.NotNull(detail);
        Assert.Equal("completed", detail!.Status);
        Assert.Equal("executed", Assert.Single(detail.Actions).Status);
    }

    private async Task<RequestStage?> FindAnyPointerAsync(string taskType, string requestId)
    {
        foreach (var stage in new[] { RequestStage.Requested, RequestStage.Proposed, RequestStage.Approved })
        {
            var folder = RequestVaultStore.FolderFor(stage);
            var dir = Path.Combine(Vault.RootPath, "requests", taskType, "Workflow", folder);
            if (!Directory.Exists(dir))
                continue;
            if (Directory.EnumerateFiles(dir).Any(f =>
                    Path.GetFileName(f).StartsWith(requestId, StringComparison.Ordinal)))
                return stage;
        }
        return null;
    }

    // -- E2E seam: the REAL proposer (POST /propose-ai, requests:e2e gate) ------------------------------------

    [Fact]
    public async Task ProposeAi_GateOff_404()
    {
        var created = await CreateViaApiAsync(new { taskType = "ApiProposeAi", subject = "gate check" });

        var response = await _client.PostAsync(
            $"/api/requests/ApiProposeAi/{created.Id}/propose-ai", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Contains("requests:e2e:enabled", doc.RootElement.GetProperty("error").GetString(),
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ProposeAi_GateOn_MockProposer_MovesToStage02_SecondCallIs409()
    {
        using var dirs = new OwnDirectories();
        Environment.SetEnvironmentVariable("REQUESTS__E2E__ENABLED", "true");
        try
        {
            await using var host = _factory.WithWebHostBuilder(_ => { });
            var requests = host.Services.GetRequiredService<RequestPipelineService>();
            var store = host.Services.GetRequiredService<RequestVaultStore>();
            Assert.True(requests.E2eEnabled); // the derived host's gate is ON

            var record = await requests.CreateAsync(new CreateRequestInput(
                "ApiProposeAi2", "mock-proposed", null, null, null, null));
            var client = host.CreateClient();

            // The MockProvider (§13) answers the proposal prompt deterministically —
            // the FULL proposer chain runs through the real host without a model.
            var response = await client.PostAsync(
                $"/api/requests/ApiProposeAi2/{record.Id}/propose-ai", content: null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
            {
                Assert.Equal("proposed", doc.RootElement.GetProperty("status").GetString());
                Assert.Contains("via mock", doc.RootElement.GetProperty("detail").GetString(),
                    StringComparison.Ordinal);
            }

            var found = await store.FindPointerAsync("ApiProposeAi2", record.Id);
            Assert.Equal(RequestStage.Proposed, found!.Value.Stage);

            // Second call: the pointer left 01 → Skipped → 409 (same shape as the
            // other transitions' conflicts).
            var again = await client.PostAsync(
                $"/api/requests/ApiProposeAi2/{record.Id}/propose-ai", content: null);
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REQUESTS__E2E__ENABLED", null);
        }
    }

    /// <summary>
    /// Private temp directories for a DERIVED host (review 10B-MINOR-6): swaps the
    /// EVA_* path variables so the derived host never touches the fixture's
    /// vault/cache/config — the eva-api collection runs serially, so the swap is safe
    /// (M365TestTokenTests precedent). Restores the previous values on dispose.
    /// </summary>
    private sealed class OwnDirectories : IDisposable
    {
        private readonly string _root =
            Path.Combine(Path.GetTempPath(), $"eva-req-shape-{Guid.NewGuid():N}");
        private readonly Dictionary<string, string?> _previous = new();

        public OwnDirectories()
        {
            foreach (var name in new[] { "CONFIG", "DATA", "VAULT" })
            {
                var key = $"EVA_{name}_DIR";
                _previous[key] = Environment.GetEnvironmentVariable(key);
                Environment.SetEnvironmentVariable(key, Path.Combine(_root, name));
            }
        }

        public void Dispose()
        {
            foreach (var (key, value) in _previous)
                Environment.SetEnvironmentVariable(key, value);
            TestDirectory.Delete(_root);
        }
    }
}
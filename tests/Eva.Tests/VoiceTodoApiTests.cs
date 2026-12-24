using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Voice;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// Audio→TODO API contract tests through the real host (shared <see cref="EvaApiFactory"/>
/// — sidecar stubbed in-memory, fake capture provider, MockProvider LLM: §13 discipline,
/// no processes, no models). Covers the §5.4 surface: the <c>audioTodo</c> state block,
/// the listen toggle, the proposal lifecycle endpoints (list/accept/reject/edit) and
/// transcript FTS search — including the error shapes ({@code {"error": "..."}}).
/// </summary>
[Collection("eva-api")]
public sealed class VoiceTodoApiTests
{
    private readonly EvaApiFactory _factory;
    private readonly HttpClient _client;

    public VoiceTodoApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    /// <summary>Resolves the proposal service the HOST uses (same singleton the endpoints ride).</summary>
    private VoiceTodoProposalService Proposals => _factory.Services.GetRequiredService<VoiceTodoProposalService>();

    // -- GET /api/state: the audioTodo block (§5.4) -------------------------------------------------

    [Fact]
    public async Task State_CarriesAudioTodoBlock_DefaultsOff()
    {
        // Ensure a known-disarmed host first: tests of this collection share ONE host,
        // and the toggle tests may have run before us (xUnit offers no ordering).
        var disarm = await _client.PostAsJsonAsync("/api/voice/todo-listen", new { enabled = false });
        disarm.EnsureSuccessStatusCode();

        var state = await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");

        Assert.NotNull(state);
        Assert.False(state!.AudioTodo.Enabled);       // default OFF (§13: never capture unasked)
        Assert.False(state.AudioTodo.Capturing);
        Assert.Equal("en", state.AudioTodo.Language); // §10: English default
        // sttAvailable is the STICKY outcome of the latest health probe: null on a host
        // that never probed, true/false afterwards — never a crash, always honest.
        Assert.True(state.AudioTodo.SttAvailable is null or true);
    }

    // -- POST /api/voice/todo-listen: the §5.4 toggle ------------------------------------------------

    [Fact]
    public async Task TodoListen_AbsentBodyFlips_ExplicitValueSets()
    {
        try
        {
            // Absent body → FLIP (off → on).
            var on = await _client.PostAsync("/api/voice/todo-listen", content: null);
            on.EnsureSuccessStatusCode();
            var onJson = await on.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Object, onJson.ValueKind);
            Assert.True(onJson.GetProperty("enabled").GetBoolean());
            Assert.True(onJson.GetProperty("capturing").GetBoolean());
            Assert.True(onJson.GetProperty("language").GetString() == "en");
            Assert.True(onJson.GetProperty("sttAvailable").GetBoolean()); // stub /health is OK

            // The state endpoint agrees.
            var state = await _client.GetFromJsonAsync<StateSnapshotDto>("/api/state");
            Assert.True(state!.AudioTodo.Enabled);
            Assert.True(state.AudioTodo.Capturing);

            // Explicit {enabled:false} → OFF; the capture loop drains within the boundary.
            var off = await _client.PostAsJsonAsync("/api/voice/todo-listen", new { enabled = false });
            off.EnsureSuccessStatusCode();
            var offJson = await off.Content.ReadFromJsonAsync<JsonElement>();
            Assert.False(offJson.GetProperty("enabled").GetBoolean());
            Assert.False(offJson.GetProperty("capturing").GetBoolean());

            // Toggling an already-off feature is a no-op (no probe churn).
            var again = await _client.PostAsJsonAsync("/api/voice/todo-listen", new { enabled = false });
            again.EnsureSuccessStatusCode();
            Assert.False((await again.Content.ReadFromJsonAsync<JsonElement>())
                .GetProperty("enabled").GetBoolean());
        }
        finally
        {
            // Leave the shared host disarmed no matter what the asserts did.
            await _client.PostAsJsonAsync("/api/voice/todo-listen", new { enabled = false });
        }
    }

    // -- GET /api/voice/proposals: list + status filter ------------------------------------------------

    [Fact]
    public async Task Proposals_ListEmpty_InvalidStatusIs400()
    {
        var empty = await _client.GetAsync("/api/voice/proposals");
        empty.EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Array, (await empty.Content.ReadFromJsonAsync<JsonElement>()).ValueKind);

        var bogus = await _client.GetAsync("/api/voice/proposals?status=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, bogus.StatusCode);
        var error = await bogus.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("error").GetString()));
    }

    // -- proposal lifecycle over HTTP: accept / reject / edit --------------------------------------------

    [Fact]
    public async Task Proposal_Accept_CreatesVoiceTodo_ThenLocks()
    {
        var proposal = await SeedProposalAsync("api voice idea");

        // Accept → 200, proposal flips to accepted, todoId appears.
        var accept = await _client.PostAsync($"/api/voice/proposals/{proposal.Id}/accept", content: null);
        accept.EnsureSuccessStatusCode();
        var accepted = await accept.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("accepted", accepted.GetProperty("proposal").GetProperty("status").GetString());
        var todoId = accepted.GetProperty("todoId").GetString();
        Assert.False(string.IsNullOrEmpty(todoId));

        // The todo is real: source=voice (§5.4).
        var todo = await _client.GetFromJsonAsync<TodoDto>($"/api/todos/{todoId}");
        Assert.NotNull(todo);
        Assert.Equal("voice", todo!.Source);

        // Phase 10D-2a: the ≥1-proposal guarantee (§5.5 via EnsureProposals) now lands
        // as a born-proposed TodoFollowUp REQUEST (sourceRef = the todo id) — not a
        // legacy todo_actions entry.
        Assert.Empty(todo.Actions);
        var requests = _factory.Services.GetRequiredService<RequestPipelineService>();
        var followUps = await requests.ListAsync("TodoFollowUp", "proposed", todoId, 0, 50);
        Assert.Single(followUps);

        // Double-accept → 409 (already decided).
        var doubleAccept = await _client.PostAsync(
            $"/api/voice/proposals/{proposal.Id}/accept", content: null);
        Assert.Equal(HttpStatusCode.Conflict, doubleAccept.StatusCode);

        // Edit after acceptance → 409.
        var editAfter = await _client.PatchAsJsonAsync(
            $"/api/voice/proposals/{proposal.Id}", new { title = "too late" });
        Assert.Equal(HttpStatusCode.Conflict, editAfter.StatusCode);
    }

    [Fact]
    public async Task Proposal_Reject_Flips_ThenLocks()
    {
        var proposal = await SeedProposalAsync("api reject me");

        var reject = await _client.PostAsync($"/api/voice/proposals/{proposal.Id}/reject", content: null);
        reject.EnsureSuccessStatusCode();
        var rejected = await reject.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("rejected", rejected.GetProperty("status").GetString());
        Assert.True(rejected.TryGetProperty("decidedAt", out var decided)
                    && decided.ValueKind != JsonValueKind.Null);

        // Accepting a rejected proposal → 409.
        var accept = await _client.PostAsync(
            $"/api/voice/proposals/{proposal.Id}/accept", content: null);
        Assert.Equal(HttpStatusCode.Conflict, accept.StatusCode);
    }

    [Fact]
    public async Task Proposal_Patch_EditsPending_ValidatesInput()
    {
        var proposal = await SeedProposalAsync("api patch me");

        var patched = await _client.PatchAsJsonAsync(
            $"/api/voice/proposals/{proposal.Id}",
            new { title = "sharper title", notes = "sharper notes" });
        patched.EnsureSuccessStatusCode();
        var patchedJson = await patched.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sharper title", patchedJson.GetProperty("title").GetString());
        Assert.Equal("sharper notes", patchedJson.GetProperty("notes").GetString());

        // Empty title → 400 (validation, same shape as the todo PATCH).
        var emptyTitle = await _client.PatchAsJsonAsync(
            $"/api/voice/proposals/{proposal.Id}", new { title = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, emptyTitle.StatusCode);
        var error = await emptyTitle.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrWhiteSpace(error.GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Proposal_UnknownId_Is404Everywhere()
    {
        var accept = await _client.PostAsync("/api/voice/proposals/no-such-id/accept", content: null);
        Assert.Equal(HttpStatusCode.NotFound, accept.StatusCode);

        var reject = await _client.PostAsync("/api/voice/proposals/no-such-id/reject", content: null);
        Assert.Equal(HttpStatusCode.NotFound, reject.StatusCode);

        var patch = await _client.PatchAsJsonAsync(
            "/api/voice/proposals/no-such-id", new { title = "x" });
        Assert.Equal(HttpStatusCode.NotFound, patch.StatusCode);
    }

    // -- GET /api/search/transcripts: FTS search + sanitization --------------------------------------------

    [Fact]
    public async Task TranscriptSearch_SanitizesGarbage_ReturnsEmptyNot500()
    {
        // Host vault starts empty → any query yields [] (and NEVER an FTS syntax error).
        var garbage = await _client.GetAsync("/api/search/transcripts?q=%22%20OR%201%3D1%20--");
        garbage.EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Array,
            (await garbage.Content.ReadFromJsonAsync<JsonElement>()).ValueKind);

        var missing = await _client.GetAsync("/api/search/transcripts?q=zz-nothing-matches-zz");
        missing.EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Array,
            (await missing.Content.ReadFromJsonAsync<JsonElement>()).ValueKind);

        // No query at all → sanitized to empty → [] (never an FTS parse error).
        var blank = await _client.GetAsync("/api/search/transcripts?q=");
        blank.EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Array,
            (await blank.Content.ReadFromJsonAsync<JsonElement>()).ValueKind);
    }

    // -- helpers ------------------------------------------------------------------------------------------

    /// <summary>Seeds one pending proposal through the host's durable proposal service.</summary>
    private async Task<VoiceProposal> SeedProposalAsync(string title)
    {
        var proposal = new VoiceProposal(
            Id: Guid.NewGuid().ToString("N"),
            Status: VoiceProposalStatus.Pending,
            Title: title,
            Notes: "seeded by the contract test",
            Due: null,
            TranscriptIds: ["t-api"],
            TranscriptExcerpt: "[t-api] seeded excerpt",
            TodoId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            DecidedAt: null);
        await Proposals.AppendProposalsAsync([proposal]);
        return proposal;
    }
}

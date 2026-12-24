using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// Proposal generation (§5.5 "every todo shows at least one AI-proposed next action"):
/// LLM path → strict parse → deterministic fallback on ANY failure. Runs against the
/// full rig with a stub LLM — malformed/unknown-handler/provider-down answers must
/// NEVER yield zero proposals and must never throw (§13: no models needed).
/// </summary>
public sealed class TodoProposalTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    // -- fallback determinism -------------------------------------------------------------------

    [Fact]
    public async Task Fallback_DueTodo_ProposesReminderAtNineUtcOnTheDueDate()
    {
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput(
            "Renew the passport", Due: "2030-03-15"));

        var proposals = TodoProposalService.Fallback(todo);

        var proposal = Assert.Single(proposals);
        Assert.Equal(ActionHandlerIds.TodoScheduleReminder, proposal.HandlerId);
        Assert.Contains("Renew the passport", proposal.Title, StringComparison.Ordinal);

        var context = proposal.Context!; // ProposedAction.Context is already a dictionary
        var dueAt = TodoActionContext.TryGetDueAt(context, out var parsed) ? parsed : default;
        Assert.Equal(new DateTimeOffset(2030, 3, 15, 9, 0, 0, TimeSpan.Zero), dueAt);
    }

    [Fact]
    public async Task Fallback_NoDueTodo_ProposesTextCopyOfTitleAndBody()
    {
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput(
            "Summarize the call", Body: "Long notes about the call."));

        var proposal = Assert.Single(TodoProposalService.Fallback(todo));
        Assert.Equal(ActionHandlerIds.TextCopy, proposal.HandlerId);

        var text = proposal.Context!["text"];
        Assert.Contains("Summarize the call", text, StringComparison.Ordinal);
        Assert.Contains("Long notes about the call.", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_MalformedLlmOutput_FallsBackToTheDeterministicProposal()
    {
        _rig.Llm.ResponseText = "I'm not sure, here's a cup of coffee ☕";

        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Buy milk"));
        var proposals = await _rig.Proposals.GenerateAsync(todo);

        var proposal = Assert.Single(proposals);
        Assert.Equal(ActionHandlerIds.TextCopy, proposal.HandlerId); // fallback, not the LLM
        Assert.DoesNotContain("Mock", proposal.Title, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Generate_UnknownHandlerInLlmOutput_FallsBack()
    {
        _rig.Llm.ResponseText = JsonSerializer.Serialize(new
        {
            proposals = new[]
            {
                new { handler = "make.coffee", title = "brew", context = new { strength = "strong" } },
            },
        });

        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Buy milk"));
        var proposals = await _rig.Proposals.GenerateAsync(todo);

        var proposal = Assert.Single(proposals);
        Assert.Equal(ActionHandlerIds.TextCopy, proposal.HandlerId);
    }

    [Fact]
    public async Task Generate_ProviderFault_FallsBack_NeverThrows()
    {
        _rig.Llm.Fault = new InvalidOperationException("provider exploded");

        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Buy milk"));
        var proposals = await _rig.Proposals.GenerateAsync(todo);

        var proposal = Assert.Single(proposals);
        Assert.Equal(ActionHandlerIds.TextCopy, proposal.HandlerId);
    }

    // -- ensure (attach) -------------------------------------------------------------------------

    [Fact]
    public async Task Ensure_AttachesProposal_AndIsIdempotent()
    {
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Ship Unit 1b"));

        var attached = await _rig.Proposals.EnsureProposalsAsync(todo.Id);
        Assert.Equal(1, attached);

        // A second Ensure must NOT duplicate — the existing TodoFollowUp request is
        // found via sourceRef and left alone.
        var again = await _rig.Proposals.EnsureProposalsAsync(todo.Id);
        Assert.Equal(0, again);

        // Phase 10D-2a: the proposal lives as a born-proposed TodoFollowUp REQUEST
        // (sourceRef = the todo id), NOT as a legacy todo_actions entry.
        var requests = await _rig.Requests.ListAsync("TodoFollowUp", "proposed", todo.Id, 0, 50);
        var request = Assert.Single(requests);
        var detail = await _rig.Requests.GetAsync("TodoFollowUp", request.Id);
        var action = Assert.Single(detail!.Actions);
        Assert.Equal(RequestActionStatus.Proposed, action.Status);

        // The todo itself carries no legacy pending action anymore.
        var updated = await _rig.Service.GetAsync(todo.Id);
        Assert.Empty(updated!.Actions);
    }

    [Fact]
    public async Task Ensure_UnknownTodo_ReturnsZero()
    {
        Assert.Equal(0, await _rig.Proposals.EnsureProposalsAsync("no-such-todo"));
    }

    // -- MockProvider end-to-end (§13: everything demoable without models) -------------------------

    [Fact]
    public async Task MockProvider_EndToEnd_CreateTodoAttachesValidDeterministicProposal()
    {
        // A proposal service wired to the REAL MockProvider (not the stub) — the
        // marker-dispatched mock path must produce a valid, attachable proposal.
        var proposals = new TodoProposalService(new MockLlmProvider(), _rig.Service,
            _rig.Requests, _rig.RequestRepository);
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Demo the pipeline"));

        var attached = await proposals.EnsureProposalsAsync(todo.Id);
        Assert.Equal(1, attached);

        // Phase 10D-2a: the proposal is a born-proposed TodoFollowUp REQUEST whose action
        // carries the Mock marker (skill text.copy) — never a legacy todo_actions entry.
        var requests = await _rig.Requests.ListAsync("TodoFollowUp", "proposed", todo.Id, 0, 50);
        var request = Assert.Single(requests);
        var detail = await _rig.Requests.GetAsync("TodoFollowUp", request.Id);
        var action = Assert.Single(detail!.Actions);
        Assert.Equal(ActionHandlerIds.TextCopy, action.Skill);
        Assert.StartsWith("Mock:", action.Summary, StringComparison.Ordinal);

        // The mock proposal is EXECUTABLE end-to-end: seed the skill contracts, approve
        // the request (02→03), run the real executor → the text lands on the clipboard.
        await _rig.Seeder.SeedDefaultsAsync();
        await _rig.Requests.ApproveAsync("TodoFollowUp", request.Id, null);
        var outcome = await _rig.RequestExecutor.ExecutePointerAsync(
            "TodoFollowUp", request.Id + "-action-01");
        Assert.Equal(ExecuteOutcomeStatus.Executed, outcome.Status);
        Assert.Equal(RequestStatus.Completed, outcome.Record!.Status); // last action terminal
        Assert.NotEmpty(_rig.Clipboard.Copied);
    }

    [Fact]
    public async Task MockProvider_DueTodo_ProposesReminder()
    {
        var proposals = new TodoProposalService(new MockLlmProvider(), _rig.Service,
            _rig.Requests, _rig.RequestRepository);
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("Renew soon", Due: "2030-06-01"));

        await proposals.EnsureProposalsAsync(todo.Id);

        // Phase 10D-2a: the reminder proposal is a request action (flat-YAML payload),
        // not a legacy todo_actions entry.
        var requests = await _rig.Requests.ListAsync("TodoFollowUp", "proposed", todo.Id, 0, 50);
        var request = Assert.Single(requests);
        var detail = await _rig.Requests.GetAsync("TodoFollowUp", request.Id);
        var action = Assert.Single(detail!.Actions);
        Assert.Equal(ActionHandlerIds.TodoScheduleReminder, action.Skill);

        // The dueAt (09:00 UTC on the due date — the fallback convention) rides in the payload.
        var payload = action.Payload ?? string.Empty;
        Assert.Contains("dueAt", payload, StringComparison.Ordinal);
        Assert.Contains("2030-06-01", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MockProvider_ChatEchoUnchanged_OnlyProposalRequestsAreSpecial()
    {
        // The marker never occurs in ordinary chat text — chat behavior is unchanged.
        var mock = new MockLlmProvider();
        var response = await mock.CompleteAsync(new LlmRequest(
            Messages: [new LlmMessage("user", "hello there")]));

        Assert.Equal("mock: hello there", response.Text);
    }
}
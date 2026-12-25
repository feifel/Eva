using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// Wave 5a (§16) facade projection tests: the wire-stable <see cref="ITodoService"/>
/// surface over the request pipeline — every legacy <c>/api/todos</c> field projects
/// from the ToDo request, the patch tri-state (null keeps / "" clears), delete =
/// discard (rejected, data folder kept) and the AddAction seam attaching to the
/// todo's OWN request. Service level on <see cref="TodoTestRig"/> (no HTTP).
/// </summary>
public sealed class TodoFacadeProjectionTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task Create_ProjectsEveryLegacyFieldOntoTheRequest()
    {
        var created = await _rig.Service.CreateAsync(new TodoCreateInput(
            "Projection check", "the body", Source: TodoSource.Voice,
            Project: "Eva", Due: "2030-05-01",
            Attachment: new TodoAttachment("image", "image/png", 42, "shot.png")));

        // The wire id IS the request id (yyyy-MM-dd-##### — the todo's day).
        Assert.Matches("^\\d{4}-\\d{2}-\\d{2}-\\d{5}$", created.Id);
        Assert.Equal("Projection check", created.Title);
        Assert.Equal("the body", created.Body);
        Assert.Equal(TodoStatus.Open, created.Status);
        Assert.Equal(TodoSource.Voice, created.Source);
        Assert.Equal("Eva", created.Project);
        Assert.Equal("2030-05-01", created.Due);
        Assert.NotNull(created.Attachment);
        Assert.Equal("image", created.Attachment!.Kind);
        Assert.Equal(42L, created.Attachment.SizeBytes);
        Assert.Empty(created.Actions); // no proposals yet (the guarantee fires on demand)

        // Under the hood: a born-REQUESTED ToDo request with the todo metadata extension.
        var detail = await _rig.Requests.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.NotNull(detail);
        Assert.Equal(RequestStatus.Requested, detail!.Request.Status);
        Assert.Contains("the body", detail.RequestMarkdown ?? string.Empty, StringComparison.Ordinal);
        Assert.False(detail.Request.TodoDone);
        Assert.Equal("voice", detail.Request.Source!.Kind);
    }

    [Fact]
    public async Task Patch_TriState_NullKeeps_EmptyClears_DoneIsTheVerificationFlag()
    {
        var created = await _rig.Service.CreateAsync(new TodoCreateInput(
            "Tri state", "initial body", Project: "Eva", Due: "2030-06-01"));

        // null = keep (only the title changes).
        var kept = await _rig.Service.PatchAsync(created.Id, new TodoPatchInput { Title = "Renamed" }, default);
        Assert.NotNull(kept);
        Assert.Equal("Renamed", kept!.Title);
        Assert.Equal("initial body", kept.Body);
        Assert.Equal("Eva", kept.Project);
        Assert.Equal("2030-06-01", kept.Due);

        // "" = clear (body/due/project).
        var cleared = await _rig.Service.PatchAsync(
            created.Id, new TodoPatchInput { Body = "", Due = "", Project = "" }, default);
        Assert.NotNull(cleared);
        Assert.Null(cleared!.Body);
        Assert.Null(cleared.Due);
        Assert.Null(cleared.Project);
        Assert.Equal("Renamed", cleared.Title); // untouched fields survive

        // status done — the user-verification flag, ORTHOGONAL to the request lifecycle.
        var done = await _rig.Service.PatchAsync(
            created.Id, new TodoPatchInput { Status = TodoStatus.Done }, default);
        Assert.Equal(TodoStatus.Done, done!.Status);
        var detail = await _rig.Requests.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.True(detail!.Request.TodoDone);
        Assert.Equal(RequestStatus.Requested, detail.Request.Status); // lifecycle untouched

        // Re-open.
        var reopened = await _rig.Service.PatchAsync(
            created.Id, new TodoPatchInput { Status = TodoStatus.Open }, default);
        Assert.Equal(TodoStatus.Open, reopened!.Status);
    }

    [Fact]
    public async Task Delete_IsDiscard_RejectedButDurable_AndTheSurface404s()
    {
        var created = await _rig.Service.CreateAsync(new TodoCreateInput("Discard me"));

        await _rig.Service.DeleteAsync(created.Id, default);

        // The wire surface reports it gone …
        Assert.Null(await _rig.Service.GetAsync(created.Id));
        var list = await _rig.Service.ListAsync(null, null, null, null, default);
        Assert.DoesNotContain(list, t => t.Id == created.Id);

        // … while the request is REJECTED and the data folder stays as the audit record.
        var row = await _rig.RequestRepository.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.NotNull(row);
        Assert.Equal("rejected", row!.Status);
        Assert.True(Directory.Exists(_rig.Vault.Resolve(row.Path)));
        Assert.Null(await _rig.RequestStore.FindPointerAsync(
            TodoRequestFacade.TaskType, created.Id, CancellationToken.None));
    }

    [Fact]
    public async Task AddAction_AttachesToTheOwRequest_WithTheConversationBinding()
    {
        var created = await _rig.Service.CreateAsync(new TodoCreateInput("Action target"));

        var updated = await _rig.Service.AddActionAsync(created.Id, new NewTodoAction(
            "text.copy", Title: "copy the thing",
            Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["text"] = "hello" }),
            ConversationId: "conv-77"), default);
        Assert.NotNull(updated);
        var action = Assert.Single(updated!.Actions);
        Assert.Equal("text.copy", action.HandlerId);
        Assert.Equal(TodoActionStatus.Pending, action.Status);
        Assert.Equal("conv-77", action.ConversationId);

        // The action lives in the todo's OWN request (the chat-confirm binding source).
        var detail = await _rig.Requests.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.NotNull(detail);
        var requestAction = Assert.Single(detail!.Actions);
        Assert.Equal("text.copy", requestAction.Skill);
        Assert.Contains("conv-77", requestAction.Payload ?? string.Empty, StringComparison.Ordinal);

        // The binding lookup resolves it — the dual-source chat confirmation's new leg.
        var bound = await _rig.RequestRepository.FindActionByConversationAsync("ToDo", "conv-77");
        Assert.NotNull(bound);
        Assert.Equal(created.Id, bound!.RequestId);
    }

    // -- m1 (Wave-5b code review): the approved-action wire mapping ------------------------------

    [Fact]
    public async Task ApprovedAction_ProjectsAsApproved_NotPending()
    {
        // m1: an action the pipeline approved (stage 03, executor has not booked the
        // outcome yet) must project as Approved — NOT as Pending. The ToDo band's
        // "Do it" 409s on approved actions (RequestActionExecutionService executes
        // Proposed only), so a wire reading approved as pending offered a button that
        // could never succeed.
        var created = await _rig.Service.CreateAsync(new TodoCreateInput("Approval check"));
        var proposed = await _rig.Requests.ProposeAsync(
            TodoRequestFacade.TaskType, created.Id,
            [new ProposeActionInput("text.copy", "copy the thing")]);
        Assert.Equal(RequestStatus.Proposed, proposed.Status);

        var approved = await _rig.Requests.ApproveAsync(
            TodoRequestFacade.TaskType, created.Id, null);
        Assert.Equal(RequestStatus.Approved, approved.Status);

        // The DETAIL projection (vault-first, FromActionRecord) …
        var detail = await _rig.Service.GetAsync(created.Id);
        Assert.NotNull(detail);
        var detailAction = Assert.Single(detail!.Actions);
        Assert.Equal(TodoActionStatus.Approved, detailAction.Status);
        Assert.Equal("approved", TodoVocabulary.ToWire(detailAction.Status));

        // … and the LIST projection (bulk mirror, FromActionRow) agree.
        var listRow = (await _rig.Service.ListAsync(null, null, null, null, default))
            .Single(t => t.Id == created.Id);
        var listAction = Assert.Single(listRow.Actions);
        Assert.Equal(TodoActionStatus.Approved, listAction.Status);
    }

    // -- body round-trip through the durable file (review MAJOR-3) ---------------------------------

    [Fact]
    public async Task Body_RoundTrips_ThroughTheDurableFile_EvenWithMarkdownHeadingsInside()
    {
        // Serialize writes the body RAW; TryParseBody must truncate ONLY at the
        // line-anchored "## Attachments" heading (the sole heading AppendReferences
        // emits). A body carrying its own "## " lines (a markdown note in a todo, a
        // voice excerpt) must survive the round-trip byte-identically — the old
        // parser truncated at the FIRST "## " line, so the detail view + list mirror
        // read the body back truncated.
        const string body = "first paragraph\n\n## Notes\n\nsecond paragraph\n\n### deeper\n\n- list item";

        var created = await _rig.Service.CreateAsync(new TodoCreateInput("Heading body", body));

        var detail = await _rig.Requests.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.NotNull(detail);
        var parsed = RequestDescriptionFile.TryParseBody(detail!.RequestMarkdown ?? string.Empty);
        Assert.Equal(body, parsed); // byte-identical round-trip

        // The wire list carries the same body.
        var listRow = (await _rig.Service.ListAsync(null, null, null, null, default))
            .Single(t => t.Id == created.Id);
        Assert.Equal(body, listRow.Body);
    }

    [Fact]
    public async Task Extend_AppendsToTheFullBody_NoTruncationOfMarkdownHeadings()
    {
        // The MAJOR-3 data-loss path: the extend note is appended to the body READ
        // BACK from the durable file — with a truncating parser the PATCH rewrote
        // request.md with the truncated body + note (text after the first "## "
        // line PERMANENTLY lost from the durable record).
        const string body = "top\n\n## Notes\n\nkeep me";

        var created = await _rig.Service.CreateAsync(new TodoCreateInput("Extend target", body));
        var extended = await _rig.Service.ExtendAsync(created.Id, "a follow-up note", null, null, default);

        Assert.NotNull(extended);
        Assert.Equal("top\n\n## Notes\n\nkeep me\n\na follow-up note", extended!.Body);

        // The durable file carries the FULL body + the note (re-parse confirms).
        var detail = await _rig.Requests.GetAsync(TodoRequestFacade.TaskType, created.Id);
        Assert.Equal(
            RequestDescriptionFile.TryParseBody(detail!.RequestMarkdown ?? string.Empty),
            extended.Body);
    }
}
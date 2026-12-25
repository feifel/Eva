using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Eva.Backend.Api;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Todos;
using Microsoft.Extensions.DependencyInjection;

namespace Eva.Tests;

/// <summary>
/// The action API surface through the real host (shared hermetic <see cref="EvaApiFactory"/>,
/// collection "eva-api"): proposal attach (validation matrix) and the single execution
/// path ("Do it" / chat confirmation) with 404/409/200 mapping, single-flight and the
/// end-to-end chat confirmation (§5.5, §6.8). Host assertions are id-scoped — the
/// factory host is shared with other collection members.
/// </summary>
[Collection("eva-api")]
public sealed class ActionApiTests
{
    private readonly HttpClient _client;
    private readonly EvaApiFactory _factory;

    /// <summary>camelCase (Web) JSON options — the SSE frames use camelCase property
    /// names, so the chat-frame records must deserialize case-insensitively.</summary>
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public ActionApiTests(EvaApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private ITodoService Todos => _factory.Services.GetRequiredService<ITodoService>();
    private TodoRepository Repository => _factory.Services.GetRequiredService<TodoRepository>();

    private async Task<TodoDto> CreateTodoAsync(string title = "api action target")
    {
        var response = await _client.PostAsJsonAsync("/api/todos", new { title });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<TodoDto>())!;
    }

    // -- attach: validation matrix ------------------------------------------------------------------

    [Fact]
    public async Task Attach_UnknownHandler_400WithErrorShape()
    {
        var todo = await CreateTodoAsync();

        var response = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new { handlerId = "make.coffee", title = "brew" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.NotNull(error);
        Assert.Contains("error", error!.Keys);
        Assert.Contains("make.coffee", error["error"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attach_NonObjectOrNestedContext_400()
    {
        var todo = await CreateTodoAsync();

        // Scalar context (not an object).
        var scalar = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new { handlerId = ActionHandlerIds.TextCopy, context = 42 });
        Assert.Equal(HttpStatusCode.BadRequest, scalar.StatusCode);

        // Nested object inside the context.
        var nested = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new { handlerId = ActionHandlerIds.TextCopy, context = new { inner = new { deep = "x" } } });
        Assert.Equal(HttpStatusCode.BadRequest, nested.StatusCode);

        // Null context value.
        var nullValue = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new { handlerId = ActionHandlerIds.TextCopy, context = new { text = (string?)null } });
        Assert.Equal(HttpStatusCode.BadRequest, nullValue.StatusCode);
    }

    [Fact]
    public async Task Attach_ReminderWithoutValidDueAt_400()
    {
        var todo = await CreateTodoAsync();

        var missing = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new { handlerId = ActionHandlerIds.TodoScheduleReminder, title = "remind" });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var invalid = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new { handlerId = ActionHandlerIds.TodoScheduleReminder, context = new { dueAt = "soon-ish" } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Attach_UnknownTodo_404()
    {
        var response = await _client.PostAsJsonAsync("/api/todos/no-such-todo/actions",
            new { handlerId = ActionHandlerIds.TextCopy, title = "x" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Attach_Valid_201_LocationAndActionDto()
    {
        var todo = await CreateTodoAsync();

        var response = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new
            {
                handlerId = ActionHandlerIds.TextCopy,
                title = "Copy the summary",
                context = new { text = "the summary" },
                conversationId = "conv-42",
            });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Headers.Location);

        var action = await response.Content.ReadFromJsonAsync<TodoActionDto>();
        Assert.NotNull(action);
        Assert.Equal(ActionHandlerIds.TextCopy, action!.HandlerId);
        Assert.Equal("Copy the summary", action.Title);
        Assert.Equal("pending", action.Status);
        Assert.Equal("conv-42", action.ConversationId);

        // Canonical JSON context (scalars as strings) — the durable shape.
        using var context = JsonDocument.Parse(action.Context!);
        Assert.Equal("the summary", context.RootElement.GetProperty("text").GetString());

        // The todo record carries it.
        var updated = await Todos.GetAsync(todo.Id);
        Assert.Contains(updated!.Actions, a => a.Id == action.Id);
    }

    // -- execute: 404/409/200 ----------------------------------------------------------------------

    [Fact]
    public async Task Execute_UnknownAction_404()
    {
        var response = await _client.PostAsync("/api/actions/no-such-action/execute", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Contains("error", error!.Keys);
    }

    [Fact]
    public async Task Execute_PendingReminder_200_ThenSecondExecute_409()
    {
        var todo = await CreateTodoAsync("Reminder target");
        var created = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new
            {
                handlerId = ActionHandlerIds.TodoScheduleReminder,
                title = "Remind me",
                context = new { dueAt = "2030-01-01T09:00:00Z" },
            });
        var action = (await created.Content.ReadFromJsonAsync<TodoActionDto>())!;

        // Wave 5a (§16): the action lives in the todo's OWN ToDo request — request
        // action ids are unique only WITHIN a request, so the execute endpoint needs
        // the ?todoId= context (without it the LEGACY todo_actions path runs).
        // First execute: the reminder handler validates + records (no platform deps).
        var first = await _client.PostAsync($"/api/actions/{action.Id}/execute?todoId={todo.Id}", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var result = await first.Content.ReadFromJsonAsync<ActionExecutionDto>();
        Assert.NotNull(result);
        Assert.True(result!.Success);
        Assert.Equal(action.Id, result.ActionId);
        Assert.Equal(todo.Id, result.TodoId);

        // Second execute: no longer pending → conflict (also blocks double-clicks).
        var second = await _client.PostAsync($"/api/actions/{action.Id}/execute?todoId={todo.Id}", null);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var conflict = await second.Content.ReadFromJsonAsync<Dictionary<string, string>>();
        Assert.Contains("error", conflict!.Keys);
    }

    // -- single-flight (service level, gated clipboard — deterministic, no sleeps) -------------------

    [Fact]
    public async Task Execute_SingleFlight_SecondConcurrentExecutionGetsConflict()
    {
        using var rig = new TodoTestRig();

        var todo = await rig.Service.CreateAsync(new TodoCreateInput("Single flight"));
        var updated = await rig.Service.AddActionAsync(todo.Id, new NewTodoAction(
            ActionHandlerIds.TextCopy, Title: "Copy", Context: TodoActionContext.Serialize(
                new Dictionary<string, string> { ["text"] = "x" })));
        var actionId = Assert.Single(updated!.Actions).Id;

        // Wave 5a (§16): the action lives in the todo's OWN ToDo request — the
        // direct execution seam takes (taskType, requestId, actionId) and executes
        // ONLY that action (the request's stage does not move).
        // Gate the clipboard: the FIRST execution parks inside the handler.
        rig.Clipboard.Gate = true;
        var first = rig.RequestExecution.ExecuteAsync(
            TodoRequestFacade.TaskType, todo.Id, actionId);

        await rig.Clipboard.TaskEntered.Task; // deterministic: the first execution is underway

        // A second request while the first is in flight → conflict, exactly once.
        var second = await rig.RequestExecution.ExecuteAsync(
            TodoRequestFacade.TaskType, todo.Id, actionId);
        Assert.Equal(ActionExecutionStatus.Conflict, second.Status);
        Assert.Contains("being executed", second.ConflictReason, StringComparison.Ordinal);

        rig.Clipboard.ReleaseCopy();
        var firstResult = await first;
        Assert.Equal(ActionExecutionStatus.Completed, firstResult.Status);
        Assert.True(firstResult.Success);
        Assert.Equal(["x"], rig.Clipboard.Copied); // copied EXACTLY once

        // After completion the action is executed — further executes conflict too
        // (the request itself stays proposed; siblings would still be executable).
        var third = await rig.RequestExecution.ExecuteAsync(
            TodoRequestFacade.TaskType, todo.Id, actionId);
        Assert.Equal(ActionExecutionStatus.Conflict, third.Status);
    }

    // -- chat confirmation end-to-end through the real host --------------------------------------------

    [Fact]
    public async Task ChatConfirm_BoundAction_ExecutesViaApiAndReportsDone()
    {
        // 1. Create a conversation through the real chat stream (MockProvider echo).
        var conversationId = await StartConversationAsync("hello there");

        // 2. Attach a proposal bound to that conversation. todo.schedule_reminder is the
        //    headless-safe handler (it validates + records, no clipboard/browser process),
        //    so the host test never depends on wl-copy/xclip/xdg-open being installed.
        var todo = await CreateTodoAsync("Chat confirm target");
        var attached = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new
            {
                handlerId = ActionHandlerIds.TodoScheduleReminder,
                title = "Remind me to follow up",
                context = new { dueAt = "2030-01-01T09:00:00Z" },
                conversationId,
            });
        var action = (await attached.Content.ReadFromJsonAsync<TodoActionDto>())!;

        // 3. The confirmation phrase executes it — through the SAME single-flight path.
        var frames = await PostChatStreamAsync("ok, please do this", conversationId);
        var answer = string.Join("", frames
            .Where(f => f.Type == "chat-token")
            .Select(f => f.Payload?.Text));

        Assert.Contains("Done", answer, StringComparison.Ordinal);
        Assert.Contains("Remind me to follow up", answer, StringComparison.Ordinal);
        Assert.Contains(frames, f => f.Type == "chat-done");
        Assert.DoesNotContain(frames, f => f.Type == "chat-error");

        // The outcome is durable on the todo.
        var updated = await Todos.GetAsync(todo.Id);
        var executed = updated!.Actions.Single(a => a.Id == action.Id);
        Assert.Equal(TodoActionStatus.Executed, executed.Status);
    }

    [Fact]
    public async Task ChatConfirm_UnboundConversation_ClarifiesWithoutExecuting()
    {
        // A pending action exists, bound to some OTHER conversation.
        var todo = await CreateTodoAsync("Unbound target");
        var attached = await _client.PostAsJsonAsync($"/api/todos/{todo.Id}/actions",
            new
            {
                handlerId = ActionHandlerIds.TextCopy,
                title = "Untouched",
                context = new { text = "x" },
                conversationId = "some-other-conversation",
            });
        var action = (await attached.Content.ReadFromJsonAsync<TodoActionDto>())!;

        // A FRESH conversation confirms — nothing may execute.
        var frames = await PostChatStreamAsync("ok, please do this", null);
        var answer = string.Join("", frames
            .Where(f => f.Type == "chat-token")
            .Select(f => f.Payload?.Text));

        Assert.Contains("No pending action proposals", answer, StringComparison.Ordinal);
        Assert.DoesNotContain("mock:", answer, StringComparison.Ordinal); // no LLM echo either

        var updated = await Todos.GetAsync(todo.Id);
        Assert.Equal(TodoActionStatus.Pending, updated!.Actions.Single(a => a.Id == action.Id).Status);
    }

    // -- helpers --------------------------------------------------------------------------------------

    private async Task<string> StartConversationAsync(string text)
    {
        var frames = await PostChatStreamAsync(text, null);
        var conversation = frames.FirstOrDefault(f => f.Type == "chat-conversation");
        var id = conversation?.Payload?.ConversationId;
        Assert.False(string.IsNullOrWhiteSpace(id));
        return id!;
    }

    private async Task<List<ChatFrame>> PostChatStreamAsync(string text, string? conversationId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat/stream")
        {
            Content = JsonContent.Create<object>(new { text, conversationId }),
        };
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var frames = new List<ChatFrame>();
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);

        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
                continue;

            var frame = JsonSerializer.Deserialize<ChatFrame>(line["data: ".Length..], WebJson);
            if (frame is null)
                continue;
            frames.Add(frame);

            if (frame.Type is "chat-done" or "chat-error")
                break;
        }
        return frames;
    }

    // SSE envelope as the server writes it (ServerEvent + chat payload).
    private sealed record ChatFrame(string Type, FramePayload? Payload);
    private sealed record FramePayload(string? ConversationId, string? MessageId, string? Text, string? Error, string? Source);
}
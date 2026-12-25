using Eva.Backend.Services.Todos;

namespace Eva.Tests;

/// <summary>
/// Unit tests for the Wave 4-prep image-attachment persistence (service level,
/// <see cref="TodoTestRig"/> — no HTTP, no models): the images land in the todo's OWN
/// ToDo request data folder (Wave 5a, §16), the folder stays self-contained and the
/// <c>todo.create</c> action carries the reference. The mock proposal never offers
/// <c>todo.create</c>, so the payload path uses the configurable stub (§13).
/// </summary>
public sealed class TodoAttachmentTests : IDisposable
{
    private readonly TodoTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    [Fact]
    public async Task EnsureProposals_WithImages_PersistsThem_AndTheTodoCreateActionCarriesTheReference()
    {
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("screenshot todo"));

        // A stub proposing todo.create — the mock proposes text.copy/reminder only,
        // and the payload-reference path needs a controllable answer.
        _rig.Llm.ResponseText = """
            {"proposals":[{"handler":"todo.create","title":"Follow up on the screenshot",
             "context":{"project":"Eva"}}]}
            """;

        var proposals = new TodoProposalService(
            _rig.Llm, _rig.Service, _rig.Requests, _rig.RequestRepository,
            vault: _rig.Vault);

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        var count = await proposals.EnsureProposalsAsync(
            todo.Id, [new TodoImageAttachment("screenshot.png", png)], CancellationToken.None);

        Assert.Equal(1, count);

        // The image landed in the request's data folder (sanitized name, real bytes)…
        var dataRoot = Path.Combine(_rig.Root, "requests", "ToDo", "Data");
        var pngPath = Directory.EnumerateFiles(
            dataRoot, "screenshot.png", SearchOption.AllDirectories).SingleOrDefault();
        Assert.NotNull(pngPath);
        Assert.Equal(png, await File.ReadAllBytesAsync(pngPath!));

        // …the folder stays self-contained: request.md references it (§6.10)…
        var requestMd = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(pngPath!)!, "..", "request.md"));
        Assert.Contains("## Attachments", await File.ReadAllTextAsync(requestMd));

        // …and the todo.create action's payload carries the relative reference.
        var actionMd = Directory.EnumerateFiles(
            dataRoot, "action-01.md", SearchOption.AllDirectories).SingleOrDefault();
        Assert.NotNull(actionMd);
        Assert.Contains(
            "attachments: \"attachments/screenshot.png\"",
            await File.ReadAllTextAsync(actionMd!));
    }

    [Fact]
    public async Task EnsureProposals_WithoutAVault_DegradesHonestly_NeverThrows()
    {
        // Chat-only rigs construct TodoProposalService without a vault — images must
        // not crash the proposal guarantee (logged, skipped, best effort).
        var todo = await _rig.Service.CreateAsync(new TodoCreateInput("no vault todo"));
        var proposals = new TodoProposalService(
            _rig.Llm, _rig.Service, _rig.Requests, _rig.RequestRepository);

        var count = await proposals.EnsureProposalsAsync(
            todo.Id, [new TodoImageAttachment("screenshot.png", [1, 2, 3])], CancellationToken.None);

        Assert.Equal(1, count); // the proposal guarantee holds — persistence is best effort
    }
}
using System.Text.Json;
using Eva.Backend.Abstractions;
using Eva.Backend.Services.Actions;
using Eva.Backend.Services.Audio;
using Eva.Backend.Services.Llm;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.State;
using Eva.Backend.Services.Storage;
using Eva.Backend.Services.Storage.Vault;
using Eva.Backend.Services.Todos;
using Eva.Backend.Services.Voice;
using Microsoft.Data.Sqlite;

namespace Eva.Tests;

/// <summary>
/// Hermetic Audio→TODO test rig (§5.4, Phase 5 Unit 2): temp vault + SQLite cache +
/// event hub + the FULL voice pipeline (transcript vault service, proposal service,
/// extraction service, capture driver) against in-memory fakes — the FakeSidecarStub
/// answers STT, the StubLlmProvider answers the extraction prompt, and the E2E fixture
/// seam feeds a WAV in place of the microphone. No processes, no models, no network
/// (§13 MockProvider discipline).
/// </summary>
internal sealed class VoiceTodoTestRig : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), $"eva-voicetodo-test-{Guid.NewGuid():N}");
    public string VaultRoot => Path.Combine(Root, "vault");

    public EvaCache Cache { get; }
    public VaultStore Vault { get; }
    public EvaEventHub Hub { get; } = new();
    public EvaStateService State { get; } = new();

    public VoiceTodoRepository VoiceRepo { get; }
    public TodoRepository TodoRepo { get; }
    public TodoVaultService TodoVault { get; }

    /// <summary>The LEGACY todo service — kept for the migration/interim paths only;
    /// the production todo surface is <see cref="Facade"/> (Wave 5a, §16).</summary>
    public TodoService TodoSvc { get; }

    /// <summary>Wave 5a (§16): the production todo surface — the wire-stable facade
    /// over the request pipeline (todos ARE ToDo requests).</summary>
    public TodoRequestFacade Facade { get; }
    public StubLlmProvider Llm { get; } = new();
    public TodoProposalService TodoProposals { get; }
    public TranscriptVaultService Transcripts { get; }
    public VoiceTodoProposalService ProposalSvc { get; }
    public VoiceTodoExtractionService Extraction { get; }

    // Request pipeline (Phase 10D-2a) — extraction now persists BORN-PROPOSED Voice
    // requests (CreateWithProposalAsync) instead of legacy voice/proposals.json entries.
    public RequestVaultStore RequestStore { get; }
    public RequestRepository RequestRepository { get; }
    public RequestPipelineService Requests { get; }

    public FakeSidecarStub SidecarStub { get; } = new();
    public AudioTodoService AudioTodo { get; }

    /// <param name="options">
    /// Capture/extraction options (tests pass the E2E fixture seam; the default is a
    /// plain 30 s-chunk configuration). The SAME instance is handed to the capture
    /// driver and the extraction service — production DI binds once at startup.
    /// </param>
    public VoiceTodoTestRig(VoiceTodoOptions? options = null)
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(VaultRoot);
        Cache = new EvaCache(Path.Combine(Root, "cache.db"));
        Cache.InitializeAsync().GetAwaiter().GetResult();
        Vault = new VaultStore(VaultRoot, hashes: new SqliteRecordHashStore(Cache));
        Vault.EnsureRepositoryAsync().GetAwaiter().GetResult();

        VoiceRepo = new VoiceTodoRepository(Cache);
        TodoRepo = new TodoRepository(Cache);
        TodoVault = new TodoVaultService(Vault, TodoRepo);
        TodoSvc = new TodoService(TodoVault, TodoRepo, Hub);

        // Request pipeline — Wave 5a (§16): the todo surface IS the facade over the
        // pipeline (extraction files ToDo requests directly, source=voice); the legacy
        // voice/proposals.json store stays frozen/consumed (migration lives in
        // RequestTestRig).
        RequestStore = new RequestVaultStore(Vault);
        RequestRepository = new RequestRepository(Cache);
        Requests = new RequestPipelineService(RequestStore, RequestRepository, Hub,
            new RequestOptions());
        Facade = new TodoRequestFacade(Requests, RequestRepository);

        TodoProposals = new TodoProposalService(Llm, Facade, Requests, RequestRepository);
        Transcripts = new TranscriptVaultService(Vault, VoiceRepo);
        ProposalSvc = new VoiceTodoProposalService(Vault, VoiceRepo, Facade, TodoProposals, Hub);

        var captureOptions = options ?? new VoiceTodoOptions();
        Extraction = new VoiceTodoExtractionService(VoiceRepo, Llm, captureOptions,
            Requests, RequestRepository, TodoProposals);

        // Capture driver: the E2E fixture seam stands in for the microphone; the STT
        // client rides the in-memory sidecar stub (fixed URL — no process ever).
        var capture = new FakeAudioCaptureProvider();
        var client = new VoiceSidecarClient(StubVoiceSidecarHost.FixedUrl, SidecarStub);
        var voiceOptions = new VoiceSidecarOptions { PythonPath = "python", AppPath = "app.py" };
        AudioTodo = new AudioTodoService(
            capture, capture, client, voiceOptions, new VoiceSttOptions(), captureOptions, Transcripts, State, Hub);
    }

    public void Dispose()
    {
        try { AudioTodo.SetEnabledAsync(false, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Exception) { /* best effort */ }
        EvaCache.GcTryDelete(Path.Combine(Root, "cache.db"));
        TestDirectory.Delete(Root);
        Hub.Shutdown();
    }
}


/// <summary>
/// Audio→TODO unit + pipeline tests (§5.4, Phase 5 Unit 2). Two layers:
/// <list type="bullet">
///   <item>the trailing-silence trim algorithm, driven directly (internal seam);</item>
///   <item>the FULL pipeline on the hermetic <see cref="VoiceTodoTestRig"/> —
///     fixture WAV → chunk flush → STT (stub) → transcript vault+cache → extraction
///     (stub LLM) → proposals → accept/reject/edit — plus the SSE/indicator contract.</item>
/// </list>
/// No processes, no models, no network (§13).
/// </summary>
public sealed class VoiceTodoTests
{
    // -- helpers -------------------------------------------------------------------------------

    /// <summary>PCM 16 kHz mono 16-bit: <paramref name="toneSeconds"/> of sine + <paramref name="silenceSeconds"/> of zeros.</summary>
    private static byte[] BuildPcm(double toneSeconds, double silenceSeconds, double amplitude = 0.3)
    {
        var toneSamples = (int)(AudioTodoService.CaptureSampleRateHz * toneSeconds);
        var silenceSamples = (int)(AudioTodoService.CaptureSampleRateHz * silenceSeconds);
        var pcm = new byte[(toneSamples + silenceSamples) * 2];
        for (var i = 0; i < toneSamples; i++)
        {
            var sample = (short)(Math.Sin(2 * Math.PI * 440 * i / AudioTodoService.CaptureSampleRateHz)
                                 * amplitude * short.MaxValue);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2, 2), sample);
        }
        return pcm;
    }

    private static VoiceTodoOptions E2EOptions(string fixtureWavPath, string? transcriptOverride = null) =>
        new()
        {
            ChunkSeconds = 1,
            E2E = new VoiceTodoE2EOptions
            {
                Enabled = true,
                FixtureWavPath = fixtureWavPath,
                TranscriptOverride = transcriptOverride,
            },
        };

    /// <summary>Writes a 1 s 16 kHz fixture WAV into a standalone temp dir (options are
    /// constructor-bound, so the fixture must exist BEFORE the rig is built) and returns
    /// its path; callers delete the dir when done.</summary>
    private static string WriteStandaloneFixture(double amplitude = 0.3)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"eva-voicetodo-fixture-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "fixture.wav");
        File.WriteAllBytes(path, FakeSidecarStub.BuildToneWav(
            AudioTodoService.CaptureSampleRateHz, 1.0, amplitude));
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        TestDirectory.Delete(path);
    }

    /// <summary>Polls <paramref name="probe"/> until it yields a satisfying value (or the timeout hits).</summary>
    private static async Task<T> WaitForAsync<T>(
        Func<Task<T>> probe, Func<T, bool> satisfied, TimeSpan timeout, string what)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var value = await probe();
            if (satisfied(value))
                return value;
            await Task.Delay(50);
        }
        throw new TimeoutException($"{what} did not materialize within {timeout.TotalSeconds:0.#} s");
    }

    /// <summary>Drains SSE frames from a hub subscription for <paramref name="window"/>.</summary>
    private static async Task<List<JsonElement>> DrainFramesAsync(
        System.Threading.Channels.Channel<string> channel, TimeSpan window)
    {
        var frames = new List<JsonElement>();
        var deadline = DateTime.UtcNow + window;
        while (DateTime.UtcNow < deadline)
        {
            while (channel.Reader.TryRead(out var frame))
                frames.Add(JsonDocument.Parse(frame).RootElement.Clone());
            await Task.Delay(25);
        }
        return frames;
    }

    private static List<JsonElement> FramesOfType(List<JsonElement> frames, string type) =>
        frames.Where(f => f.GetProperty("type").GetString() == type).ToList();

    /// <summary>Vault-path of the daily transcript file for <paramref name="startedAt"/>.</summary>
    private static string TranscriptVaultFile(VoiceTodoTestRig rig, DateTimeOffset startedAt) =>
        Path.Combine(rig.VaultRoot,
            TranscriptVaultService.TranscriptFilePath(startedAt).Replace('/', Path.DirectorySeparatorChar));

    // -- trailing-silence trim (internal algorithm, exact) -----------------------------------------

    [Fact]
    public void TrimTrailingSilence_CutsSilentTail_KeepsSpeech()
    {
        var pcm = BuildPcm(toneSeconds: 1.0, silenceSeconds: 1.0);
        var trimmed = AudioTodoService.TrimTrailingSilence(pcm, AudioTodoService.CaptureSampleRateHz);

        Assert.True(trimmed.Length < pcm.Length, "the silent tail must be cut");
        var keptSeconds = trimmed.Length / (double)AudioTodoService.BytesPerSecond;
        Assert.InRange(keptSeconds, 0.9, 1.6);
    }

    [Fact]
    public void TrimTrailingSilence_PureSilence_ReturnsEmpty()
    {
        var pcm = BuildPcm(toneSeconds: 0.0, silenceSeconds: 1.0);
        var trimmed = AudioTodoService.TrimTrailingSilence(pcm, AudioTodoService.CaptureSampleRateHz);

        // Nothing was said — empty, so the flush floor drops it without an STT call.
        Assert.Empty(trimmed);
    }

    [Fact]
    public void TrimTrailingSilence_ShortUtteranceEndingQuietly_IsKept()
    {
        // 0.2 s of speech + a long silent tail — the min-kept floor must NOT eat the
        // utterance even though the tail scan would cut past it.
        var pcm = BuildPcm(toneSeconds: 0.2, silenceSeconds: 2.0);
        var trimmed = AudioTodoService.TrimTrailingSilence(pcm, AudioTodoService.CaptureSampleRateHz);

        var keptSeconds = trimmed.Length / (double)AudioTodoService.BytesPerSecond;
        Assert.InRange(keptSeconds, AudioTodoService.MinKeptSeconds, AudioTodoService.MinKeptSeconds + 0.2);
        Assert.NotEmpty(trimmed);
    }

    // -- capture pipeline (fixture → STT → vault + cache + SSE + indicator) ----------------------

    [Fact]
    public async Task FixturePipeline_OverrideText_ReachesVaultCacheAndSse()
    {
        var fixture = WriteStandaloneFixture();
        try
        {
            using var rig = new VoiceTodoTestRig(E2EOptions(fixture, "remind me to review the quarterly report"));
            var channel = rig.Hub.Subscribe();
            try
            {
                var snapshot = await rig.AudioTodo.SetEnabledAsync(true);
                Assert.True(snapshot.Enabled);
                Assert.True(snapshot.Capturing);
                Assert.True(rig.State.AudioRecording, "the indicator mirrors the ACTUAL capture loop");

                // The fixture flushes one 1 s chunk → override text lands in cache + vault.
                var hits = await WaitForAsync(
                    async () => await rig.VoiceRepo.SearchTranscriptsAsync("quarterly", 10),
                    h => h.Count > 0, TimeSpan.FromSeconds(15), "the transcript");
                Assert.Equal("remind me to review the quarterly report", hits[0].Text);
                Assert.Equal("auto", hits[0].Language); // STT default (Wave 1 addendum): sidecar echo
                Assert.Null(hits[0].ExtractedAt); // watermark untouched until extraction runs

                // SSE: voice-transcript + the audio-todo-state flips.
                var frames = await DrainFramesAsync(channel, TimeSpan.FromSeconds(2));
                var transcriptEvents = FramesOfType(frames, "voice-transcript");
                Assert.Contains(transcriptEvents, e =>
                    e.GetProperty("payload").GetProperty("text").GetString()
                        == "remind me to review the quarterly report");
                Assert.NotEmpty(FramesOfType(frames, "audio-todo-state"));

                // Toggle off: capture stops within one boundary, the indicator follows.
                var off = await rig.AudioTodo.SetEnabledAsync(false);
                Assert.False(off.Enabled);
                Assert.False(off.Capturing);
                Assert.False(rig.State.AudioRecording);
                Assert.NotNull(off.LastChunkAt);

                // Vault: the daily JSONL exists and carries the line (§6.1: the audio itself NEVER).
                var dayDir = Path.Combine(rig.VaultRoot, "voice", "transcripts");
                Assert.True(Directory.Exists(dayDir), "the transcripts dir must exist in the vault");
                var dayFile = Directory.GetFiles(dayDir, "*.jsonl").Single();
                var lines = await File.ReadAllLinesAsync(dayFile);
                Assert.Contains(lines, l => l.Contains("remind me to review the quarterly report"));
                Assert.DoesNotContain(Directory.GetFiles(rig.VaultRoot, "*", SearchOption.AllDirectories),
                    f => f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                rig.Hub.Unsubscribe(channel);
            }
        }
        finally
        {
            TryDeleteDir(Path.GetDirectoryName(fixture)!);
        }
    }

    [Fact]
    public async Task FixturePipeline_WithoutOverride_UsesSidecarStubStt()
    {
        var fixture = WriteStandaloneFixture();
        try
        {
            using var rig = new VoiceTodoTestRig(E2EOptions(fixture)); // no transcript override
            await rig.AudioTodo.SetEnabledAsync(true);

            // The stub answers every transcription with this exact text.
            var hits = await WaitForAsync(
                async () => await rig.VoiceRepo.SearchTranscriptsAsync("transcript", 10),
                h => h.Count > 0, TimeSpan.FromSeconds(15), "the stub STT transcript");
            Assert.Equal("fake sidecar transcript", hits[0].Text);

            // A real POST /v1/audio/transcriptions went through the stub (§6.5 contract).
            Assert.Contains(rig.SidecarStub.Requests,
                r => r.Method == HttpMethod.Post
                     && r.RequestUri!.AbsolutePath == "/v1/audio/transcriptions");

            await rig.AudioTodo.SetEnabledAsync(false);
            Assert.True(rig.AudioTodo.SttAvailable);
        }
        finally
        {
            TryDeleteDir(Path.GetDirectoryName(fixture)!);
        }
    }

    [Fact]
    public async Task FixturePipeline_SilenceOnly_NoSttCallNoTranscript()
    {
        var fixture = WriteStandaloneFixture(amplitude: 0.0);
        try
        {
            using var rig = new VoiceTodoTestRig(E2EOptions(fixture));
            await rig.AudioTodo.SetEnabledAsync(true);

            // Give the loop time for a full fixture pass + flush attempt (chunk = 1 s).
            await Task.Delay(TimeSpan.FromSeconds(3));
            await rig.AudioTodo.SetEnabledAsync(false);

            Assert.DoesNotContain(rig.SidecarStub.Requests,
                r => r.Method == HttpMethod.Post
                     && r.RequestUri!.AbsolutePath == "/v1/audio/transcriptions");
            var unextracted = await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20);
            Assert.Empty(unextracted); // nothing said → nothing persisted, nothing to extract
        }
        finally
        {
            TryDeleteDir(Path.GetDirectoryName(fixture)!);
        }
    }

    [Fact]
    public async Task Toggle_DefaultsOff_IndicatorIdle()
    {
        using var rig = new VoiceTodoTestRig(); // default options: E2E disabled, 30 s chunks

        Assert.False(rig.AudioTodo.Enabled);
        Assert.False(rig.AudioTodo.Capturing);
        Assert.False(rig.State.AudioRecording);
        Assert.Null(rig.AudioTodo.SttAvailable); // never probed until the first enable
        Assert.Equal("auto", rig.AudioTodo.Language); // STT default (Wave 1 addendum): auto-detection

        // Toggling the already-off feature is a no-op (no probe, no loop).
        var snapshot = await rig.AudioTodo.SetEnabledAsync(false);
        Assert.False(snapshot.Enabled);
        Assert.Null(rig.AudioTodo.SttAvailable);
    }

    // -- extraction pass (stub LLM answers the voice marker) ---------------------------------------

    private const string ValidExtractionAnswer =
        """{"proposals":[{"title":"Review the quarterly report","notes":"as spoken"}]}""";

    private static VoiceTranscript SeedTranscript(
        VoiceTodoTestRig rig, string id, string text, DateTimeOffset? startedAt = null)
    {
        var start = startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-5);
        return new VoiceTranscript(id, start, start.AddSeconds(30), "en", text);
    }

    [Fact]
    public async Task Extraction_CreatesToDoRequest_SourceVoice()
    {
        using var rig = new VoiceTodoTestRig();
        await rig.Transcripts.AppendAsync(
            SeedTranscript(rig, "t1", "remind me to review the quarterly report"));
        rig.Llm.ResponseText = ValidExtractionAnswer;

        var channel = rig.Hub.Subscribe();
        try
        {
            var created = await rig.Extraction.TickOnceAsync();

            Assert.Equal(1, created);

            // Wave 5a (§16): the extraction pass files a ToDo REQUEST directly
            // (source=voice, source.reference = the first transcript id) — the todo
            // IS the request now; the legacy voice/proposals.json store stays frozen.
            var requests = await rig.Requests.ListAsync("ToDo", null, "t1", 0, 50);
            var request = Assert.Single(requests);
            Assert.Equal("Review the quarterly report", request.Subject);
            var detail = await rig.Requests.GetAsync("ToDo", request.Id);
            Assert.NotNull(detail);
            Assert.Equal(RequestStatus.Proposed, detail.Request.Status); // proposal pass fired
            Assert.Equal("voice", detail.Request.Source.Kind);
            Assert.Equal("t1", detail.Request.Source.Reference);

            // The ≥1-proposal guarantee rides the extraction pass (best effort): the
            // stub's extraction answer is NOT a valid proposal answer → the parser
            // rejects → the deterministic fallback (no due → text.copy) attaches.
            var action = Assert.Single(detail.Actions);
            Assert.Equal(ActionHandlerIds.TextCopy, action.Skill);
            Assert.Equal(RequestActionStatus.Proposed, action.Status);

            // request.md = notes + transcript excerpt (the legacy accept path's body
            // composition — the todo keeps its voice origin in the body too).
            Assert.Contains("as spoken", detail.RequestMarkdown ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("remind me to review the quarterly report",
                detail.RequestMarkdown ?? string.Empty, StringComparison.Ordinal);

            // The legacy store stays untouched: no proposals.json, no cache rows.
            Assert.False(File.Exists(Path.Combine(rig.VaultRoot, "voice", "proposals.json")));
            Assert.Empty(await rig.ProposalSvc.ListAsync(null, 10));

            // SSE: the request-updated (proposed) event is announced.
            var frames = await DrainFramesAsync(channel, TimeSpan.FromSeconds(1));
            Assert.Contains(FramesOfType(frames, "request-updated"), e =>
                e.GetProperty("payload").GetProperty("kind").GetString() == "proposed"
                && e.GetProperty("payload").GetProperty("id").GetString() == request.Id);

            // The batch is marked extracted — the next tick has nothing to do.
            Assert.Empty(await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20));
            Assert.Equal(0, await rig.Extraction.TickOnceAsync());
        }
        finally
        {
            rig.Hub.Unsubscribe(channel);
        }
    }

    [Fact]
    public async Task Extraction_DedupesNormalizedTitles_AgainstProposalsAndTodos()
    {
        using var rig = new VoiceTodoTestRig();
        rig.Llm.ResponseText = ValidExtractionAnswer;

        // Same transcript twice → the second title normalizes to the first's.
        await rig.Transcripts.AppendAsync(SeedTranscript(rig, "t1", "first utterance"));
        await rig.Transcripts.AppendAsync(SeedTranscript(rig, "t2", "second utterance"));
        Assert.Equal(1, await rig.Extraction.TickOnceAsync());

        // A NEW transcript whose answer would repeat the same normalized title
        // (case/punctuation-insensitive) must NOT duplicate — the dedupe window now
        // includes the LIVE voice-originated ToDo request subjects (Wave 5a: the
        // extraction files ToDo requests directly, so those ARE the window).
        await rig.Transcripts.AppendAsync(SeedTranscript(rig, "t3", "third utterance"));
        rig.Llm.ResponseText =
            """{"proposals":[{"title":"review THE quarterly report!","notes":"repeat"}]}""";
        Assert.Equal(0, await rig.Extraction.TickOnceAsync());

        var requests = await rig.Requests.ListAsync("ToDo", null, null, 0, 50);
        Assert.Single(requests);
        // Both later transcripts are still consumed (marked extracted), no pile-up.
        Assert.Empty(await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20));
    }

    [Fact]
    public async Task Extraction_OversizedTitle_IsCapped_StillFilesTheRequest()
    {
        using var rig = new VoiceTodoTestRig();
        // Review-10E observation (same defect class as the collector capping fix): an
        // over-limit title must NOT silently fail every draft — it is capped (ellipsis
        // INSIDE the limit) and the request is filed.
        var longTitle = new string('x', RequestLimits.MaxSubjectLength + 500);
        rig.Llm.ResponseText = $$"""{"proposals":[{"title":"{{longTitle}}","notes":"long"}]}""";
        await rig.Transcripts.AppendAsync(SeedTranscript(rig, "t1", "an over-long request"));
        Assert.Equal(1, await rig.Extraction.TickOnceAsync());
        var hit = Assert.Single(await rig.Requests.ListAsync("ToDo", null, null, 0, 50));
        Assert.NotNull(hit.Subject);
        Assert.True(hit.Subject.Length <= RequestLimits.MaxSubjectLength,
            $"subject length {hit.Subject.Length} exceeds the limit");
        Assert.EndsWith("…", hit.Subject);
    }

    [Fact]
    public async Task Extraction_MalformedAnswer_SkipsBatchAndMarksExtracted()
    {
        using var rig = new VoiceTodoTestRig();
        await rig.Transcripts.AppendAsync(SeedTranscript(rig, "t1", "something was said"));
        rig.Llm.ResponseText = "Sorry, I cannot help with that."; // not JSON at all

        var created = await rig.Extraction.TickOnceAsync(); // must NOT throw

        Assert.Equal(0, created);
        Assert.Empty(await rig.ProposalSvc.ListAsync(null, 10));
        Assert.Empty(await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20)); // skipped, not retried
    }

    [Fact]
    public async Task Extraction_ProviderFault_LeavesBatchForRetry()
    {
        using var rig = new VoiceTodoTestRig();
        await rig.Transcripts.AppendAsync(SeedTranscript(rig, "t1", "something was said"));
        rig.Llm.Fault = new InvalidOperationException("provider down");

        var created = await rig.Extraction.TickOnceAsync(); // must NOT throw

        Assert.Equal(0, created);
        var unextracted = await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20);
        Assert.Single(unextracted); // provider failure → retry next tick

        rig.Llm.Fault = null;
        rig.Llm.ResponseText = ValidExtractionAnswer;
        Assert.Equal(1, await rig.Extraction.TickOnceAsync()); // the retry succeeds
        Assert.Empty(await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20));
    }

    [Fact]
    public async Task Extraction_EmptyProposalList_IsAValidAnswer()
    {
        using var rig = new VoiceTodoTestRig();
        await rig.Transcripts.AppendAsync(SeedTranscript(rig, "t1", "just small talk"));
        rig.Llm.ResponseText = """{"proposals":[]}""";

        var created = await rig.Extraction.TickOnceAsync(); // speech without a todo = OK

        Assert.Equal(0, created);
        Assert.Empty(await rig.ProposalSvc.ListAsync(null, 10));
        Assert.Empty(await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20));
    }

    // -- proposal lifecycle (accept / reject / edit) ------------------------------------------------

    private static VoiceProposal SeedProposal(VoiceTodoTestRig rig, string title = "voice idea") =>
        new(Id: Guid.NewGuid().ToString("N"),
            Status: VoiceProposalStatus.Pending,
            Title: title,
            Notes: "seeded",
            Due: null,
            TranscriptIds: ["t1"],
            TranscriptExcerpt: "[t1] seeded excerpt",
            TodoId: null,
            CreatedAt: DateTimeOffset.UtcNow,
            DecidedAt: null);

    [Fact]
    public async Task Proposal_Accept_CreatesVoiceTodoWithAtLeastOneActionProposal()
    {
        using var rig = new VoiceTodoTestRig();
        var proposal = SeedProposal(rig, "review the quarterly report");
        await rig.ProposalSvc.AppendProposalsAsync([proposal]);

        // The action-proposal stub answers with a VALID text.copy proposal.
        rig.Llm.ResponseText =
            """{"proposals":[{"handler":"text.copy","title":"Copy it","context":{"text":"voice todo"}}]}""";

        var accepted = await rig.ProposalSvc.AcceptAsync(proposal.Id);

        Assert.Equal(VoiceProposalStatus.Accepted, accepted.Status);
        Assert.NotNull(accepted.TodoId);
        Assert.NotNull(accepted.DecidedAt);

        // The todo is real (Wave 5a: it IS a ToDo request): source=voice, body
        // carries the transcript excerpt (§5.4).
        var todo = await rig.Facade.GetAsync(accepted.TodoId!);
        Assert.NotNull(todo);
        Assert.Equal(TodoSource.Voice, todo!.Source);
        Assert.Equal("review the quarterly report", todo.Title);
        Assert.NotNull(todo.Body);

        // §5.5: every todo carries ≥1 proposal — as the ToDo request's OWN proposed
        // action (Wave 5a: no TodoFollowUp anymore). The stub answered a valid
        // text.copy proposal.
        var proposalAction = Assert.Single(todo.Actions);
        Assert.Equal(TodoActionStatus.Pending, proposalAction.Status);
        Assert.Equal(ActionHandlerIds.TextCopy, proposalAction.HandlerId);

        // The durable file reflects the acceptance.
        var proposalsFile = Path.Combine(rig.VaultRoot, "voice", "proposals.json");
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(proposalsFile)))
        {
            var entry = doc.RootElement.GetProperty("proposals")[0];
            Assert.Equal("accepted", entry.GetProperty("status").GetString());
            Assert.Equal(accepted.TodoId, entry.GetProperty("todoId").GetString());
        }

        // Double-accept is rejected (409 in the API layer).
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await rig.ProposalSvc.AcceptAsync(proposal.Id));
    }

    [Fact]
    public async Task Proposal_Reject_FlipsStatusAndLocksFurtherDecisions()
    {
        using var rig = new VoiceTodoTestRig();
        var proposal = SeedProposal(rig);
        await rig.ProposalSvc.AppendProposalsAsync([proposal]);

        var rejected = await rig.ProposalSvc.RejectAsync(proposal.Id);
        Assert.Equal(VoiceProposalStatus.Rejected, rejected.Status);
        Assert.NotNull(rejected.DecidedAt);
        Assert.Null(rejected.TodoId);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await rig.ProposalSvc.AcceptAsync(proposal.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await rig.ProposalSvc.RejectAsync(proposal.Id));
    }

    [Fact]
    public async Task Proposal_Edit_IsPendingOnlyAndValidated()
    {
        using var rig = new VoiceTodoTestRig();
        var proposal = SeedProposal(rig);
        await rig.ProposalSvc.AppendProposalsAsync([proposal]);

        var edited = await rig.ProposalSvc.EditAsync(
            proposal.Id, "sharper title", "sharper notes", "2026-12-24");
        Assert.Equal("sharper title", edited.Title);
        Assert.Equal("sharper notes", edited.Notes);
        Assert.Equal("2026-12-24", edited.Due);

        // Empty title → argument error (400 in the API layer).
        await Assert.ThrowsAsync<ArgumentException>(
            async () => await rig.ProposalSvc.EditAsync(proposal.Id, "   ", null, null));

        // Once accepted, edits are locked.
        rig.Llm.ResponseText =
            """{"proposals":[{"handler":"text.copy","title":"Copy it","context":{"text":"x"}}]}""";
        await rig.ProposalSvc.AcceptAsync(proposal.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await rig.ProposalSvc.EditAsync(proposal.Id, "too late", null, null));
    }

    // -- extraction prompt/parser (direct, exact) ---------------------------------------------------

    [Fact]
    public void ExtractionPrompt_CarriesMarkerAndTaggedExcerpts()
    {
        var prompt = VoiceTodoExtractionPrompts.Build(
            [("abc", "first words"), ("def", "second words")]);

        Assert.Contains(VoiceTodoExtractionPrompts.RequestMarker, prompt);
        Assert.Contains("[Tabc] first words", prompt);
        Assert.Contains("[Tdef] second words", prompt);
    }

    [Fact]
    public void ExtractionParser_AcceptsValidAnswers_RejectsGarbage()
    {
        var ok = VoiceTodoExtractionParser.Parse("""{"proposals":[{"title":"x","notes":"y"}]}""");
        Assert.Single(ok);
        Assert.Equal("x", ok[0].Title);
        Assert.Equal("y", ok[0].Notes);

        Assert.Empty(VoiceTodoExtractionParser.Parse("""{"proposals":[]}""")); // zero proposals OK

        Assert.Throws<VoiceExtractionException>(
            () => VoiceTodoExtractionParser.Parse("definitely not json"));
        Assert.Throws<VoiceExtractionException>(
            () => VoiceTodoExtractionParser.Parse("""{"proposals":[{"notitle":1}]}"""));
    }

    // -- vault rebuild (§6.7: the cache is disposable, the vault is truth) --------------------------

    [Fact]
    public async Task VaultRebuild_RestoresTranscriptsAndProposals()
    {
        using var rig = new VoiceTodoTestRig();
        await rig.Transcripts.AppendAsync(
            SeedTranscript(rig, "t1", "remind me to review the quarterly report"));
        var proposal = SeedProposal(rig);
        await rig.ProposalSvc.AppendProposalsAsync([proposal]);

        var builder = new VaultCacheBuilder(rig.Cache, rig.Vault);
        var result = await builder.RebuildFromVaultAsync();

        Assert.Equal(1, result.Transcripts);
        Assert.Equal(1, result.VoiceProposals);

        // Transcripts come back UNEXTRACTED — the watermark is cache-only metadata;
        // the rebuild re-processes them and the title-dedupe keeps proposals stable (§16).
        var unextracted = await rig.VoiceRepo.GetUnextractedTranscriptsAsync(20);
        Assert.Single(unextracted);
        Assert.Equal("remind me to review the quarterly report", unextracted[0].Text);

        // Proposals survive with their status + transcript links.
        var row = await rig.VoiceRepo.GetProposalAsync(proposal.Id);
        Assert.NotNull(row);
        Assert.Equal(VoiceProposalStatus.Pending, row!.Status);
        Assert.Equal(proposal.Title, row.Title);
        Assert.Contains("t1", row.TranscriptIds ?? string.Empty);
    }
}

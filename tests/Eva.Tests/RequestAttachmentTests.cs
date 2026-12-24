using System.Text;
using Eva.Backend.Services.Requests;
using Eva.Backend.Services.Storage.Vault;
using Xunit;

namespace Eva.Tests;

/// <summary>
/// Phase 10E-b — the request attachment system (§6.10 "Attachments"): name
/// sanitizing (hostile names, control chars, length cap, Unicode normalization),
/// collision suffixes (never overwrite), the per-task-type size limit with the
/// placeholder note, inbound/outbound writes landing in the request's data folder,
/// the relative references in request.md, the executor-side path validation
/// (traversal/absolute/escape rejection) and the batched-commit contract.
/// Production code paths (real vault, real data folders) — no models, no cloud.
/// </summary>
public sealed class RequestAttachmentTests : IDisposable
{
    private readonly RequestTestRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private Task<RequestRecord> NewRequestAsync(string taskType = "Mails") =>
        _rig.Service.CreateAsync(new CreateRequestInput(taskType, "Attachment test", null, null, null, null));

    // -- sanitizing (§6.10: sanitized original names) -------------------------------------------------

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("..\\..\\windows\\system32\\config")]
    [InlineData("/etc/shadow")]
    [InlineData("C:\\evil\\payload.exe")]
    [InlineData("....")]
    [InlineData("   ")]
    [InlineData("")]
    public void Sanitize_HostileNames_NeverBecomeAPath(string original)
    {
        var name = RequestAttachments.SanitizeName(original);

        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain('\\', name);
        Assert.DoesNotContain(':', name);
        Assert.DoesNotContain("..", name);
        Assert.False(name.StartsWith('.'));
        Assert.True(name.Length <= RequestAttachments.MaxSanitizedNameLength);
    }

    [Fact]
    public void Sanitize_NullName_FallsBackToAttachment()
    {
        Assert.Equal("attachment", RequestAttachments.SanitizeName(null));
        Assert.Equal("attachment", RequestAttachments.SanitizeName("..."));
    }

    [Fact]
    public void Sanitize_ControlCharsAreReplaced()
    {
        var name = RequestAttachments.SanitizeName("inv\u0000\u001F\u007F.pdf");

        Assert.DoesNotContain("\u0000", name, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001F", name, StringComparison.Ordinal);
        Assert.EndsWith(".pdf", name, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_LongNamesAreCapped_ExtensionPreserved()
    {
        var longName = new string('x', 200) + ".pdf";

        var name = RequestAttachments.SanitizeName(longName);

        Assert.True(name.Length <= RequestAttachments.MaxSanitizedNameLength);
        Assert.EndsWith(".pdf", name, StringComparison.Ordinal);
        Assert.StartsWith(new string('x', RequestAttachments.MaxSanitizedNameLength - 5), name, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitize_UnicodeIsCanonicallyComposed()
    {
        // "café" as e + combining acute → composed é (same visual name = same file).
        var decomposed = "cafe\u0301.pdf";

        var name = RequestAttachments.SanitizeName(decomposed);

        Assert.Equal("caf\u00E9.pdf", name);
    }

    [Fact]
    public void Sanitize_LeadingDotsAndTrailingDotsAreStripped()
    {
        Assert.Equal("secret.txt", RequestAttachments.SanitizeName(".secret.txt"));
        Assert.Equal("report", RequestAttachments.SanitizeName("report..."));
    }

    // -- size limit parsing (§6.10: settings.maxAttachmentMb, default 25) ------------------------------

    [Fact]
    public void ParseMaxAttachmentMb_DefaultsAndBounds()
    {
        Assert.Equal(RequestAttachments.DefaultMaxAttachmentMb,
            RequestAttachments.ParseMaxAttachmentMb(null));
        Assert.Equal(25, RequestAttachments.ParseMaxAttachmentMb(
            new Dictionary<string, string> { ["maxAttachmentMb"] = "25" }));
        Assert.Equal(5, RequestAttachments.ParseMaxAttachmentMb(
            new Dictionary<string, string> { ["maxAttachmentMb"] = " 5 " }));
        // Garbage / out of range → the default (a typo must not authorize anything).
        Assert.Equal(RequestAttachments.DefaultMaxAttachmentMb,
            RequestAttachments.ParseMaxAttachmentMb(
                new Dictionary<string, string> { ["maxAttachmentMb"] = "abc" }));
        Assert.Equal(RequestAttachments.DefaultMaxAttachmentMb,
            RequestAttachments.ParseMaxAttachmentMb(
                new Dictionary<string, string> { ["maxAttachmentMb"] = "0" }));
        Assert.Equal(RequestAttachments.DefaultMaxAttachmentMb,
            RequestAttachments.ParseMaxAttachmentMb(
                new Dictionary<string, string> { ["maxAttachmentMb"] = "999999" }));
    }

    // -- inbound writes ---------------------------------------------------------------------------------

    [Fact]
    public async Task WriteInbound_LandsInTheDataFolder_WithRelativeReference()
    {
        var request = await NewRequestAsync();
        var content = Encoding.UTF8.GetBytes("invoice content");

        var result = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", content);

        Assert.Equal($"{request.DataPath}/attachments/report.pdf", result.VaultPath);
        Assert.Equal("attachments/report.pdf", result.Reference); // relative — request.md points here
        Assert.Equal(content.Length, result.SizeBytes);
        Assert.False(result.Skipped);

        var bytes = await File.ReadAllBytesAsync(_rig.Vault.Resolve(result.VaultPath));
        Assert.Equal(content, bytes);
    }

    [Fact]
    public async Task WriteInbound_SameNameTwice_CollisionSuffix_NeverOverwrites()
    {
        var request = await NewRequestAsync();

        var first = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", "FIRST"u8.ToArray());
        var second = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", "SECOND"u8.ToArray());
        var third = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", "THIRD"u8.ToArray());

        Assert.Equal("attachments/report.pdf", first.Reference);
        Assert.Equal("attachments/report-1.pdf", second.Reference);
        Assert.Equal("attachments/report-2.pdf", third.Reference);

        // The original is NEVER replaced — all three files keep their content.
        Assert.Equal("FIRST",
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(_rig.Vault.Resolve(first.VaultPath))));
        Assert.Equal("SECOND",
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(_rig.Vault.Resolve(second.VaultPath))));
        Assert.Equal("THIRD",
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(_rig.Vault.Resolve(third.VaultPath))));
    }

    [Fact]
    public async Task WriteInbound_HostileName_IsSanitizedOnDisk()
    {
        var request = await NewRequestAsync();

        var result = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "../../etc/passwd", "x"u8.ToArray());

        // Separators become dashes, the leading dots are stripped and the remaining
        // ".." run collapses — the name is an unambiguous single segment ("-.-etc-passwd").
        Assert.Equal($"{request.DataPath}/attachments/-.-etc-passwd", result.VaultPath);
        Assert.Equal("attachments/-.-etc-passwd", result.Reference);
        Assert.True(File.Exists(_rig.Vault.Resolve(result.VaultPath)));
        // Nothing landed outside the data folder.
        Assert.False(File.Exists(Path.Combine(_rig.Root, "etc-passwd")));
        Assert.False(File.Exists(Path.Combine(_rig.Root, "etc", "passwd")));
    }

    [Fact]
    public async Task WriteInbound_OverLimit_WritesPlaceholderNote_InsteadOfTheFile()
    {
        var request = await NewRequestAsync();
        // Injectable limit keeps the boundary test cheap: 1 MiB limit, 1 MiB + 1 bytes.
        var oversized = new byte[1024 * 1024 + 1];

        var result = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "huge.bin", oversized, maxAttachmentMb: 1);

        Assert.True(result.Skipped);
        Assert.Equal("attachments/huge.bin.skipped.txt", result.Reference);
        Assert.Equal($"{request.DataPath}/attachments/huge.bin.skipped.txt", result.VaultPath);
        Assert.Equal(oversized.Length, result.SizeBytes);

        // The placeholder exists, records name/size/reason — and the ORIGINAL file does not.
        var note = await File.ReadAllTextAsync(_rig.Vault.Resolve(result.VaultPath));
        Assert.Contains("SKIPPED", note, StringComparison.Ordinal);
        Assert.Contains("huge.bin", note, StringComparison.Ordinal);
        Assert.Contains(oversized.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), note, StringComparison.Ordinal);
        Assert.False(File.Exists(_rig.Vault.Resolve($"{request.DataPath}/attachments/huge.bin")));
    }

    [Fact]
    public async Task WriteInbound_ExactlyAtTheLimit_IsStored_OneByteOverIsSkipped()
    {
        var request = await NewRequestAsync();
        // The §6.10 default limit boundary (25 MB): exactly at it → stored; one byte
        // over → placeholder. (The 26 MB arrays are the point of the test — §15 risk 14.)
        var atLimit = new byte[25 * 1024 * 1024];

        var stored = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "at-limit.bin", atLimit);
        Assert.False(stored.Skipped);
        Assert.Equal("attachments/at-limit.bin", stored.Reference);

        var overLimit = new byte[25 * 1024 * 1024 + 1];
        var skipped = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "over-limit.bin", overLimit);
        Assert.True(skipped.Skipped);
        Assert.Equal("attachments/over-limit.bin.skipped.txt", skipped.Reference);
    }

    [Fact]
    public async Task WriteInbound_TwoOversizedSameName_BothGetPlaceholders()
    {
        var request = await NewRequestAsync();
        // The limit is whole MiB — the cheapest over-limit content is 1 MiB + 1 byte.
        var oversized = new byte[1024 * 1024 + 1];

        var first = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "big.bin", oversized, maxAttachmentMb: 1);
        var second = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "big.bin", oversized, maxAttachmentMb: 1);

        Assert.Equal("attachments/big.bin.skipped.txt", first.Reference);
        Assert.Equal("attachments/big-1.bin.skipped.txt", second.Reference); // collision suffix on the placeholder too
    }

    [Fact]
    public async Task WriteOutbound_UsesTheSameMechanism()
    {
        var request = await NewRequestAsync();

        var result = await RequestAttachments.WriteOutboundAsync(
            _rig.Vault, request.DataPath, "draft.txt", "outbound"u8.ToArray());

        Assert.Equal($"{request.DataPath}/attachments/draft.txt", result.VaultPath);
        Assert.Equal("outbound",
            Encoding.UTF8.GetString(await File.ReadAllBytesAsync(_rig.Vault.Resolve(result.VaultPath))));
    }

    [Theory]
    [InlineData("requests/Mails/config")]           // not a data folder
    [InlineData("requests/Mails")]                   // too shallow
    [InlineData("wiki/Mails/Data/2026/12/24/00001")] // foreign root
    [InlineData("requests/Mails/Data/2026-12-24/00001")] // wrong shape
    [InlineData("requests/mails/Data/2026/12/24/00001")] // lowercase type
    public async Task Write_InvalidDataPath_IsRejected(string dataPath)
    {
        await Assert.ThrowsAsync<VaultException>(() =>
            RequestAttachments.WriteInboundAsync(_rig.Vault, dataPath, "x.txt", "x"u8.ToArray()));
    }

    // -- references in request.md (§6.10: self-contained folder) ------------------------------------------

    [Fact]
    public async Task AppendReferences_RelativePathsRideRequestMd_NoDuplication()
    {
        var request = await NewRequestAsync();
        var file = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", "pdf-bytes"u8.ToArray());
        var skipped = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "huge.bin", new byte[1024 * 1024 + 1], maxAttachmentMb: 1);

        var appended = await RequestAttachments.AppendReferencesAsync(
            _rig.Vault, request.DataPath, [file, skipped]);
        Assert.True(appended);

        var markdown = await File.ReadAllTextAsync(_rig.Vault.Resolve($"{request.DataPath}/request.md"));
        Assert.Contains("## Attachments", markdown, StringComparison.Ordinal);
        Assert.Contains("- file: report.pdf — attachments/report.pdf", markdown, StringComparison.Ordinal);
        Assert.Contains("SKIPPED: huge.bin — attachments/huge.bin.skipped.txt", markdown, StringComparison.Ordinal);

        // A re-run must not duplicate the section.
        await RequestAttachments.AppendReferencesAsync(
            _rig.Vault, request.DataPath, [file, skipped]);
        markdown = await File.ReadAllTextAsync(_rig.Vault.Resolve($"{request.DataPath}/request.md"));
        Assert.Equal(1, CountOccurrences(markdown, "## Attachments"));
    }

    [Fact]
    public void RenderReferenceSection_EmptyList_StillRendersTheHeading()
    {
        var section = RequestAttachments.RenderReferenceSection([]);
        Assert.Contains("## Attachments", section, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AppendReferences_BodyMentionsHeading_MidLine_DoesNotSuppressTheSection()
    {
        // Review 10E-NIT-1: the old whole-text Contains was attacker-controllable
        // through the message body — request.md embeds the body, so a body line
        // "see ## Attachments below" would suppress the REAL reference section.
        // The check is now line-anchored: only a COMPLETE "## Attachments" line
        // counts as the heading.
        var request = await _rig.Service.CreateAsync(new CreateRequestInput(
            "Mails", "Heading mention", "see ## Attachments below for the files", null, null, null));
        var file = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", "pdf-bytes"u8.ToArray());

        var appended = await RequestAttachments.AppendReferencesAsync(
            _rig.Vault, request.DataPath, [file]);
        Assert.True(appended); // the body's mid-line mention must NOT suppress the section

        var markdown = await File.ReadAllTextAsync(
            _rig.Vault.Resolve($"{request.DataPath}/request.md"));
        Assert.Contains("- file: report.pdf — attachments/report.pdf",
            markdown, StringComparison.Ordinal);
        Assert.Equal(1, CountStandaloneLines(markdown, "## Attachments"));

        // A re-run stays idempotent (the real heading is found line-anchored).
        Assert.False(await RequestAttachments.AppendReferencesAsync(
            _rig.Vault, request.DataPath, [file]));
        markdown = await File.ReadAllTextAsync(
            _rig.Vault.Resolve($"{request.DataPath}/request.md"));
        Assert.Equal(1, CountStandaloneLines(markdown, "## Attachments"));
    }

    [Fact]
    public async Task AppendReferences_BodyHasExactHeadingLine_DocumentedResidualCollision()
    {
        // Review 10E-NIT-1 residual risk (documented in ContainsAttachmentHeading):
        // a body whose line is EXACTLY "## Attachments" still suppresses the
        // reference section — the heading name is §6.10-mandated and cannot be
        // renamed, so an exact-line collision cannot be eliminated. The consequence
        // stays bounded: the attachment FILES are already on disk (the folder stays
        // self-contained); only the request.md reference section is missing — the
        // same best-effort semantics as an external-change conflict.
        var request = await _rig.Service.CreateAsync(new CreateRequestInput(
            "Mails", "Exact collision", "before\n## Attachments\nafter", null, null, null));
        var file = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", "pdf-bytes"u8.ToArray());

        var appended = await RequestAttachments.AppendReferencesAsync(
            _rig.Vault, request.DataPath, [file]);

        Assert.False(appended); // the exact body line IS the heading — collision
        var markdown = await File.ReadAllTextAsync(
            _rig.Vault.Resolve($"{request.DataPath}/request.md"));
        Assert.DoesNotContain("- file: report.pdf", markdown, StringComparison.Ordinal);
        Assert.True(File.Exists(_rig.Vault.Resolve(file.VaultPath))); // the file is on disk
    }

    // -- path validation (§6.10: the executor-side gate) --------------------------------------------------

    [Fact]
    public async Task ValidateAttachmentPath_LegalPath_ResolvesInsideTheDataFolder()
    {
        var request = await NewRequestAsync();
        var written = await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "report.pdf", "x"u8.ToArray());

        var resolved = RequestAttachments.ValidateAttachmentPath(
            _rig.Vault, request.DataPath, written.Reference);

        Assert.Equal(written.VaultPath, resolved);
        Assert.StartsWith(request.DataPath + "/", resolved, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/etc/passwd")]                       // absolute
    [InlineData("C:\\windows\\x.txt")]                // rooted + drive
    [InlineData("..")]                                 // bare traversal
    [InlineData("../outside.txt")]                     // traversal up
    [InlineData("attachments/../metadata.json")]      // traversal out of attachments/
    [InlineData("attachments/../../config.json")]     // traversal two levels up
    [InlineData("attachments\\report.pdf")]           // backslash separator
    [InlineData("attachments:report.pdf")]            // drive colon
    [InlineData("attachments")]                       // no slash — not inside the folder
    [InlineData("wiki/x.pdf")]                        // foreign subfolder
    [InlineData("")]                                   // empty
    [InlineData("./attachments/x.pdf")]               // current-segment
    public async Task ValidateAttachmentPath_HostilePaths_AreRejected(string relativePath)
    {
        var request = await NewRequestAsync();

        await Assert.ThrowsAsync<VaultException>(() =>
            Task.Run(() => RequestAttachments.ValidateAttachmentPath(
                _rig.Vault, request.DataPath, relativePath)));
    }

    [Fact]
    public async Task ValidateAttachmentPath_InvalidDataPath_IsRejected()
    {
        await Assert.ThrowsAsync<VaultException>(() =>
            Task.Run(() => RequestAttachments.ValidateAttachmentPath(
                _rig.Vault, "requests/Mails/config", "attachments/x.txt")));
    }

    // -- commit discipline (§6.10: one batched commit per request) ------------------------------------------

    [Fact]
    public async Task Writes_AreUncommitted_TheCallerBatchesOneCommit()
    {
        var request = await NewRequestAsync();

        await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "a.txt", "A"u8.ToArray());
        await RequestAttachments.WriteInboundAsync(
            _rig.Vault, request.DataPath, "b.txt", "B"u8.ToArray());

        // Uncommitted: the vault write API deferred the Git commit — the files are
        // durable on disk, the working tree carries them until the batch boundary.
        // (Git porcelain COLLAPSES fully-untracked directories into one entry, and
        // the rig's cache.db-wal/shm live inside the vault root — so the assertion
        // targets the attachments/ folder entry, never an empty-tree check.)
        var status = await _rig.Vault.Git.StatusPorcelainAsync();
        Assert.Contains(status, s => s.Contains("attachments", StringComparison.Ordinal));

        // ONE commit covers both files — never per file.
        var commit = await _rig.Vault.CommitPendingAsync("requests: attachments for test");
        Assert.NotNull(commit);

        var after = await _rig.Vault.Git.StatusPorcelainAsync();
        Assert.DoesNotContain(after, s => s.Contains("attachments", StringComparison.Ordinal));
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        var count = 0;
        var index = 0;
        while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }

    /// <summary>Lines that are EXACTLY the given text (CRLF-tolerant) — the
    /// line-anchored heading check's own semantics, asserted independently.</summary>
    private static int CountStandaloneLines(string text, string line) =>
        text.Split('\n').Count(l => l.TrimEnd('\r') == line);
}

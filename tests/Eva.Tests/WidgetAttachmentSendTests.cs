using Eva.Shell.Services;
using Eva.Shell.ViewModels;
using Xunit;

namespace Eva.Tests;

/// <summary>
/// <see cref="WidgetViewModel.SendableAttachmentIds"/> — the wave-12 enter-check
/// root cause, pinned: the widget's attachment list is rebuilt from the SERVER's
/// RAM list ("server truth"), so it carries ● recordings that were never meant
/// for this turn — and the backend rejects untranscribed audio with an honest 400
/// (§5.2). Sends/refines must therefore carry everything except audio; an
/// audio-only or empty list yields null (the wire omits the field entirely).
/// </summary>
public sealed class WidgetAttachmentSendTests
{
    private static AttachmentDto Att(string id, string kind) =>
        new(id, kind, DateTimeOffset.UnixEpoch, 10, "record");

    [Fact]
    public void AudioIsExcludedSendIdsKeepOrder()
    {
        var ids = WidgetViewModel.SendableAttachmentIds(
            new[] { Att("a1", "image"), Att("a2", "audio"), Att("a3", "text") });

        Assert.Equal(new[] { "a1", "a3" }, ids);
    }

    [Fact]
    public void AudioOnlyListYieldsNull()
    {
        Assert.Null(WidgetViewModel.SendableAttachmentIds(new[] { Att("a1", "audio") }));
    }

    [Fact]
    public void EmptyListYieldsNull()
    {
        Assert.Null(WidgetViewModel.SendableAttachmentIds(Array.Empty<AttachmentDto>()));
    }

    [Fact]
    public void ImageAndTextRideUnchanged()
    {
        var ids = WidgetViewModel.SendableAttachmentIds(
            new[] { Att("t1", "text"), Att("i1", "image") });

        Assert.Equal(new[] { "t1", "i1" }, ids);
    }
}
using Xunit;
using PhoneBox.Agent;

namespace PhoneBox.Agent.Tests;

public sealed class VideoDetectorTests
{
    [Theory]
    [InlineData("Media Player", "track.flac", 180000, "music", "music")]
    [InlineData("VLC", "Song (Extended Mix)", 180000, "music", "music")]
    [InlineData("Chrome", "Concert", 780000, "music", "music")]
    [InlineData("Media Player", "Concert", 780000, null, "video")]
    [InlineData("Chrome", "Film.1080p", 180000, "music", "video")]
    public void ClassifiesPlayback(string app, string title, long duration, string? hint, string expected) =>
        Assert.Equal(expected, VideoDetector.Classify(app, null, title, "", "", duration, hint));
}

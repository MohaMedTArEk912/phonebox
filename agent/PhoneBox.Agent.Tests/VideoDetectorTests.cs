using Xunit;
using PhoneBox.Agent;

namespace PhoneBox.Agent.Tests;

public sealed class VideoDetectorTests
{
    [Fact]
    public void PlayerNamesInBrowserHashesAreNotPlayers()
    {
        const string id = "Vivaldi.Q7K2MPVAEXAMPLEONLY234567Z";
        Assert.Equal("Vivaldi", MediaAppName.Friendly(id));
        Assert.Equal("music", VideoDetector.Classify("Vivaldi", id, "Song", "", "", 180000, null));
        Assert.Equal("Media Player", MediaAppName.Friendly("Microsoft.ZuneVideo_8wekyb3d8bbwe!Microsoft.ZuneVideo"));
    }

    [Theory]
    [InlineData("Face/Off (1997)", "Face/Off")]
    [InlineData("film.mkv - VLC media player", "Film")]
    [InlineData("/videos/film.mkv", "Film")]
    public void NormalizesTitlesAndPaths(string input, string expected) =>
        Assert.Equal(expected, VideoDetector.Normalize(input).CleanTitle);

    [Theory]
    [InlineData("Chrome", "Artist - Song (Official Music Video) [4K]", 240000, null, "music")]
    [InlineData("Media Player", "Film.WEB-DL", 5400000, "music", "video")]
    [InlineData("VLC", "", 60000, "video", "video")]
    [InlineData("Media Player", "track.flac", 180000, "music", "music")]
    [InlineData("VLC", "Song (Extended Mix)", 180000, "music", "music")]
    [InlineData("Chrome", "Concert", 780000, "music", "music")]
    [InlineData("Media Player", "Concert", 780000, null, "video")]
    [InlineData("Chrome", "Film.1080p", 180000, "music", "video")]
    [InlineData("Chromium", "Film", 5400000, null, "video")]
    [InlineData("Browser", "Film", 5400000, null, "video")]
    [InlineData("Safari", "Film", 5400000, null, "video")]
    [InlineData("VLC", "Song", 180000, "music", "music")]
    [InlineData("VLC", "Movie", 5400000, "video", "video")]
    public void ClassifiesPlayback(string app, string title, long duration, string? hint, string expected) =>
        Assert.Equal(expected, VideoDetector.Classify(app, null, title, "", "", duration, hint));

    [Theory]
    [InlineData("file:///home/user/music/track.flac", "music")]
    [InlineData("file:///home/user/videos/movie.mkv", "video")]
    [InlineData("https://example.com/stream?id=1", null)]
    public void InfersPlaybackTypeFromMprisUrl(string url, string? expected) =>
        Assert.Equal(expected, MediaMonitor.PlaybackTypeHintFromUrl(url));

    [Fact]
    public void ClassifiesKdeBrowserIntegrationByRecoveredSourceId() =>
        Assert.Equal("video", VideoDetector.Classify("Browser", "firefox", "Film", "", "", 5400000, null));

    [Theory]
    [InlineData("Show S٠١E٠٢", 1, 2)]
    [InlineData("مسلسل الحلقة ١٢", null, 12)]
    [InlineData("مسلسل الموسم ٢ الحلقة ١٢", 2, 12)]
    public void ParsesUnicodeDecimalDigitsWithoutThrowing(string input, int? expectedSeason, int expectedEpisode)
    {
        var parsed = VideoDetector.Normalize(input);
        Assert.Equal(expectedSeason, parsed.Season);
        Assert.Equal(expectedEpisode, parsed.Episode);
    }

    [Fact]
    public void ParsesLeadingEpisodeUnicodeDigitsAndKeepsUnhintedTaggedVlcAudioAsMusic()
    {
        var parsed = VideoDetector.Normalize("S٠١:E٠٢ Pilot", "Show Name", "", "VLC");
        Assert.Equal(1, parsed.Season);
        Assert.Equal(2, parsed.Episode);

        Assert.Equal("music", VideoDetector.Classify("VLC", "vlc", "Song", "Artist", "Album", 180000, null));
        Assert.Equal("video", VideoDetector.Classify("VLC", "vlc", "Movie", "", "", 5400000, null));
    }
}

using System.Text;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class SpotifyCanvasTests
{
    [Theory]
    [InlineData("AQB123abc_xyz", "AQB123abc_xyz")]
    [InlineData("  sp_dc=AQB123abc_xyz; Path=/; HttpOnly  ", "AQB123abc_xyz")]
    [InlineData("\"AQB123abc_xyz\"", "AQB123abc_xyz")]
    [InlineData("SP_DC=abc-def_123", "abc-def_123")]
    [InlineData("bad\r\nheader", "")]
    [InlineData("has space", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void SanitizeSpDc_NormalizesAndRejectsUnsafeValues(string? raw, string expected)
    {
        Assert.Equal(expected, SpotifyCanvasService.SanitizeSpDc(raw));
    }

    [Fact]
    public void TransformTotpSecret_AndComputeTotp_ProduceValidSixDigitCode()
    {
        var secret = SpotifyCanvasService.TransformTotpSecret([99, 111, 47, 88, 49, 56]);
        Assert.NotEmpty(secret);
        var code = SpotifyCanvasService.ComputeTotp(secret, 1_700_000_000);
        Assert.Equal(6, code.Length);
        Assert.All(code, c => Assert.True(char.IsAsciiDigit(c)));
        // Same 30s window produces identical TOTP
        Assert.Equal(code, SpotifyCanvasService.ComputeTotp(secret, 1_700_000_009));
    }

    [Fact]
    public void EncodeCanvasRequest_ProducesExpectedProtobufWireBytes()
    {
        const string trackId = "0VjIjW4GlUZAMYd2vXMi3b";
        var encoded = SpotifyCanvasService.EncodeCanvasRequest(trackId);
        // Outer field 1 (0x0A), len 38 (0x26), inner field 1 (0x0A), len 36 (0x24), "spotify:track:..."
        Assert.Equal(40, encoded.Length);
        Assert.Equal(0x0A, encoded[0]);
        Assert.Equal(38, encoded[1]);
        Assert.Equal(0x0A, encoded[2]);
        Assert.Equal(36, encoded[3]);
        Assert.Equal("spotify:track:" + trackId, Encoding.UTF8.GetString(encoded, 4, 36));
    }

    [Fact]
    public void ParseCanvasResponse_ExtractsMatchingAllowedCanvasUrl()
    {
        const string trackId = "0VjIjW4GlUZAMYd2vXMi3b";
        const string expectedUrl = "https://canvaz.scdn.co/upload/licensor/abc/video/deadbeef.cnvs.mp4";
        var payload = BuildCanvasResponse(
            ("spotify:track:otherTrack123456789012", "https://canvaz.scdn.co/upload/other.mp4"),
            ("spotify:track:" + trackId, expectedUrl));

        var parsed = SpotifyCanvasService.ParseCanvasResponse(payload, trackId);
        Assert.Equal(expectedUrl, parsed);
    }

    [Theory]
    [InlineData("https://evil.example.com/video.cnvs.mp4")]
    [InlineData("http://canvaz.scdn.co/upload/video.cnvs.mp4")]
    [InlineData("https://canvaz.scdn.co/upload/video.webm")]
    [InlineData("https://user:pass@canvaz.scdn.co/upload/video.mp4")]
    public void ParseCanvasResponse_RejectsDisallowedUrls(string badUrl)
    {
        const string trackId = "0VjIjW4GlUZAMYd2vXMi3b";
        var payload = BuildCanvasResponse(("spotify:track:" + trackId, badUrl));
        Assert.Null(SpotifyCanvasService.ParseCanvasResponse(payload, trackId));
    }

    [Fact]
    public void ParseCanvasResponse_EmptyOrTtlOnly_ReturnsNull()
    {
        // Field 2 (ttl_in_seconds = 144) varint: 0x10 0x90 0x01
        Assert.Null(SpotifyCanvasService.ParseCanvasResponse([0x10, 0x90, 0x01], "0VjIjW4GlUZAMYd2vXMi3b"));
        Assert.Null(SpotifyCanvasService.ParseCanvasResponse(ReadOnlySpan<byte>.Empty, "0VjIjW4GlUZAMYd2vXMi3b"));
    }

    private static byte[] BuildCanvasResponse(params (string TrackUri, string CanvasUrl)[] entries)
    {
        using var outer = new MemoryStream();
        foreach (var (uri, url) in entries)
        {
            using var entry = new MemoryStream();
            WriteStringField(entry, 1, "canvas-id-123");
            WriteStringField(entry, 2, url);
            // Unknown varint field (field 3, wire type 0) to verify skipping works
            entry.WriteByte((3 << 3) | 0);
            entry.WriteByte(42);
            WriteStringField(entry, 5, uri);
            var entryBytes = entry.ToArray();
            outer.WriteByte(0x0A); // canvases = field 1, wire type 2
            WriteVarint(outer, (ulong)entryBytes.Length);
            outer.Write(entryBytes);
        }
        // Trailing ttl_in_seconds varint field (field 2, wire type 0)
        outer.WriteByte(0x10);
        outer.WriteByte(0x90);
        outer.WriteByte(0x01);
        return outer.ToArray();
    }

    private static void WriteStringField(Stream s, int fieldNumber, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        s.WriteByte((byte)((fieldNumber << 3) | 2));
        WriteVarint(s, (ulong)bytes.Length);
        s.Write(bytes);
    }

    private static void WriteVarint(Stream s, ulong v)
    {
        while (v >= 0x80)
        {
            s.WriteByte((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }
        s.WriteByte((byte)v);
    }
}

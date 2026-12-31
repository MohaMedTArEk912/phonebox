using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Direct Spotify Canvas metadata client using the user's local <c>sp_dc</c> cookie, Spotify's rotating
/// web-player TOTP secret, and <c>spclient.wg.spotify.com/canvaz-cache/v0/canvases</c> (Protobuf).
/// No third-party Canvas proxy is required once <c>sp_dc</c> is saved in Desktop Settings.
/// </summary>
public sealed class SpotifyCanvasService : IDisposable
{
    public sealed record CanvasLookupResult(string Url, string? Reason = null);
    public sealed record CanvasTestResult(bool Ok, bool Authenticated, string? CanvasUrl = null, string? Error = null);

    private sealed record TotpSecret(string Version, byte[] Key, long FetchedAtMs);
    private sealed record CachedToken(string SpDcFingerprint, string AccessToken, long ExpiresAtMs);
    private sealed record CachedCanvas(string SpDcFingerprint, string Url, string? Reason, long ExpiresAtMs);

    private const string SecretsUrl = "https://raw.githubusercontent.com/xyloflake/spot-secrets-go/refs/heads/main/secrets/secretDict.json";
    private const string ServerTimeUrl = "https://open.spotify.com/api/server-time";
    private const string TokenEndpoint = "https://open.spotify.com/api/token";
    private const string CanvasesEndpoint = "https://spclient.wg.spotify.com/canvaz-cache/v0/canvases";
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
    private const string SpotifyAppUserAgent = "Spotify/9.0.34.593 iOS/18.4 (iPhone15,3)";
    private const long SecretTtlMs = 60L * 60 * 1000;
    private const long PositiveCacheTtlMs = 15L * 60 * 1000;
    private const long NegativeCacheTtlMs = 2L * 60 * 1000;

    private readonly ConfigStore _config;
    private readonly ILogger<SpotifyCanvasService>? _log;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _authGate = new(1, 1);
    private readonly ConcurrentDictionary<string, CachedCanvas> _cache = new(StringComparer.Ordinal);

    private TotpSecret? _secret;
    private CachedToken? _token;

    public SpotifyCanvasService(ConfigStore config, ILogger<SpotifyCanvasService>? log = null)
    {
        _config = config;
        _log = log;
        _http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = true,
            AutomaticDecompression = DecompressionMethods.All,
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 262_144,
        };
    }

    public bool HasSpDc => CurrentSpDc().Length > 0;

    private string CurrentSpDc()
    {
        var configured = SanitizeSpDc(_config.Get().Controls.SpotifySpDc);
        if (configured.Length > 0) return configured;
        return SanitizeSpDc(Environment.GetEnvironmentVariable("SPOTIFY_SP_DC"));
    }

    internal static string SanitizeSpDc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var s = raw.Trim().Trim('"', '\'');
        if (s.StartsWith("sp_dc=", StringComparison.OrdinalIgnoreCase))
            s = s[6..];
        var semi = s.IndexOf(';');
        if (semi >= 0) s = s[..semi];
        s = s.Trim().Trim('"', '\'');
        if (s.Length == 0 || s.Length > 4096) return "";
        foreach (var ch in s)
            if (ch < 0x21 || ch >= 0x7F) return "";
        return s;
    }

    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];

    internal static byte[] TransformTotpSecret(ReadOnlySpan<int> data)
    {
        var sb = new StringBuilder(data.Length * 3);
        for (var i = 0; i < data.Length; i++)
            sb.Append((data[i] ^ ((i % 33) + 9)).ToString(CultureInfo.InvariantCulture));
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    internal static string ComputeTotp(byte[] secretBytes, long unixSeconds)
    {
        var counter = unixSeconds / 30;
        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counterBytes, counter);
        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(secretBytes, counterBytes, hash);
        var offset = hash[19] & 0x0F;
        var binary = ((hash[offset] & 0x7F) << 24)
            | (hash[offset + 1] << 16)
            | (hash[offset + 2] << 8)
            | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    internal static byte[] EncodeCanvasRequest(string trackId)
    {
        var uriBytes = Encoding.UTF8.GetBytes("spotify:track:" + trackId);
        using var inner = new MemoryStream(uriBytes.Length + 4);
        inner.WriteByte(0x0A); // Track.track_uri = field 1, wire type 2 (length-delimited)
        WriteVarint(inner, (ulong)uriBytes.Length);
        inner.Write(uriBytes);
        var innerBytes = inner.ToArray();

        using var outer = new MemoryStream(innerBytes.Length + 4);
        outer.WriteByte(0x0A); // CanvasRequest.tracks = field 1, wire type 2 (length-delimited)
        WriteVarint(outer, (ulong)innerBytes.Length);
        outer.Write(innerBytes);
        return outer.ToArray();
    }

    internal static string? ParseCanvasResponse(ReadOnlySpan<byte> data, string trackId)
    {
        var expectedUri = "spotify:track:" + trackId;
        var pos = 0;
        while (pos < data.Length)
        {
            if (!TryReadVarint(data, ref pos, out var tag)) return null;
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x07);
            if (field == 1 && wireType == 2)
            {
                if (!TryReadLengthDelimited(data, ref pos, out var canvasMsg)) return null;
                var url = ParseCanvasEntry(canvasMsg, expectedUri);
                if (url is not null) return url;
            }
            else if (!SkipField(data, ref pos, wireType))
            {
                return null;
            }
        }
        return null;
    }

    private static string? ParseCanvasEntry(ReadOnlySpan<byte> msg, string expectedUri)
    {
        string? canvasUrl = null;
        string? trackUri = null;
        var pos = 0;
        while (pos < msg.Length)
        {
            if (!TryReadVarint(msg, ref pos, out var tag)) return null;
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 0x07);
            if (wireType == 2 && field is 2 or 5)
            {
                if (!TryReadLengthDelimited(msg, ref pos, out var slice)) return null;
                var text = Encoding.UTF8.GetString(slice);
                if (field == 2) canvasUrl = text;
                else trackUri = text;
            }
            else if (!SkipField(msg, ref pos, wireType))
            {
                return null;
            }
        }
        if (trackUri == expectedUri && IsAllowedCanvasUrl(canvasUrl, out var normalized))
            return normalized;
        return null;
    }

    internal static bool IsAllowedCanvasUrl(string? clip, out string normalized)
    {
        normalized = "";
        if (Uri.TryCreate(clip, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.Host == "canvaz.scdn.co" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
            uri.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            normalized = uri.AbsoluteUri;
            return true;
        }
        return false;
    }

    private static void WriteVarint(Stream stream, ulong value)
    {
        while (value >= 0x80)
        {
            stream.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int pos, out ulong value)
    {
        value = 0;
        var shift = 0;
        while (pos < data.Length && shift < 64)
        {
            var b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
            shift += 7;
        }
        return false;
    }

    private static bool TryReadLengthDelimited(ReadOnlySpan<byte> data, ref int pos, out ReadOnlySpan<byte> slice)
    {
        slice = default;
        if (!TryReadVarint(data, ref pos, out var len) || len > (ulong)(data.Length - pos)) return false;
        slice = data.Slice(pos, (int)len);
        pos += (int)len;
        return true;
    }

    private static bool SkipField(ReadOnlySpan<byte> data, ref int pos, int wireType) => wireType switch
    {
        0 => TryReadVarint(data, ref pos, out _),
        1 => Advance(data.Length, ref pos, 8),
        2 => TryReadLengthDelimited(data, ref pos, out _),
        5 => Advance(data.Length, ref pos, 4),
        _ => false,
    };

    private static bool Advance(int total, ref int pos, int count)
    {
        if (count < 0 || pos + count > total) return false;
        pos += count;
        return true;
    }

    public async Task<CanvasLookupResult> GetCanvasAsync(string trackId, CancellationToken ct)
    {
        if (trackId.Length != 22 || !trackId.All(char.IsAsciiLetterOrDigit))
            return new("", "invalid-id");

        var spDc = CurrentSpDc();
        if (spDc.Length == 0)
            return new("", "sp-dc-missing");

        var fp = Fingerprint(spDc);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_cache.TryGetValue(trackId, out var cached) && cached.SpDcFingerprint == fp && cached.ExpiresAtMs > now)
            return new(cached.Url, cached.Reason);

        var (token, tokenErr) = await GetAccessTokenAsync(spDc, fp, forceRefresh: false, ct);
        if (token is null)
            return new("", tokenErr ?? "token-error");

        var (status, bytes, netErr) = await PostCanvasesAsync(token, trackId, ct);
        if (status == HttpStatusCode.Unauthorized)
        {
            (token, tokenErr) = await GetAccessTokenAsync(spDc, fp, forceRefresh: true, ct);
            if (token is null) return new("", tokenErr ?? "token-error");
            (status, bytes, netErr) = await PostCanvasesAsync(token, trackId, ct);
        }

        if (netErr is not null)
            return new("", netErr);
        if (status != HttpStatusCode.OK || bytes is null)
            return new("", "spotify-" + (int)status);

        var url = ParseCanvasResponse(bytes, trackId) ?? "";
        var reason = url.Length > 0 ? null : "no-canvas";
        if (_cache.Count > 256) _cache.Clear();
        _cache[trackId] = new(fp, url, reason, now + (url.Length > 0 ? PositiveCacheTtlMs : NegativeCacheTtlMs));
        return new(url, reason);
    }

    public async Task<CanvasTestResult> TestAsync(string? trackId, CancellationToken ct)
    {
        var spDc = CurrentSpDc();
        if (spDc.Length == 0)
            return new(false, false, null, "Paste your Spotify sp_dc cookie first and save.");

        var fp = Fingerprint(spDc);
        var (token, tokenErr) = await GetAccessTokenAsync(spDc, fp, forceRefresh: true, ct);
        if (token is null)
        {
            var msg = tokenErr switch
            {
                "sp-dc-invalid" => "Spotify rejected the sp_dc cookie (expired or invalid). Copy a fresh sp_dc cookie from open.spotify.com.",
                "totp-secret-error" => "Could not download Spotify TOTP parameters.",
                _ => $"Could not obtain Spotify web token ({tokenErr ?? "unknown error"}).",
            };
            return new(false, false, null, msg);
        }

        var validTrackId = trackId is { Length: 22 } && trackId.All(char.IsAsciiLetterOrDigit) ? trackId : null;
        var (status, bytes, netErr) = await PostCanvasesAsync(token, validTrackId, ct);
        if (netErr is not null)
            return new(false, true, null, $"Authenticated, but Canvas request failed ({netErr}).");
        if (status != HttpStatusCode.OK || bytes is null)
            return new(false, true, null, $"Authenticated, but Spotify Canvas returned HTTP {(int)status}.");

        var url = validTrackId is not null ? ParseCanvasResponse(bytes, validTrackId) : null;
        return new(true, true, url, null);
    }

    private async Task<(HttpStatusCode Status, byte[]? Body, string? Error)> PostCanvasesAsync(string token, string? trackId, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, CanvasesEndpoint);
            req.Headers.TryAddWithoutValidation("Accept", "application/protobuf");
            req.Headers.TryAddWithoutValidation("Accept-Language", "en");
            req.Headers.TryAddWithoutValidation("User-Agent", SpotifyAppUserAgent);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Content = new ByteArrayContent(trackId is not null ? EncodeCanvasRequest(trackId) : []);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsByteArrayAsync(ct);
            return (resp.StatusCode, body, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            return (0, null, ex is HttpRequestException http ? http.HttpRequestError.ToString() : ex.GetType().Name);
        }
    }

    private async Task<(string? Token, string? Error)> GetAccessTokenAsync(string spDc, string fp, bool forceRefresh, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!forceRefresh && _token is { } cached && cached.SpDcFingerprint == fp && cached.ExpiresAtMs - 60_000 > now)
            return (cached.AccessToken, null);

        await _authGate.WaitAsync(ct);
        try
        {
            now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!forceRefresh && _token is { } again && again.SpDcFingerprint == fp && again.ExpiresAtMs - 60_000 > now)
                return (again.AccessToken, null);

            if (_token is not null && _token.SpDcFingerprint != fp)
            {
                _token = null;
                _cache.Clear();
            }

            var secret = await GetTotpSecretAsync(forceRefresh: false, ct);
            if (secret is null) return (null, "totp-secret-error");

            var attempt = await ExchangeSpDcForTokenAsync(spDc, secret, "mobile-web-player", ct);
            if (attempt.Token is null && attempt.ShouldRefreshSecret)
            {
                secret = await GetTotpSecretAsync(forceRefresh: true, ct);
                if (secret is not null)
                    attempt = await ExchangeSpDcForTokenAsync(spDc, secret, "mobile-web-player", ct);
            }
            if (attempt.Token is null && attempt.Error != "sp-dc-invalid" && secret is not null)
                attempt = await ExchangeSpDcForTokenAsync(spDc, secret, "web-player", ct);

            if (attempt.Token is null)
                return (null, attempt.Error ?? "token-error");

            _token = new(fp, attempt.Token, attempt.ExpiresAtMs);
            return (attempt.Token, null);
        }
        finally
        {
            _authGate.Release();
        }
    }

    private async Task<(string? Token, long ExpiresAtMs, string? Error, bool ShouldRefreshSecret)> ExchangeSpDcForTokenAsync(
        string spDc, TotpSecret secret, string productType, CancellationToken ct)
    {
        try
        {
            var localSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var serverSec = await GetServerTimeSecondsAsync(spDc, ct) ?? localSec;
            var totp = ComputeTotp(secret.Key, localSec);
            var totpServer = ComputeTotp(secret.Key, serverSec);
            var url = $"{TokenEndpoint}?reason=init&productType={Uri.EscapeDataString(productType)}&totp={totp}&totpServer={totpServer}&totpVer={Uri.EscapeDataString(secret.Version)}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            req.Headers.TryAddWithoutValidation("Origin", "https://open.spotify.com/");
            req.Headers.TryAddWithoutValidation("Referer", "https://open.spotify.com/");
            req.Headers.TryAddWithoutValidation("Cookie", "sp_dc=" + spDc);

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var status = (int)resp.StatusCode;
                return (null, 0, "token-" + status, status is 400 or 401 or 403);
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
            var root = doc.RootElement;
            if (root.TryGetProperty("isAnonymous", out var anon) && anon.ValueKind == JsonValueKind.True)
                return (null, 0, "sp-dc-invalid", false);

            var access = root.TryGetProperty("accessToken", out var tokEl) && tokEl.ValueKind == JsonValueKind.String
                ? tokEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(access))
                return (null, 0, "token-empty", false);

            var fallbackExp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30L * 60 * 1000;
            var exp = root.TryGetProperty("accessTokenExpirationTimestampMs", out var expEl) && expEl.TryGetInt64(out var expVal)
                ? expVal : fallbackExp;
            return (access, exp, null, false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _log?.LogDebug("Spotify Canvas token exchange failed: {Msg}", ex.Message);
            return (null, 0, ex is HttpRequestException http ? http.HttpRequestError.ToString() : ex.GetType().Name, false);
        }
    }

    private async Task<long?> GetServerTimeSecondsAsync(string spDc, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ServerTimeUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            req.Headers.TryAddWithoutValidation("Origin", "https://open.spotify.com/");
            req.Headers.TryAddWithoutValidation("Referer", "https://open.spotify.com/");
            req.Headers.TryAddWithoutValidation("Cookie", "sp_dc=" + spDc);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
            if (doc.RootElement.TryGetProperty("serverTime", out var st) && st.TryGetInt64(out var sec))
                return sec;
        }
        catch { }
        return null;
    }

    private async Task<TotpSecret?> GetTotpSecretAsync(bool forceRefresh, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (!forceRefresh && _secret is { } cached && now - cached.FetchedAtMs < SecretTtlMs)
            return cached;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, SecretsUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return _secret;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsByteArrayAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return _secret;

            var bestVer = -1;
            string? bestKey = null;
            JsonElement bestArray = default;
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Array && int.TryParse(prop.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) && num > bestVer)
                {
                    bestVer = num;
                    bestKey = prop.Name;
                    bestArray = prop.Value;
                }
            }
            if (bestKey is null) return _secret;

            var values = new List<int>();
            foreach (var item in bestArray.EnumerateArray())
                if (item.TryGetInt32(out var v)) values.Add(v);
            if (values.Count == 0) return _secret;

            _secret = new(bestKey, TransformTotpSecret(values.ToArray()), now);
            return _secret;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            _log?.LogDebug("Spotify TOTP secret refresh failed: {Msg}", ex.Message);
            return _secret;
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _authGate.Dispose();
    }
}

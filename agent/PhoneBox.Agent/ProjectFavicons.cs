using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhoneBox.Agent;

/// <summary>
/// Scrapes local project directories for favicons, suggested icons, and all project images/photos,
/// and persists per-project icon and display-name overrides edited from the PWA.
/// </summary>
public static partial class ProjectFavicons
{
    public sealed record FaviconData(byte[] Bytes, string ContentType, string Revision);

    public sealed record ImageCandidate(
        string RelativePath,
        string Name,
        string Dir,
        bool Suggested,
        bool Selected,
        int Score);

    public sealed record ProjectMediaList(
        string IconMode,
        string? SelectedRelativePath,
        string? CustomName,
        IReadOnlyList<ImageCandidate> Suggested,
        IReadOnlyList<ImageCandidate> Photos);

    public sealed class ProjectOverride
    {
        public string? CustomName { get; set; }
        /// <summary>"auto", "file", or "upload".</summary>
        public string IconMode { get; set; } = "auto";
        public string? RelativePath { get; set; }
        public string? UploadFile { get; set; }
        public bool Hidden { get; set; }
    }

    public sealed record EditRequest(
        string? Id = null,
        string? Name = null,
        string? IconMode = null,
        string? RelativePath = null,
        string? UploadDataUrl = null,
        string? Path = null);

    private sealed record CacheEntry(
        long CheckedAtTick,
        string? FilePath,
        long FileWriteUtcTicks,
        long FileLength,
        FaviconData? Data);

    private const int MaxIconBytes = 2 * 1024 * 1024;
    private const int MaxPhotoBytes = 6 * 1024 * 1024;
    private const int MaxUploadBytes = 1024 * 1024;
    private const int MaxHtmlBytes = 256 * 1024;
    private const int MaxScanDepth = 4;
    private const int MaxPhotoScanDepth = 6;
    private const int MaxHtmlDepth = 3;
    private const int MaxVisitedDirs = 300;
    private const int MaxPhotoCount = 240;
    private const long CacheTtlMs = 5 * 60_000;

    private static readonly ConcurrentDictionary<string, CacheEntry> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Lock OverrideGate = new();
    private static Dictionary<string, ProjectOverride>? _overrides;
    private static string? _overridesDirOverride;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", ".hg", ".svn", "dist", "build", ".next", ".nuxt", ".svelte-kit",
        ".vite", ".turbo", ".cache", ".parcel-cache", "bin", "obj", "out", "coverage", "vendor",
        ".venv", "venv", "env", "__pycache__", "target", ".gradle", ".dart_tool", "Pods",
        ".idea", ".vs", ".vscode", ".firebase", "tmp", "temp", "backups", "packages",
    };

    private static readonly HashSet<string> LowPriorityDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "test", "tests", "__tests__", "spec", "docs", "doc", "examples", "example",
        "demo", "demos", "fixtures", "templates", "resume", "automation", "archive", "screenshots",
    };

    private static readonly HashSet<string> PreferredAssetDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "public", "web", "brand", "assets", "static", "app", "icons", "www", "images", "img",
    };

    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".svg", ".png", ".ico", ".webp", ".jpg", ".jpeg", ".gif",
    };

    [GeneratedRegex(@"<link\b(?:[^""'>]|""[^""]*""|'[^']*')*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LinkTagRx();

    [GeneratedRegex(@"\b(?<name>rel|href|sizes|type)\s*=\s*(?:""(?<dq>[^""]*)""|'(?<sq>[^']*)'|(?<uq>[^\s>]+))", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlAttrRx();

    internal static void SetStorageDirectoryForTests(string? dir)
    {
        lock (OverrideGate)
        {
            _overridesDirOverride = dir;
            _overrides = null;
        }
        Cache.Clear();
    }

    private static string StorageDir => _overridesDirOverride ?? AppPaths.LocalDir;
    private static string OverridesFile => Path.Combine(StorageDir, "project-icons.json");
    private static string UploadsDir => Path.Combine(StorageDir, "project-icons");

    public static void ClearCache() => Cache.Clear();

    private static Dictionary<string, ProjectOverride> LoadOverridesLocked()
    {
        if (_overrides is not null) return _overrides;
        var map = new Dictionary<string, ProjectOverride>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(OverridesFile))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, ProjectOverride>>(
                    File.ReadAllText(OverridesFile), JsonOpts);
                if (parsed is not null)
                {
                    foreach (var kv in parsed)
                        if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                            map[kv.Key] = kv.Value;
                }
            }
        }
        catch { }
        _overrides = map;
        return _overrides;
    }

    private static void SaveOverridesLocked()
    {
        if (_overrides is null) return;
        try
        {
            Directory.CreateDirectory(StorageDir);
            var tmp = OverridesFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_overrides, JsonOpts));
            File.Move(tmp, OverridesFile, overwrite: true);
        }
        catch { }
    }

    private static ProjectOverride? GetOverride(string root)
    {
        lock (OverrideGate)
        {
            return LoadOverridesLocked().TryGetValue(root, out var ov)
                ? new ProjectOverride
                {
                    CustomName = ov.CustomName,
                    IconMode = ov.IconMode,
                    RelativePath = ov.RelativePath,
                    UploadFile = ov.UploadFile,
                    Hidden = ov.Hidden,
                }
                : null;
        }
    }

    public static string? GetCustomName(string? projectFolder)
    {
        var root = NormalizeRoot(projectFolder);
        if (root is null) return null;
        var name = GetOverride(root)?.CustomName?.Trim();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static bool IsHidden(string? projectFolder)
    {
        var root = NormalizeRoot(projectFolder);
        if (root is null) return false;
        return GetOverride(root)?.Hidden == true;
    }

    public static int HiddenCount()
    {
        lock (OverrideGate)
            return LoadOverridesLocked().Values.Count(v => v.Hidden);
    }

    public static void SetHidden(string? projectFolder, bool hidden)
    {
        var root = NormalizeRoot(projectFolder);
        if (root is null) return;
        lock (OverrideGate)
        {
            var map = LoadOverridesLocked();
            map.TryGetValue(root, out var existing);
            var next = new ProjectOverride
            {
                CustomName = existing?.CustomName,
                IconMode = existing?.IconMode ?? "auto",
                RelativePath = existing?.RelativePath,
                UploadFile = existing?.UploadFile,
                Hidden = hidden,
            };
            if (!next.Hidden && string.IsNullOrWhiteSpace(next.CustomName) && next.IconMode == "auto")
                map.Remove(root);
            else
                map[root] = next;
            SaveOverridesLocked();
        }
        Cache.TryRemove(root, out _);
    }

    public static int RestoreAllHidden()
    {
        var restored = 0;
        lock (OverrideGate)
        {
            var map = LoadOverridesLocked();
            var toRemove = new List<string>();
            foreach (var kv in map)
            {
                if (!kv.Value.Hidden) continue;
                kv.Value.Hidden = false;
                restored++;
                if (string.IsNullOrWhiteSpace(kv.Value.CustomName) && kv.Value.IconMode == "auto")
                    toRemove.Add(kv.Key);
            }
            foreach (var key in toRemove) map.Remove(key);
            if (restored > 0) SaveOverridesLocked();
        }
        if (restored > 0) Cache.Clear();
        return restored;
    }

    public static bool MoveOverride(string? oldFolder, string? newFolder)
    {
        var oldRoot = NormalizeRoot(oldFolder);
        var newRoot = NormalizeRoot(newFolder);
        if (oldRoot is null || newRoot is null) return false;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(oldRoot, newRoot, cmp)) return false;

        lock (OverrideGate)
        {
            var map = LoadOverridesLocked();
            map.TryGetValue(oldRoot, out var oldOv);
            map.TryGetValue(newRoot, out var existingNew);

            var nextRel = oldOv?.IconMode == "file" ? NormalizeRel(oldOv.RelativePath) : null;
            var keepFile = nextRel is not null && ReadRelativeImage(newRoot, nextRel) is not null;

            var nextMode = oldOv?.IconMode ?? existingNew?.IconMode ?? "auto";
            if (nextMode == "file" && !keepFile) nextMode = "auto";

            var nextNew = new ProjectOverride
            {
                CustomName = oldOv?.CustomName ?? existingNew?.CustomName,
                IconMode = nextMode,
                RelativePath = nextMode == "file" ? (keepFile ? nextRel : existingNew?.RelativePath) : null,
                UploadFile = nextMode == "upload" ? (oldOv?.UploadFile ?? existingNew?.UploadFile) : null,
                Hidden = false,
            };

            if (!nextNew.Hidden && string.IsNullOrWhiteSpace(nextNew.CustomName) && nextNew.IconMode == "auto")
                map.Remove(newRoot);
            else
                map[newRoot] = nextNew;

            map[oldRoot] = new ProjectOverride { Hidden = true };
            SaveOverridesLocked();
        }

        Cache.TryRemove(oldRoot, out _);
        Cache.TryRemove(newRoot, out _);
        return true;
    }

    public static string? PeekRevision(string? projectFolder) => Read(projectFolder)?.Revision;

    public static FaviconData? Read(string? projectFolder)
    {
        var root = NormalizeRoot(projectFolder);
        if (root is null) return null;

        var ov = GetOverride(root);
        if (ov is not null)
        {
            if (string.Equals(ov.IconMode, "upload", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(ov.UploadFile))
            {
                var uploaded = ReadUploadFile(ov.UploadFile);
                if (uploaded is not null) return uploaded;
            }
            else if (string.Equals(ov.IconMode, "file", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(ov.RelativePath))
            {
                var chosen = ReadRelativeImage(root, ov.RelativePath);
                if (chosen is not null) return chosen;
            }
        }

        var now = Environment.TickCount64;
        if (Cache.TryGetValue(root, out var cached) && now - cached.CheckedAtTick < CacheTtlMs)
        {
            if (cached.FilePath is null)
                return cached.Data;
            try
            {
                var fi = new FileInfo(cached.FilePath);
                if (fi.Exists && fi.LastWriteTimeUtc.Ticks == cached.FileWriteUtcTicks && fi.Length == cached.FileLength)
                    return cached.Data;
            }
            catch { }
        }

        var (filePath, data) = Scrape(root);
        long writeTicks = 0, len = 0;
        if (filePath is not null)
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (fi.Exists)
                {
                    writeTicks = fi.LastWriteTimeUtc.Ticks;
                    len = fi.Length;
                }
            }
            catch { }
        }

        Cache[root] = new CacheEntry(now, filePath, writeTicks, len, data);
        return data;
    }

    public static FaviconData? ReadRelativeImage(string? projectFolder, string? relativePath)
    {
        var root = NormalizeRoot(projectFolder);
        if (root is null || string.IsNullOrWhiteSpace(relativePath)) return null;

        var rel = relativePath.Trim().Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal)) return null;

        string full;
        try { full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))); }
        catch { return null; }

        var ext = Path.GetExtension(full);
        var mime = ValidateImageFile(root, full, ext, MaxPhotoBytes);
        if (mime is null) return null;

        try
        {
            var bytes = File.ReadAllBytes(full);
            if (bytes.Length == 0 || bytes.Length > MaxPhotoBytes) return null;
            return new FaviconData(bytes, mime, ComputeRevision(bytes));
        }
        catch
        {
            return null;
        }
    }

    private static FaviconData? ReadUploadFile(string uploadFile)
    {
        if (uploadFile.Contains('/') || uploadFile.Contains('\\') || uploadFile.Contains("..", StringComparison.Ordinal))
            return null;
        var full = Path.Combine(UploadsDir, uploadFile);
        if (!File.Exists(full)) return null;
        var ext = Path.GetExtension(full);
        var mime = MimeForExtension(ext);
        if (mime is null) return null;
        try
        {
            var bytes = File.ReadAllBytes(full);
            if (bytes.Length == 0 || bytes.Length > MaxUploadBytes) return null;
            return new FaviconData(bytes, mime, ComputeRevision(bytes));
        }
        catch
        {
            return null;
        }
    }

    public static ProjectMediaList ListCandidates(string? projectFolder)
    {
        var root = NormalizeRoot(projectFolder);
        if (root is null)
            return new ProjectMediaList("auto", null, null, [], []);

        var ov = GetOverride(root);
        var selectedRel = string.Equals(ov?.IconMode, "file", StringComparison.OrdinalIgnoreCase)
            ? NormalizeRel(ov?.RelativePath)
            : null;
        var autoFile = Scrape(root).FilePath;
        var activeRel = selectedRel ?? (ov?.IconMode == "upload" ? null : ToRelativePath(root, autoFile));

        var projectName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? "";
        var projectSlug = NormalizeSlug(projectName);

        var htmlFiles = new List<(string Path, int Depth, bool LowPriority)>();
        var manifestFiles = new List<(string Path, int Depth, bool LowPriority)>();
        var scoreByRel = new Dictionary<string, (int Score, bool Suggested, int Depth)>(StringComparer.OrdinalIgnoreCase);

        void Record(string fullPath, int score, bool suggested, int depth)
        {
            var rel = ToRelativePath(root, fullPath);
            if (rel is null) return;
            if (scoreByRel.TryGetValue(rel, out var prev))
            {
                if (score > prev.Score || (suggested && !prev.Suggested))
                    scoreByRel[rel] = (Math.Max(score, prev.Score), suggested || prev.Suggested, Math.Min(depth, prev.Depth));
            }
            else
            {
                scoreByRel[rel] = (score, suggested, depth);
            }
        }

        var queue = new Queue<(string Dir, int Depth, bool LowPriority, bool InPreferred)>();
        queue.Enqueue((root, 0, false, false));
        var visited = 0;

        while (queue.Count > 0 && visited < MaxVisitedDirs && scoreByRel.Count < MaxPhotoCount * 2)
        {
            var (dir, depth, lowPrio, inPref) = queue.Dequeue();
            visited++;

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name)) continue;

                if (depth <= MaxHtmlDepth)
                {
                    if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("app.html", StringComparison.OrdinalIgnoreCase))
                    {
                        if (htmlFiles.Count < 16) htmlFiles.Add((file, depth, lowPrio));
                        continue;
                    }
                    if (name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("site.webmanifest", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("manifest.webmanifest", StringComparison.OrdinalIgnoreCase))
                    {
                        if (manifestFiles.Count < 10) manifestFiles.Add((file, depth, lowPrio));
                        continue;
                    }
                }

                var ext = Path.GetExtension(name);
                if (!AllowedExtensions.Contains(ext)) continue;
                if (ValidateImageFile(root, file, ext, MaxPhotoBytes) is null) continue;
                if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase) && IsSvgSpriteSheet(file)) continue;

                var directScore = ScoreDirectFile(name, ext, depth, lowPrio, inPref, projectSlug);
                if (directScore > 0)
                {
                    Record(file, directScore, suggested: true, depth);
                }
                else
                {
                    var photoScore = 20 + FormatBonus(ext) + (inPref ? 4 : 0) - depth * 2 - (lowPrio ? 10 : 0);
                    Record(file, photoScore, suggested: false, depth);
                }
            }

            if (depth >= MaxPhotoScanDepth) continue;

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (var sub in subdirs)
            {
                var subName = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(subName) || SkipDirs.Contains(subName)) continue;
                if (subName.StartsWith('.') && !subName.Equals(".well-known", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    if (File.GetAttributes(sub).HasFlag(FileAttributes.ReparsePoint)) continue;
                }
                catch { continue; }

                var childLow = lowPrio || LowPriorityDirs.Contains(subName);
                var childPref = inPref || PreferredAssetDirs.Contains(subName);
                queue.Enqueue((sub, depth + 1, childLow, childPref));
            }
        }

        foreach (var (htmlPath, depth, lowPrio) in htmlFiles)
        {
            foreach (var cand in ScrapeHtml(root, htmlPath, depth, lowPrio))
                if (cand.FilePath is not null) Record(cand.FilePath, cand.Score, suggested: true, depth);
        }

        foreach (var (manifestPath, depth, lowPrio) in manifestFiles)
        {
            foreach (var cand in ScrapeManifest(root, manifestPath, depth, lowPrio))
                if (cand.FilePath is not null) Record(cand.FilePath, cand.Score, suggested: true, depth);
        }

        var suggested = scoreByRel
            .Where(kv => kv.Value.Suggested)
            .OrderByDescending(kv => kv.Value.Score)
            .ThenBy(kv => kv.Value.Depth)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(24)
            .Select(kv => ToCandidate(kv.Key, true, kv.Value.Score, activeRel))
            .ToArray();

        var suggestedSet = new HashSet<string>(suggested.Select(s => s.RelativePath), StringComparer.OrdinalIgnoreCase);

        var photos = scoreByRel
            .Where(kv => !suggestedSet.Contains(kv.Key))
            .OrderByDescending(kv => kv.Value.Score)
            .ThenBy(kv => kv.Value.Depth)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Take(MaxPhotoCount)
            .Select(kv => ToCandidate(kv.Key, false, kv.Value.Score, activeRel))
            .ToArray();

        return new ProjectMediaList(
            IconMode: ov?.IconMode ?? "auto",
            SelectedRelativePath: activeRel,
            CustomName: ov?.CustomName,
            Suggested: suggested,
            Photos: photos);
    }

    public static (int Status, object Body) ApplyEdit(string? projectFolder, EditRequest req)
    {
        var root = NormalizeRoot(projectFolder);
        if (root is null)
            return (404, new { error = "Project folder not found on this PC." });

        var mode = req.IconMode?.Trim().ToLowerInvariant();
        string? validatedRel = null;
        byte[]? uploadBytes = null;
        string? uploadExt = null;

        if (mode == "file")
        {
            var rel = NormalizeRel(req.RelativePath);
            if (rel is null || ReadRelativeImage(root, rel) is null)
                return (400, new { error = "Selected image file was not found in this project." });
            validatedRel = rel;
        }
        else if (mode == "upload")
        {
            if (string.IsNullOrWhiteSpace(req.UploadDataUrl)
                || !TryDecodeDataUri(req.UploadDataUrl.Trim(), out var bytes, out var mime, MaxUploadBytes))
                return (400, new { error = "Unsupported or too large image upload (max 1 MB)." });
            uploadBytes = bytes;
            uploadExt = ExtensionForMime(mime);
            if (uploadExt is null)
                return (400, new { error = "Unsupported image format." });
        }
        else if (mode is not (null or "" or "auto"))
        {
            return (400, new { error = "Invalid icon mode." });
        }

        string? oldUploadToDelete = null;
        string? cleanName = null;
        var hasNameUpdate = req.Name is not null;
        if (hasNameUpdate)
        {
            cleanName = req.Name!.Trim();
            if (cleanName.Length > 48) cleanName = cleanName[..48].Trim();
            if (cleanName.Length == 0) cleanName = null;
        }

        lock (OverrideGate)
        {
            var map = LoadOverridesLocked();
            map.TryGetValue(root, out var existing);
            var next = new ProjectOverride
            {
                CustomName = hasNameUpdate ? cleanName : existing?.CustomName,
                IconMode = existing?.IconMode ?? "auto",
                RelativePath = existing?.RelativePath,
                UploadFile = existing?.UploadFile,
                Hidden = existing?.Hidden ?? false,
            };

            if (mode == "auto")
            {
                oldUploadToDelete = next.UploadFile;
                next.IconMode = "auto";
                next.RelativePath = null;
                next.UploadFile = null;
            }
            else if (mode == "file" && validatedRel is not null)
            {
                oldUploadToDelete = next.UploadFile;
                next.IconMode = "file";
                next.RelativePath = validatedRel;
                next.UploadFile = null;
            }
            else if (mode == "upload" && uploadBytes is not null && uploadExt is not null)
            {
                Directory.CreateDirectory(UploadsDir);
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToLowerInvariant())))[..12].ToLowerInvariant();
                var rev = ComputeRevision(uploadBytes);
                var fileName = $"{hash}-{rev}{uploadExt}";
                var target = Path.Combine(UploadsDir, fileName);
                File.WriteAllBytes(target, uploadBytes);
                if (!string.Equals(next.UploadFile, fileName, StringComparison.OrdinalIgnoreCase))
                    oldUploadToDelete = next.UploadFile;
                next.IconMode = "upload";
                next.RelativePath = null;
                next.UploadFile = fileName;
            }

            if (!next.Hidden && string.IsNullOrWhiteSpace(next.CustomName) && next.IconMode == "auto")
                map.Remove(root);
            else
                map[root] = next;

            SaveOverridesLocked();
        }

        if (!string.IsNullOrWhiteSpace(oldUploadToDelete))
        {
            try { File.Delete(Path.Combine(UploadsDir, oldUploadToDelete)); } catch { }
        }

        Cache.TryRemove(root, out _);
        var updated = Read(root);
        var fallbackLabel = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return (200, new
        {
            ok = true,
            name = GetCustomName(root) ?? (string.IsNullOrWhiteSpace(fallbackLabel) ? root : fallbackLabel),
            iconRev = updated?.Revision,
        });
    }

    private static ImageCandidate ToCandidate(string rel, bool suggested, int score, string? activeRel)
    {
        var slash = rel.LastIndexOf('/');
        var name = slash >= 0 ? rel[(slash + 1)..] : rel;
        var dir = slash > 0 ? rel[..slash] : "";
        var selected = activeRel is not null && string.Equals(rel, activeRel, StringComparison.OrdinalIgnoreCase);
        return new ImageCandidate(rel, name, dir, suggested, selected, score);
    }

    private static string? ToRelativePath(string root, string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;
        if (!IsInsideDirectory(root, fullPath)) return null;
        try
        {
            var rel = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
            return rel.StartsWith("..", StringComparison.Ordinal) ? null : rel;
        }
        catch { return null; }
    }

    private static string? NormalizeRel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var rel = raw.Trim().Replace('\\', '/').TrimStart('/');
        return rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal) ? null : rel;
    }

    private static string? NormalizeRoot(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        try
        {
            var full = Path.GetFullPath(folder.Trim().Trim('"'));
            return Directory.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsInsideDirectory(string rootDir, string candidatePath)
    {
        try
        {
            var rootFull = Path.GetFullPath(rootDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var candFull = Path.GetFullPath(candidatePath);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!candFull.StartsWith(rootFull, cmp)) return false;

            // Reject symlinks/reparse points that resolve outside the project root.
            var info = new FileInfo(candFull);
            if (info.LinkTarget is not null)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is null || !Path.GetFullPath(resolved.FullName).StartsWith(rootFull, cmp))
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class Candidate
    {
        public int Score { get; init; }
        public string? FilePath { get; init; }
        public byte[]? InlineBytes { get; init; }
        public string? ContentType { get; init; }
    }

    private static (string? FilePath, FaviconData? Data) Scrape(string root)
    {
        Candidate? best = null;
        void Consider(Candidate c)
        {
            if (best is null || c.Score > best.Score) best = c;
        }

        var projectName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? "";
        var projectSlug = NormalizeSlug(projectName);

        var htmlFiles = new List<(string Path, int Depth, bool LowPriority)>();
        var manifestFiles = new List<(string Path, int Depth, bool LowPriority)>();

        var queue = new Queue<(string Dir, int Depth, bool LowPriority, bool InPreferred)>();
        queue.Enqueue((root, 0, false, false));
        var visited = 0;

        while (queue.Count > 0 && visited < MaxVisitedDirs)
        {
            var (dir, depth, lowPrio, inPref) = queue.Dequeue();
            visited++;

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir); }
            catch { continue; }

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (string.IsNullOrEmpty(name)) continue;

                if (depth <= MaxHtmlDepth)
                {
                    if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("app.html", StringComparison.OrdinalIgnoreCase))
                    {
                        if (htmlFiles.Count < 16) htmlFiles.Add((file, depth, lowPrio));
                        continue;
                    }
                    if (name.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("site.webmanifest", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("manifest.webmanifest", StringComparison.OrdinalIgnoreCase))
                    {
                        if (manifestFiles.Count < 10) manifestFiles.Add((file, depth, lowPrio));
                        continue;
                    }
                }

                var ext = Path.GetExtension(name);
                if (!AllowedExtensions.Contains(ext)) continue;

                var score = ScoreDirectFile(name, ext, depth, lowPrio, inPref, projectSlug);
                if (score <= 0) continue;
                if (best is not null && score <= best.Score) continue;

                if (ValidateImageFile(root, file, ext, MaxIconBytes) is { } mime)
                {
                    if (ext.Equals(".svg", StringComparison.OrdinalIgnoreCase) && IsSvgSpriteSheet(file))
                        continue;
                    Consider(new Candidate { Score = score, FilePath = file, ContentType = mime });
                }
            }

            if (depth >= MaxScanDepth) continue;

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch { continue; }

            foreach (var sub in subdirs)
            {
                var subName = Path.GetFileName(sub);
                if (string.IsNullOrEmpty(subName)) continue;
                if (SkipDirs.Contains(subName)) continue;
                if (subName.StartsWith('.') && !subName.Equals(".well-known", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    var attrs = File.GetAttributes(sub);
                    if (attrs.HasFlag(FileAttributes.ReparsePoint)) continue;
                }
                catch { continue; }

                var childLow = lowPrio || LowPriorityDirs.Contains(subName);
                var childPref = inPref || PreferredAssetDirs.Contains(subName);
                queue.Enqueue((sub, depth + 1, childLow, childPref));
            }
        }

        foreach (var (htmlPath, depth, lowPrio) in htmlFiles)
        {
            foreach (var cand in ScrapeHtml(root, htmlPath, depth, lowPrio))
                Consider(cand);
        }

        foreach (var (manifestPath, depth, lowPrio) in manifestFiles)
        {
            foreach (var cand in ScrapeManifest(root, manifestPath, depth, lowPrio))
                Consider(cand);
        }

        if (best is null) return (null, null);

        if (best.InlineBytes is { Length: > 0 } inlineBytes && best.ContentType is not null)
        {
            var rev = ComputeRevision(inlineBytes);
            return (null, new FaviconData(inlineBytes, best.ContentType, rev));
        }

        if (best.FilePath is not null && best.ContentType is not null)
        {
            try
            {
                var bytes = File.ReadAllBytes(best.FilePath);
                if (bytes.Length == 0 || bytes.Length > MaxIconBytes) return (null, null);
                var rev = ComputeRevision(bytes);
                return (best.FilePath, new FaviconData(bytes, best.ContentType, rev));
            }
            catch
            {
                return (null, null);
            }
        }

        return (null, null);
    }

    private static IEnumerable<Candidate> ScrapeHtml(string root, string htmlPath, int depth, bool lowPrio)
    {
        string html;
        try
        {
            var fi = new FileInfo(htmlPath);
            if (!fi.Exists || fi.Length == 0 || fi.Length > MaxHtmlBytes) yield break;
            html = File.ReadAllText(htmlPath);
        }
        catch { yield break; }

        var htmlDir = Path.GetDirectoryName(htmlPath) ?? root;

        foreach (Match tag in LinkTagRx().Matches(html))
        {
            string? rel = null, href = null, sizes = null;
            foreach (Match attr in HtmlAttrRx().Matches(tag.Value))
            {
                var name = attr.Groups["name"].Value.ToLowerInvariant();
                var val = attr.Groups["dq"].Success ? attr.Groups["dq"].Value
                    : attr.Groups["sq"].Success ? attr.Groups["sq"].Value
                    : attr.Groups["uq"].Value;
                if (name == "rel") rel = val;
                else if (name == "href") href = val;
                else if (name == "sizes") sizes = val;
            }

            if (string.IsNullOrWhiteSpace(rel) || string.IsNullOrWhiteSpace(href)) continue;
            var relTokens = rel.ToLowerInvariant().Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var isIconRel = relTokens.Contains("icon")
                || relTokens.Contains("apple-touch-icon")
                || relTokens.Contains("apple-touch-icon-precomposed");
            if (!isIconRel) continue;

            var trimmedHref = href.Trim();
            var relBonus = relTokens.Contains("icon") ? 12 : 6;
            var depthPenalty = depth * 3 + (lowPrio ? 30 : 0);

            if (trimmedHref.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            {
                if (TryDecodeDataUri(trimmedHref, out var bytes, out var mime, MaxIconBytes))
                {
                    var fmtBonus = mime == "image/svg+xml" ? 6 : mime == "image/png" ? 4 : 2;
                    yield return new Candidate
                    {
                        Score = 104 + relBonus + fmtBonus - depthPenalty,
                        InlineBytes = bytes,
                        ContentType = mime,
                    };
                }
                continue;
            }

            var resolved = ResolveLocalHref(root, htmlDir, trimmedHref);
            if (resolved is null) continue;
            var ext = Path.GetExtension(resolved);
            if (ValidateImageFile(root, resolved, ext, MaxIconBytes) is not { } contentType) continue;

            var formatBonus = FormatBonus(ext);
            var sizeBonus = ParsePreferredSizeBonus(sizes);
            yield return new Candidate
            {
                Score = 106 + relBonus + formatBonus + sizeBonus - depthPenalty,
                FilePath = resolved,
                ContentType = contentType,
            };
        }
    }

    private static IEnumerable<Candidate> ScrapeManifest(string root, string manifestPath, int depth, bool lowPrio)
    {
        string raw;
        try
        {
            var fi = new FileInfo(manifestPath);
            if (!fi.Exists || fi.Length == 0 || fi.Length > MaxHtmlBytes) yield break;
            raw = File.ReadAllText(manifestPath);
        }
        catch { yield break; }

        JsonDocument? doc = null;
        try { doc = JsonDocument.Parse(raw); }
        catch { yield break; }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) yield break;
            if (!doc.RootElement.TryGetProperty("icons", out var icons) || icons.ValueKind != JsonValueKind.Array)
                yield break;

            var manifestDir = Path.GetDirectoryName(manifestPath) ?? root;
            var depthPenalty = depth * 3 + (lowPrio ? 30 : 0);

            foreach (var item in icons.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (!item.TryGetProperty("src", out var srcEl) || srcEl.ValueKind != JsonValueKind.String) continue;
                var src = srcEl.GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(src)) continue;

                var sizes = item.TryGetProperty("sizes", out var szEl) && szEl.ValueKind == JsonValueKind.String
                    ? szEl.GetString()
                    : null;

                var resolved = ResolveLocalHref(root, manifestDir, src);
                if (resolved is null) continue;
                var ext = Path.GetExtension(resolved);
                if (ValidateImageFile(root, resolved, ext, MaxIconBytes) is not { } contentType) continue;

                yield return new Candidate
                {
                    Score = 96 + FormatBonus(ext) + ParsePreferredSizeBonus(sizes) - depthPenalty,
                    FilePath = resolved,
                    ContentType = contentType,
                };
            }
        }
    }

    private static string? ResolveLocalHref(string root, string baseDir, string href)
    {
        if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || href.StartsWith("//", StringComparison.Ordinal))
            return null;

        var clean = href.Trim();
        var q = clean.IndexOfAny(['?', '#']);
        if (q >= 0) clean = clean[..q];
        clean = clean.Replace("%PUBLIC_URL%", "", StringComparison.OrdinalIgnoreCase)
                     .Replace("${BASE_URL}", "", StringComparison.OrdinalIgnoreCase);
        try { clean = Uri.UnescapeDataString(clean); } catch { }
        clean = clean.Trim();
        if (clean.Length == 0) return null;

        var rel = clean.TrimStart('/', '\\').Replace('/', Path.DirectorySeparatorChar);
        if (rel.Length == 0 || rel.Contains("..", StringComparison.Ordinal)) return null;

        string[] bases =
        [
            baseDir,
            Path.Combine(baseDir, "public"),
            Path.Combine(baseDir, "static"),
            Path.Combine(root, "public"),
            Path.Combine(root, "static"),
            root,
        ];

        foreach (var b in bases)
        {
            try
            {
                var candidate = Path.GetFullPath(Path.Combine(b, rel));
                if (IsInsideDirectory(root, candidate) && File.Exists(candidate))
                    return candidate;
            }
            catch { }
        }
        return null;
    }

    internal static bool TryDecodeDataUri(string uri, out byte[] bytes, out string contentType, int maxBytes = MaxIconBytes)
    {
        bytes = [];
        contentType = "";
        var comma = uri.IndexOf(',');
        if (comma <= 5) return false;

        var meta = uri[5..comma];
        var payload = uri[(comma + 1)..];
        var isBase64 = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase);
        var mimePart = meta.Split(';')[0].Trim().ToLowerInvariant();

        if (mimePart is not ("image/svg+xml" or "image/png" or "image/x-icon" or "image/vnd.microsoft.icon" or "image/webp" or "image/jpeg" or "image/gif"))
            return false;

        try
        {
            bytes = isBase64
                ? Convert.FromBase64String(payload)
                : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
        }
        catch
        {
            return false;
        }

        if (bytes.Length == 0 || bytes.Length > maxBytes) return false;
        contentType = mimePart == "image/vnd.microsoft.icon" ? "image/x-icon" : mimePart;
        return true;
    }

    private static int ScoreDirectFile(string fileName, string ext, int depth, bool lowPrio, bool inPref, string projectSlug)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var lower = stem.ToLowerInvariant();
        var slug = NormalizeSlug(stem);

        int baseScore;
        if (lower == "favicon")
            baseScore = 100;
        else if (lower.StartsWith("favicon-", StringComparison.Ordinal) || lower.StartsWith("favicon_", StringComparison.Ordinal))
            baseScore = 96 + (lower.Contains("64") || lower.Contains("96") || lower.Contains("128") || lower.Contains("192") ? 2 : 0);
        else if (lower == "apple-touch-icon" || lower.StartsWith("apple-touch-icon-", StringComparison.Ordinal))
            baseScore = 92;
        else if (lower is "icon" or "app-icon" or "app_icon" or "appicon" or "icon-192" or "icon-512" or "icon-180")
            baseScore = 88;
        else if (lower == "logo" || (projectSlug.Length >= 3 && (slug == projectSlug + "logo" || slug == projectSlug + "icon")))
            baseScore = 84;
        else if (lower.Contains("favicon", StringComparison.Ordinal))
            baseScore = 80;
        else if (lower.Contains("logo", StringComparison.Ordinal) && !lower.Contains("storelogo", StringComparison.Ordinal))
            baseScore = 68 - (lower.Contains("dark") || lower.Contains("white") || lower.Contains("banner") ? 4 : 0);
        else if (lower.Contains("icon", StringComparison.Ordinal) && lower != "icons")
            baseScore = 54 - (lower.Contains("maskable") ? 6 : 0);
        else
            return 0;

        var score = baseScore + FormatBonus(ext) + (inPref ? 4 : 0) - depth * 3 - (lowPrio ? 30 : 0);
        return Math.Max(1, score);
    }

    private static int FormatBonus(string ext) => ext.ToLowerInvariant() switch
    {
        ".svg" => 6,
        ".png" => 4,
        ".webp" => 3,
        ".ico" => 2,
        _ => 0,
    };

    private static int ParsePreferredSizeBonus(string? sizes)
    {
        if (string.IsNullOrWhiteSpace(sizes)) return 0;
        if (sizes.Contains("any", StringComparison.OrdinalIgnoreCase)) return 4;
        var m = Regex.Match(sizes, @"(\d{2,4})x(\d{2,4})", RegexOptions.IgnoreCase);
        if (!m.Success || !int.TryParse(m.Groups[1].Value, out var px)) return 0;
        return px switch
        {
            >= 64 and <= 256 => 3,
            > 256 and <= 512 => 2,
            >= 32 => 1,
            _ => 0,
        };
    }

    private static string? ValidateImageFile(string root, string path, string ext, int maxBytes)
    {
        if (!AllowedExtensions.Contains(ext)) return null;
        if (!IsInsideDirectory(root, path)) return null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0 || fi.Length > maxBytes) return null;
        }
        catch { return null; }

        return MimeForExtension(ext);
    }

    private static string? MimeForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        ".webp" => "image/webp",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        _ => null,
    };

    private static string? ExtensionForMime(string mime) => mime.ToLowerInvariant() switch
    {
        "image/svg+xml" => ".svg",
        "image/png" => ".png",
        "image/x-icon" => ".ico",
        "image/webp" => ".webp",
        "image/jpeg" => ".jpg",
        "image/gif" => ".gif",
        _ => null,
    };

    private static bool IsSvgSpriteSheet(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Length > 256 * 1024) return true;
            var text = File.ReadAllText(path);
            return text.Contains("<symbol", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizeSlug(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private static string ComputeRevision(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant();
}

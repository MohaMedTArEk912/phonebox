using System.Text;
using PhoneBox.Agent;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class ProjectFaviconTests : IDisposable
{
    private readonly string _tempRoot;

    public ProjectFaviconTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "phonebox-favicon-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
        ProjectFavicons.SetStorageDirectoryForTests(Path.Combine(_tempRoot, "_store"));
    }

    public void Dispose()
    {
        ProjectFavicons.SetStorageDirectoryForTests(null);
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    private string MakeProject(string name)
    {
        var dir = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void ScrapesHtmlLinkIconFromPublicFolder()
    {
        var proj = MakeProject("web-app");
        Directory.CreateDirectory(Path.Combine(proj, "public"));
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 16\"><circle cx=\"8\" cy=\"8\" r=\"6\"/></svg>";
        File.WriteAllText(Path.Combine(proj, "public", "brand-mark.svg"), svg);
        File.WriteAllText(Path.Combine(proj, "index.html"),
            "<!doctype html><html><head><link rel=\"icon\" type=\"image/svg+xml\" href=\"/brand-mark.svg?v=2\"></head></html>");

        var data = ProjectFavicons.Read(proj);

        Assert.NotNull(data);
        Assert.Equal("image/svg+xml", data!.ContentType);
        Assert.Equal(svg, Encoding.UTF8.GetString(data.Bytes));
        Assert.False(string.IsNullOrWhiteSpace(data.Revision));
    }

    [Fact]
    public void ScrapesInlineSvgDataUriFromIndexHtml()
    {
        var proj = MakeProject("inline-app");
        File.WriteAllText(Path.Combine(proj, "index.html"),
            "<html><head><link rel='icon' href='data:image/svg+xml,<svg xmlns=%22http://www.w3.org/2000/svg%22><rect width=%2216%22 height=%2216%22/></svg>'></head></html>");

        var data = ProjectFavicons.Read(proj);

        Assert.NotNull(data);
        Assert.Equal("image/svg+xml", data!.ContentType);
        Assert.Contains("<svg", Encoding.UTF8.GetString(data.Bytes));
    }

    [Fact]
    public void ScrapesManifestIconsWhenNoHtmlLinkExists()
    {
        var proj = MakeProject("pwa-app");
        Directory.CreateDirectory(Path.Combine(proj, "icons"));
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02 };
        File.WriteAllBytes(Path.Combine(proj, "icons", "pwa-192.png"), png);
        File.WriteAllText(Path.Combine(proj, "manifest.json"),
            """{"name":"PWA","icons":[{"src":"icons/pwa-192.png","sizes":"192x192","type":"image/png"}]}""");

        var data = ProjectFavicons.Read(proj);

        Assert.NotNull(data);
        Assert.Equal("image/png", data!.ContentType);
        Assert.Equal(png, data.Bytes);
    }

    [Fact]
    public void PrefersFaviconSvgOverSpriteSheetAndDeepIcons()
    {
        var proj = MakeProject("vite-app");
        Directory.CreateDirectory(Path.Combine(proj, "public"));
        Directory.CreateDirectory(Path.Combine(proj, "tests", "fixtures"));
        var fav = "<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M0 0h10v10z\"/></svg>";
        var sprite = "<svg xmlns=\"http://www.w3.org/2000/svg\"><symbol id=\"a\"></symbol></svg>";
        File.WriteAllText(Path.Combine(proj, "public", "favicon.svg"), fav);
        File.WriteAllText(Path.Combine(proj, "public", "icons.svg"), sprite);
        File.WriteAllText(Path.Combine(proj, "tests", "fixtures", "favicon.svg"), "<svg/>");

        var data = ProjectFavicons.Read(proj);

        Assert.NotNull(data);
        Assert.Equal(fav, Encoding.UTF8.GetString(data!.Bytes));
    }

    [Fact]
    public void RejectsPathTraversalInHtmlHref()
    {
        var outside = Path.Combine(_tempRoot, "secret.png");
        File.WriteAllBytes(outside, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4]);

        var proj = MakeProject("traversal-app");
        File.WriteAllText(Path.Combine(proj, "index.html"),
            "<html><head><link rel=\"icon\" href=\"../secret.png\"></head></html>");

        Assert.Null(ProjectFavicons.Read(proj));
    }

    [Fact]
    public void ReturnsNullWhenProjectHasNoIcons()
    {
        var proj = MakeProject("cli-tool");
        File.WriteAllText(Path.Combine(proj, "README.md"), "# CLI");

        Assert.Null(ProjectFavicons.Read(proj));
    }

    [Fact]
    public void ListsSuggestedIconsAndAllProjectPhotos()
    {
        var proj = MakeProject("gallery-app");
        Directory.CreateDirectory(Path.Combine(proj, "public"));
        Directory.CreateDirectory(Path.Combine(proj, "assets", "photos"));
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01 };
        File.WriteAllText(Path.Combine(proj, "public", "favicon.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        File.WriteAllBytes(Path.Combine(proj, "assets", "photos", "hero-banner.png"), png);
        File.WriteAllBytes(Path.Combine(proj, "assets", "photos", "team-shot.jpg"), [0xFF, 0xD8, 0xFF, 0xE0]);

        var list = ProjectFavicons.ListCandidates(proj);

        Assert.Contains(list.Suggested, c => c.RelativePath == "public/favicon.svg" && c.Suggested);
        Assert.Contains(list.Photos, c => c.RelativePath == "assets/photos/hero-banner.png" && !c.Suggested);
        Assert.Contains(list.Photos, c => c.RelativePath == "assets/photos/team-shot.jpg" && !c.Suggested);
    }

    [Fact]
    public void ApplyEdit_AllowsChoosingProjectPhotoRenamingUploadingAndResetting()
    {
        var proj = MakeProject("editable-app");
        Directory.CreateDirectory(Path.Combine(proj, "photos"));
        var fav = Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><circle r=\"5\"/></svg>");
        var photo = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x09, 0x08 };
        File.WriteAllBytes(Path.Combine(proj, "favicon.svg"), fav);
        File.WriteAllBytes(Path.Combine(proj, "photos", "cover.png"), photo);

        // Choose a project photo & rename
        var (status1, _) = ProjectFavicons.ApplyEdit(proj, new ProjectFavicons.EditRequest(
            Name: "My Cool App",
            IconMode: "file",
            RelativePath: "photos/cover.png"));
        Assert.Equal(200, status1);
        Assert.Equal("My Cool App", ProjectFavicons.GetCustomName(proj));
        var picked = ProjectFavicons.Read(proj);
        Assert.NotNull(picked);
        Assert.Equal("image/png", picked!.ContentType);
        Assert.Equal(photo, picked.Bytes);

        // Reject traversal path
        var (badStatus, _) = ProjectFavicons.ApplyEdit(proj, new ProjectFavicons.EditRequest(
            IconMode: "file",
            RelativePath: "../outside.png"));
        Assert.Equal(400, badStatus);

        // Upload custom icon
        var b64 = Convert.ToBase64String(photo);
        var (status2, _) = ProjectFavicons.ApplyEdit(proj, new ProjectFavicons.EditRequest(
            IconMode: "upload",
            UploadDataUrl: "data:image/png;base64," + b64));
        Assert.Equal(200, status2);
        var uploaded = ProjectFavicons.Read(proj);
        Assert.NotNull(uploaded);
        Assert.Equal("image/png", uploaded!.ContentType);
        Assert.Equal(photo, uploaded.Bytes);

        // Reset to auto icon
        var (status3, _) = ProjectFavicons.ApplyEdit(proj, new ProjectFavicons.EditRequest(IconMode: "auto"));
        Assert.Equal(200, status3);
        var autoIcon = ProjectFavicons.Read(proj);
        Assert.NotNull(autoIcon);
        Assert.Equal("image/svg+xml", autoIcon!.ContentType);
        Assert.Equal(fav, autoIcon.Bytes);
    }

    [Fact]
    public void HideAndRestoreProject_PersistsStateAndCountsHidden()
    {
        var proj = MakeProject("removable-app");
        Assert.False(ProjectFavicons.IsHidden(proj));
        Assert.Equal(0, ProjectFavicons.HiddenCount());

        ProjectFavicons.SetHidden(proj, true);
        Assert.True(ProjectFavicons.IsHidden(proj));
        Assert.Equal(1, ProjectFavicons.HiddenCount());

        var restored = ProjectFavicons.RestoreAllHidden();
        Assert.Equal(1, restored);
        Assert.False(ProjectFavicons.IsHidden(proj));
        Assert.Equal(0, ProjectFavicons.HiddenCount());
    }

    [Fact]
    public void MoveOverride_CopiesNameAndIcon_HidesOldFolder_AndClearsMissingFile()
    {
        var oldProj = MakeProject("old-dir");
        var newProj = MakeProject("new-dir");
        Directory.CreateDirectory(Path.Combine(oldProj, "photos"));
        var photo = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x03, 0x04 };
        File.WriteAllBytes(Path.Combine(oldProj, "photos", "cover.png"), photo);

        var (status, _) = ProjectFavicons.ApplyEdit(oldProj, new ProjectFavicons.EditRequest(
            Name: "Renamed App",
            IconMode: "file",
            RelativePath: "photos/cover.png"));
        Assert.Equal(200, status);

        Assert.True(ProjectFavicons.MoveOverride(oldProj, newProj));
        Assert.True(ProjectFavicons.IsHidden(oldProj));
        Assert.False(ProjectFavicons.IsHidden(newProj));
        Assert.Equal("Renamed App", ProjectFavicons.GetCustomName(newProj));
        // File does not exist under newProj, so relative override is cleared cleanly.
        Assert.Null(ProjectFavicons.Read(newProj));
    }
}

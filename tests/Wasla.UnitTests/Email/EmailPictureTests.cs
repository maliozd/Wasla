using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Infrastructure.Email;
using Wasla.UnitTests.Admin;
using Wasla.Web.Routing;

namespace Wasla.UnitTests.Email;

/// <summary>
/// The email pictures (docs/operations/email.md, Pictures). A sent email asks Wasla.Web for them for as long as somebody
/// keeps it, so the files are pinned byte for byte here. The caching test serves the real files with the options Program.cs
/// uses, over loopback HTTP; it proves nothing about Nginx or a mail program.
/// </summary>
public sealed partial class EmailPictureTests
{
    /// <summary>
    /// Every picture ever used in a sent email. Never change, rename or remove one, and never edit its hash: add a new file
    /// with a new name instead, and a line for it here.
    /// </summary>
    private static readonly Dictionary<string, string> Pictures = new(StringComparer.Ordinal)
    {
        ["board-grid-1.png"] = "7ddae5c9e8a4bd0b6e9f2528cb5c6f65bbe8805be3a323e8ab17663d26e40551",
        ["slip-bottom-1.png"] = "c400edb894014ad69721b8238c653a8b83c2ae4896baa8eee3a45b103d10f8f6",
        ["slip-top-1.png"] = "2dd46724ee6c4b6c9abaefb7454399c18936a819763ccea6d7b3820138bf984b",
        ["ticket-rail-1.png"] = "1386bc0b4f862f9c0904f8b52a6edba4c3047be4fd437f0ed9df5521629c0a7a",
        ["wasla-logo-1.png"] = "e3d7748350bb33011378058b5967dc9befad29b14ebc9f097882d3acb468537c"
    };

    private static string WebRoot => TenantOperationsRulesTests.RepoFile("src", "Wasla.Web", "wwwroot");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void EveryPicture_StaysTheFileThatWasSent()
    {
        var folder = Path.Combine(WebRoot, EmailTemplateRenderer.ImagePath.Trim('/'));

        var files = Directory.GetFiles(folder).ToDictionary(
            f => Path.GetFileName(f), f => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f))).ToLowerInvariant(), StringComparer.Ordinal);

        Assert.Equal(Pictures.OrderBy(p => p.Key, StringComparer.Ordinal), files.OrderBy(f => f.Key, StringComparer.Ordinal));
    }

    [Fact]
    public void ATemplate_AsksOnlyForThosePictures()
    {
        var assembly = typeof(EmailTemplateRenderer).Assembly;
        var asked = assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith(".html", StringComparison.Ordinal))
            .SelectMany(name =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
                return PictureName().Matches(reader.ReadToEnd()).Select(m => m.Groups[1].Value);
            })
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(asked);
        Assert.Empty(asked.Except(Pictures.Keys));
    }

    [Fact]
    public async Task Web_ServesAPicture_ToKeepForAYear_AndNoOtherFile()
    {
        Assert.Equal(EmailTemplateRenderer.ImagePath, EmailPictureFiles.Path);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production, WebRootPath = WebRoot });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.UseStaticFiles(EmailPictureFiles.StaticFileOptions());
        await app.StartAsync(Ct);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        foreach (var name in Pictures.Keys)
        {
            using var picture = await client.GetAsync($"/images/email/{name}", Ct);
            Assert.Equal((HttpStatusCode.OK, "image/png"), (picture.StatusCode, picture.Content.Headers.ContentType?.MediaType));
            Assert.Equal("public, max-age=31536000, immutable", Assert.Single(picture.Headers.GetValues("Cache-Control")));
            Assert.False(picture.Headers.Contains("Set-Cookie"));
        }

        using var stylesheet = await client.GetAsync("/css/site.css", Ct);
        Assert.Equal(HttpStatusCode.OK, stylesheet.StatusCode);
        Assert.Null(stylesheet.Headers.CacheControl);
        using var missing = await client.GetAsync("/images/email/none.png", Ct);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Null(missing.Headers.CacheControl);
    }

    [GeneratedRegex(@"\{\{ImageBaseUrl\}\}/([^""')]+)")]
    private static partial Regex PictureName();
}

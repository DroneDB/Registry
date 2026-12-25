using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using NUnit.Framework;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The application for photogrammetry in the browser under <c>/websfm/</c>: served only while
/// <c>AppSettings:LocalProcessing:Enabled</c>, with cross-origin isolation and a content security policy on every
/// answer below it, never the Hub's page; no other response changes.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~LocalProcessingHttpTests"
/// </summary>
[TestFixture(true)]
[TestFixture(false)]
[NonParallelizable]
public sealed class LocalProcessingHttpTests(bool enabled) : IDisposable
{
    private const string HubPage = "<html>hub</html>";
    private const string AppPage = "<html>app</html>";

    // What the compressed twin of the page holds: another text, so a test sees which of the two is served
    private const string AppPageTwin = "app, compressed at the build";

    private const string Tiles =
        "https://tile.openstreetmap.org https://server.arcgisonline.com https://gibs.earthdata.nasa.gov " +
        "https://s3.amazonaws.com/elevation-tiles-prod/";

    private const string Policy =
        "default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; worker-src 'self' blob:; " +
        "style-src 'self' 'unsafe-inline'; img-src 'self' data: blob: " + Tiles + "; media-src 'self' blob:; " +
        "font-src 'self' data:; connect-src 'self' data: blob: " + Tiles + " https://epsg.io; object-src 'none'; " +
        "base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(enabled
            ? new System.Collections.Generic.Dictionary<string, string> { ["AppSettings:LocalProcessing:Enabled"] = "true" }
            : null);

        // The Hub's build with the application in it, where the host looks for it, before the host starts
        var hub = Path.Combine(_factory.RootPath, MagicStrings.SpaRoot);
        Directory.CreateDirectory(Path.Combine(hub, "websfm", "assets"));
        File.WriteAllText(Path.Combine(hub, "index.html"), HubPage);
        File.WriteAllText(Path.Combine(hub, "websfm", "index.html"), AppPage);
        File.WriteAllText(Path.Combine(hub, "websfm", "index.html.br"), AppPageTwin);
        File.WriteAllText(Path.Combine(hub, "websfm", "assets", "app.js"), "app");

        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    // served: the file of the application the path gives while it is on (null: none, a 404). A doubled slash still
    // reaches the files, so the rule of the folder holds for it too
    [TestCase("/websfm/index.html", AppPage)]
    [TestCase("/websfm/index.html?launch=1", AppPage)]
    [TestCase("/websfm/assets/app.js", "app")]
    [TestCase("//websfm/index.html", AppPage)]
    [TestCase("/websfm", null)]
    [TestCase("/websfm/", null)]
    [TestCase("/websfm/missing.js", null)]
    [TestCase("/websfm/projects/1", null)]
    [TestCase("/websfm/index.html", AppPage, "HEAD")]
    [TestCase("/websfm/missing.js", null, "HEAD")]
    [TestCase("/websfm/index.html", AppPageTwin, "GET", "br")]
    public async Task TheApplication_IsServedWithItsHeaders_OnlyWhileItIsOn(string path, string? served,
        string method = "GET", string? encoding = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), "http://localhost" + path);
        if (encoding != null)
            request.Headers.Add("Accept-Encoding", encoding);
        using var response = await _client.SendAsync(request);

        if (enabled && served != null)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync()).ShouldBe(method == "HEAD" ? string.Empty : served);
            response.Content.Headers.ContentEncoding.ShouldBe(encoding == null ? [] : [encoding]);
        }
        else
        {
            response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
            response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
        }

        Header(response, "Cross-Origin-Opener-Policy").ShouldBe("same-origin");
        Header(response, "Cross-Origin-Embedder-Policy").ShouldBe("require-corp");
        Header(response, "Content-Security-Policy").ShouldBe(Policy);
        if (enabled && served is AppPage or AppPageTwin)
            response.Headers.CacheControl!.NoStore.ShouldBeTrue("a new release must not run an old application");
    }

    // Windows reads '\' as a separator of a file path: a path with one names no file of the Hub, whatever folder it would
    // lead to there
    [Test]
    public async Task APathWithABackslash_Is404([Values("GET", "HEAD", "POST")] string method,
        [Values("/x%5C..%5Cwebsfm/index.html", "/r%5C..%5Cwebsfm/index.html", "/websfm%5Cindex.html",
            "/%5Cwebsfm%5Cindex.html", "/index.html%5C")] string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    // The last two are pages of a dataset with '\' in the name of a file: the page of the Hub, never a file it leads to
    [TestCase("/")]
    [TestCase("/index.html")]
    [TestCase("/websfm-help")]
    [TestCase("/r/org/ds/files/websfm/index.html")]
    [TestCase("/r/org/ds/files/a%5Cb.txt")]
    [TestCase("/r/x%5C..%5C..%5Cwebsfm/index.html")]
    public async Task TheHub_IsServedWithoutThem(string path)
    {
        using var response = await _client.GetAsync(path);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe(HubPage);
        Header(response, "Cross-Origin-Opener-Policy").ShouldBeNull();
        Header(response, "Cross-Origin-Embedder-Policy").ShouldBeNull();
        Header(response, "Content-Security-Policy").ShouldBeNull();
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.Single() : null;
}

using System;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Brands;
using Registry.Web.Utilities;

namespace Registry.Web.Middlewares;

/// <summary>
/// The page of the Hub on a site: <c>index.html</c> with the name of the customer in its title and link preview, and the
/// customer's icon. It answers where the static file would (the file itself and every page of the Hub), before the build
/// time twins: the page is made for each request and has no entity tag, so no cache mixes it with another site's.
/// </summary>
public sealed partial class SiteShellMiddleware(RequestDelegate next, Func<IFileProvider?> files)
{
    private const string Shell = "/index.html";

    [GeneratedRegex(@"<title>.*?</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 200)]
    private static partial Regex Title();

    [GeneratedRegex("""<link\b[^>]*\brel\s*=\s*["']?(?:shortcut icon|icon|apple-touch-icon)\b[^>]*>""",
        RegexOptions.IgnoreCase, 200)]
    private static partial Regex IconLink();

    public async Task InvokeAsync(HttpContext context, BrandReader brands, BrandAssetStore assets)
    {
        var request = context.Request;
        if (RequestSite.Of(context) is not { } site ||
            !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) ||
            RoutesHelper.IsApiPath(request.Path) || files() is not { } provider || !IsPage(request.Path, provider) ||
            await brands.OfAsync(site.OwnerId, context.RequestAborted) is not { } brand ||
            provider.GetFileInfo(Shell) is not { Exists: true } shell)
        {
            await next(context);
            return;
        }

        string html;
        using (var reader = new StreamReader(shell.CreateReadStream(), Encoding.UTF8))
            html = await reader.ReadToEndAsync(context.RequestAborted);

        // The logo of the e-mails is a PNG: link previews do not draw an SVG
        var image = assets.UrlOf(brand.Id, BrandAssetStore.LogoMail) ?? brand.LogoUrl;
        var body = Encoding.UTF8.GetBytes(Brand(html, brand, image == null ? null : site.Origin + image));
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.ContentLength = body.Length;
        context.Response.Headers[HeaderNames.CacheControl] = HubCachePolicy.Document;
        if (HttpMethods.IsGet(request.Method))
            await context.Response.Body.WriteAsync(body, context.RequestAborted);
    }

    // The page itself, or a path that is no file of the Hub: the pages of the Hub answer with index.html
    private static bool IsPage(PathString path, IFileProvider provider) =>
        !path.HasValue || path == "/" || path == Shell || provider.GetFileInfo(path.Value!) is not { Exists: true, IsDirectory: false };

    /// <summary>
    /// <paramref name="html"/> with the name and the icon of <paramref name="brand"/>, and <paramref name="imageUrl"/> in
    /// the link preview. Every value is written encoded: the name is what a customer typed.
    /// </summary>
    internal static string Brand(string html, BrandDto brand, string? imageUrl)
    {
        var encoder = HtmlEncoder.Default;
        var name = encoder.Encode(brand.Name);
        var head = new StringBuilder()
            .Append(Meta("property", "og:type", "website"))
            .Append(Meta("property", "og:site_name", name))
            .Append(Meta("property", "og:title", name))
            .Append(Meta("name", "twitter:card", "summary"));

        if (imageUrl != null)
            head.Append(Meta("property", "og:image", encoder.Encode(imageUrl)));

        if (brand.IconUrl != null)
        {
            var icon = encoder.Encode(brand.IconUrl);
            foreach (var rel in (string[])["icon", "apple-touch-icon"])
                head.Append("<link rel=\"").Append(rel).Append("\" href=\"").Append(icon).Append("\">");
            html = IconLink().Replace(html, "");
        }

        html = Title().Replace(html, _ => $"<title>{name}</title>", 1);

        var end = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        return end < 0 ? html : html.Insert(end, head.ToString());
    }

    // Both values are already encoded
    private static string Meta(string attribute, string key, string content) =>
        $"<meta {attribute}=\"{key}\" content=\"{content}\">";
}

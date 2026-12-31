using System;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Attributes;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Brands;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// The brand of the signed-in owner and its custom subdomain, and the files of the brands as other people read them.
/// Every route is 404 on a server without brands (<c>AppSettings:Sites:Enabled</c>).
/// </summary>
[Authorize]
[ApiController]
[Produces("application/json")]
public class BrandController : ControllerBaseEx
{
    private const string Brand = RoutesHelper.BrandRadix;

    // A file and the framing of its multipart body: a request of another size is refused before it is read
    private const long MaxRequestBytes = OwnerBrands.MaxFileBytes + 64 * 1024;

    private readonly OwnerBrands _brands;
    private readonly OwnerSubdomains _subdomains;

    public BrandController(OwnerBrands brands, OwnerSubdomains subdomains)
    {
        _brands = brands;
        _subdomains = subdomains;
    }

    /// <summary>
    /// The brand of the signed-in owner, what the plan gives and the custom subdomain.
    /// </summary>
    [HttpGet(Brand, Name = nameof(GetBrand))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OwnerBrandDto>> GetBrand(CancellationToken ct) => await _brands.GetAsync(ct);

    /// <summary>
    /// Sets the name and the accent colour of the brand.
    /// </summary>
    /// <param name="request">The name, the colour and the version that was read.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut(Brand, Name = nameof(SetBrand))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<OwnerBrandDto>> SetBrand([FromBody, Required] BrandRequestDto request,
        CancellationToken ct) => await _brands.SaveAsync(request, ct);

    /// <summary>
    /// Sets a file of the brand: <c>logo</c>, <c>logo-dark</c>, <c>logo-mail</c> (a PNG) or <c>icon</c>.
    /// </summary>
    /// <remarks>
    /// A PNG, JPEG, WebP or SVG image of at most 256 KB, whose type is found from its content. An SVG is stored without
    /// scripts and external references.
    /// </remarks>
    /// <param name="kind">Which file of the brand.</param>
    /// <param name="file">The image (multipart field <c>file</c>).</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut(Brand + "/{kind}", Name = nameof(SetBrandFile))]
    [RequestSizeLimit(MaxRequestBytes)]
    [EnforceContentLength(MaxRequestBytes, "Image upload")]
    [Consumes("multipart/form-data")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    public async Task<ActionResult<BrandFileDto>> SetBrandFile([FromRoute, Required] string kind,
        IFormFile? file, CancellationToken ct) =>
        await _brands.SetFileAsync(kind, await ReadImageAsync(file, OwnerBrands.MaxFileBytes, "image", ct), ct);

    /// <summary>
    /// Removes a file of the brand.
    /// </summary>
    /// <param name="kind">Which file of the brand.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpDelete(Brand + "/{kind}", Name = nameof(RemoveBrandFile))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> RemoveBrandFile([FromRoute, Required] string kind, CancellationToken ct)
    {
        await _brands.RemoveFileAsync(kind, ct);
        return NoContent();
    }

    /// <summary>
    /// Sets or changes the custom subdomain of the brand.
    /// </summary>
    /// <param name="request">The name.</param>
    /// <param name="ct">Cancellation token.</param>
    [HttpPut(Brand + "/subdomain", Name = nameof(SetSubdomain))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<ActionResult<OwnerBrandDto>> SetSubdomain([FromBody, Required] SubdomainRequestDto request,
        CancellationToken ct) => await _subdomains.SetAsync(request.Name, ct);

    /// <summary>
    /// Removes the custom subdomain of the brand: every address with it stops at once.
    /// </summary>
    [HttpDelete(Brand + "/subdomain", Name = nameof(RemoveSubdomain))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RemoveSubdomain(CancellationToken ct)
    {
        await _subdomains.RemoveAsync(ct);
        return NoContent();
    }

    /// <summary>
    /// A file of a brand. Public while the brand is shown; otherwise only its owner gets it.
    /// </summary>
    /// <param name="brandId">The id of the brand.</param>
    /// <param name="kind">Which file of the brand.</param>
    /// <param name="v">The version the URL names: when it is the current one the image may be kept without asking.</param>
    /// <param name="ct">Cancellation token.</param>
    [AllowAnonymous]
    [HttpGet(RoutesHelper.BrandsRadix + "/{brandId:guid}/{kind}", Name = nameof(GetBrandFile))]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetBrandFile([FromRoute] Guid brandId, [FromRoute, Required] string kind,
        [FromQuery] string? v = null, CancellationToken ct = default)
    {
        var found = await _brands.OpenFileAsync(brandId, kind, ct);

        // A file that only its owner gets is not kept: the brand may be shown or not at the next request
        return SandboxedImage(found.Path, found.MediaType, found.Info,
            HashedContentCachePolicy.CacheControlFor(found.Shown ? found.Version : null, v));
    }
}

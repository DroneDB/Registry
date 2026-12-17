using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Processing;
using Registry.Web.Utilities;

namespace Registry.Web.Controllers;

/// <summary>
/// The processing nodes (NodeODX) an organization added for its members to run photogrammetry on: the administrators of
/// the organization add, change and remove them, the members who write to it list and test them and read the options and
/// the status of the nodes they may use. A node's URL, token and ciphertext are never returned. Every route answers 403 while
/// the nodes users add are off for the caller or the organization (<c>AllowUserNodes</c>, <c>AllowedRoles</c>,
/// <c>AllowedOrgs</c>). The nodes the operator configured are on <c>/sys/processingNodes</c> (the ones with a token of their
/// own) and on <c>/users/processingNodeCredentials</c> (the ones each user gives a token for); a node of another organization
/// is copied here with the import routes.
/// </summary>
[Authorize]
[ApiController]
[Route(RoutesHelper.OrganizationPrefix + "/processingNodes")]
[Produces("application/json")]
public class OrganizationProcessingNodesController : ControllerBaseEx
{
    // A node is a title, a URL and a token: a few hundred bytes
    private const long MaxBodyBytes = 16 * 1024;

    private readonly OrganizationNodeManager _nodes;
    private readonly UserNodeInspector _inspector;
    private readonly OrganizationNodeImporter _importer;

    public OrganizationProcessingNodesController(OrganizationNodeManager nodes, UserNodeInspector inspector,
        OrganizationNodeImporter importer)
    {
        _nodes = nodes;
        _inspector = inspector;
        _importer = importer;
    }

    /// <summary>The nodes of the organization, oldest first.</summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <response code="403">The user does not write to the organization, or the nodes users add are off for the user or the organization.</response>
    /// <response code="404">There is no such organization.</response>
    [HttpGet(Name = nameof(OrganizationProcessingNodesController) + "." + nameof(List))]
    [ProducesResponseType(typeof(IReadOnlyList<OrganizationNodeDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<OrganizationNodeDto>>> List(
        [FromRoute, Required] string orgSlug, CancellationToken ct) =>
        Answer(await _nodes.ListAsync(orgSlug, ct));

    /// <summary>Adds a node to the organization (administrators of the organization).</summary>
    /// <remarks>
    /// The URL is checked, then probed once with the token: it must answer as a NodeODX node. A node that rejects the token or
    /// cannot be reached is stored, with that state.
    /// </remarks>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="request">The title, the URL and, optionally, the token and the preset.</param>
    /// <response code="400">A field is refused (<c>errors.title</c>, <c>errors.url</c>, <c>errors.token</c>, <c>errors.provider</c>), or the URL does not answer as a node.</response>
    /// <response code="403">The user does not administer the organization, or the nodes users add are off.</response>
    /// <response code="404">There is no such organization.</response>
    /// <response code="409">The organization has reached its limit, or has a node with this title (<c>errors.title</c>).</response>
    /// <response code="429">The host was probed a moment ago; <c>Retry-After</c> says when to try again.</response>
    [HttpPost(Name = nameof(OrganizationProcessingNodesController) + "." + nameof(Create))]
    [RequestSizeLimit(MaxBodyBytes)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OrganizationNodeDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<OrganizationNodeDto>> Create(
        [FromRoute, Required] string orgSlug,
        [FromBody] OrganizationNodeCreateDto? request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await _nodes.CreateAsync(orgSlug, request, ct));

    /// <summary>Changes a node (administrators of the organization).</summary>
    /// <remarks>
    /// A member left out of the body is kept. <c>token</c> left out keeps the stored token, <c>null</c> removes it. The URL is
    /// probed only when it or the token changes. Every change adds one to the version.
    /// </remarks>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="nodeId">The id of the node.</param>
    /// <param name="request">The version that was read, and what changes.</param>
    /// <response code="400">A field is refused, or the new URL does not answer as a node.</response>
    /// <response code="403">The user does not administer the organization, or the nodes users add are off.</response>
    /// <response code="404">There is no such node in the organization.</response>
    /// <response code="409">The version is not the stored one, or the title is taken.</response>
    /// <response code="429">The change probes and the host was probed a moment ago; <c>Retry-After</c> says when to try again.</response>
    [HttpPut("{nodeId}", Name = nameof(OrganizationProcessingNodesController) + "." + nameof(Update))]
    [RequestSizeLimit(MaxBodyBytes)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OrganizationNodeDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<OrganizationNodeDto>> Update(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string nodeId,
        [FromBody] OrganizationNodeUpdateDto? request, CancellationToken ct) =>
        Answer(await _nodes.UpdateAsync(orgSlug, nodeId, request, ct));

    /// <summary>Removes a node (administrators of the organization). The body, if any, is ignored.</summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="nodeId">The id of the node.</param>
    /// <response code="403">The user does not administer the organization, or the nodes users add are off.</response>
    /// <response code="404">There is no such node in the organization.</response>
    [HttpDelete("{nodeId}", Name = nameof(OrganizationProcessingNodesController) + "." + nameof(Delete))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string nodeId, CancellationToken ct)
    {
        await _nodes.DeleteAsync(orgSlug, nodeId, ct);
        return NoContent();
    }

    /// <summary>Tests a node of the organization (members who write to it) with one probe.</summary>
    /// <remarks>
    /// The probe uses the stored token, and its result is written to the node when the node answered as a node. Only the nodes
    /// the organization added are tested here.
    /// </remarks>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="nodeId">The id of the node.</param>
    /// <response code="400">The rules of the Hub refuse the URL the node has now (https, the host list).</response>
    /// <response code="403">The user does not write to the organization, or the nodes users add are off.</response>
    /// <response code="404">There is no such node in the organization.</response>
    /// <response code="429">The host was probed a moment ago; <c>Retry-After</c> says when to try again.</response>
    [HttpPost("{nodeId}/test", Name = nameof(OrganizationProcessingNodesController) + "." + nameof(Test))]
    [ProducesResponseType(typeof(NodeTestResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<NodeTestResultDto>> Test(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string nodeId, CancellationToken ct) =>
        await _inspector.TestAsync(orgSlug, nodeId, ct);

    /// <summary>The processing options of a node the user may use in the organization, read live from the node.</summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="nodeId">The id of a node the organization added, or of one the operator configured.</param>
    /// <response code="400">The rules of the Hub refuse the node's URL, or the node refused the request (the sentence says why).</response>
    /// <response code="403">The user does not write to the organization, or the nodes users add are off.</response>
    /// <response code="404">The id names no node the user can use in the organization.</response>
    [HttpGet("{nodeId}/options", Name = nameof(OrganizationProcessingNodesController) + "." + nameof(GetOptions))]
    [ProducesResponseType(typeof(IReadOnlyList<NodeOdxOptionDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<NodeOdxOptionDto>>> GetOptions(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string nodeId, CancellationToken ct) =>
        Answer(await _inspector.GetOptionsAsync(orgSlug, nodeId, ct));

    /// <summary>
    /// Whether a node the user may use in the organization is reachable, and its queue capacity. A node that cannot be reached
    /// is reported (<c>reachable</c> false, with the sentence that says why), not an error.
    /// </summary>
    /// <param name="orgSlug">The organization slug.</param>
    /// <param name="nodeId">The id of a node the organization added, or of one the operator configured.</param>
    /// <response code="400">The rules of the Hub refuse the node's URL.</response>
    /// <response code="403">The user does not write to the organization, or the nodes users add are off.</response>
    /// <response code="404">The id names no node the user can use in the organization.</response>
    [HttpGet("{nodeId}/status", Name = nameof(OrganizationProcessingNodesController) + "." + nameof(GetStatus))]
    [ProducesResponseType(typeof(ProcessingNodeStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProcessingNodeStatusDto>> GetStatus(
        [FromRoute, Required] string orgSlug,
        [FromRoute, Required] string nodeId, CancellationToken ct) =>
        await _inspector.GetStatusAsync(orgSlug, nodeId, ct);

    /// <summary>The nodes of other organizations the caller may copy into this one (administrators of it).</summary>
    /// <remarks>
    /// Those of the organizations the caller owns or holds the Admin permission in. An administrator of the instance sees
    /// only the ones they are an administrator of by membership. Never a URL or a token.
    /// </remarks>
    /// <param name="orgSlug">The organization slug.</param>
    /// <response code="403">The user does not administer the organization, or the nodes users add are off.</response>
    /// <response code="404">There is no such organization.</response>
    [HttpGet("importable", Name = nameof(OrganizationProcessingNodesController) + "." + nameof(ListImportable))]
    [ProducesResponseType(typeof(IReadOnlyList<ImportableOrganizationDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<ActionResult<IReadOnlyList<ImportableOrganizationDto>>> ListImportable(
        [FromRoute, Required] string orgSlug, CancellationToken ct) =>
        Answer(await _importer.ListAsync(orgSlug, ct));

    /// <summary>Copies a node of another organization into this one (administrators of both).</summary>
    /// <remarks>
    /// The copy is a new node with the URL, the token and the preset of the source, and the title the request gives. It is
    /// checked and probed like a node that is added, with the source's token, which is copied on the server and never
    /// returned. Afterwards the two nodes are independent.
    /// </remarks>
    /// <param name="orgSlug">The organization slug of the target.</param>
    /// <param name="request">The source organization, the source node and the title of the copy.</param>
    /// <response code="400">A field is refused (<c>errors.title</c>, <c>errors.url</c>, <c>errors.provider</c>), or the URL does not answer as a node.</response>
    /// <response code="403">The user does not administer the organization, or the nodes users add are off.</response>
    /// <response code="404">There is no such organization, or the source node is unknown, deleted, or in an organization the caller does not administer by membership.</response>
    /// <response code="409">The organization has reached its limit, or has a node with this title (<c>errors.title</c>).</response>
    /// <response code="429">The host was probed a moment ago; <c>Retry-After</c> says when to try again.</response>
    [HttpPost("import", Name = nameof(OrganizationProcessingNodesController) + "." + nameof(Import))]
    [RequestSizeLimit(MaxBodyBytes)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OrganizationNodeDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<OrganizationNodeDto>> Import(
        [FromRoute, Required] string orgSlug,
        [FromBody] OrganizationNodeImportDto? request, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await _importer.ImportAsync(orgSlug, request, ct));
}

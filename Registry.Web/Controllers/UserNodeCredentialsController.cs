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
/// The tokens the signed-in user stores for the shared-token processing nodes of the configuration (<c>RequiresUserToken</c>:
/// one URL for everybody, a token of each user's own). The routes act on the caller alone and take no user id: nobody else's
/// token can be listed, replaced, tested or removed here, whoever asks. A token is never returned. Every route answers 403
/// while the nodes users add are off for the caller (<c>AllowUserNodes</c>, <c>AllowedRoles</c>).
/// </summary>
[Authorize]
[ApiController]
[Route(RoutesHelper.UsersRadix + "/processingNodeCredentials")]
[Produces("application/json")]
public class UserNodeCredentialsController : ControllerBaseEx
{
    // A token is a few hundred bytes at most
    private const long MaxBodyBytes = 16 * 1024;

    private readonly UserNodeCredentialManager _credentials;

    public UserNodeCredentialsController(UserNodeCredentialManager credentials) => _credentials = credentials;

    /// <summary>The caller's token state for each shared-token node of the configuration.</summary>
    /// <remarks>One row for each node, in configured order, with whether the caller stored a token and what the node last said to it.</remarks>
    /// <response code="403">The nodes users add are off for the caller.</response>
    [HttpGet(Name = nameof(UserNodeCredentialsController) + "." + nameof(List))]
    [ProducesResponseType(typeof(IReadOnlyList<NodeCredentialDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<IReadOnlyList<NodeCredentialDto>>> List(CancellationToken ct) =>
        Answer(await _credentials.ListAsync(ct));

    /// <summary>Stores the caller's token for a shared-token node.</summary>
    /// <remarks>
    /// The node is asked with the token first. A URL that does not answer as a NodeODX node, or that redirects to another
    /// host, stores nothing; a node that rejects the token or cannot be reached stores the token with that state.
    /// </remarks>
    /// <param name="nodeId">The id of the node in the configuration.</param>
    /// <param name="request">The token.</param>
    /// <response code="400">The token is missing, the node takes no personal token, or the URL does not answer as a node.</response>
    /// <response code="403">The nodes users add are off for the caller.</response>
    /// <response code="404">The id names no configured node.</response>
    /// <response code="429">The host was probed a moment ago; <c>Retry-After</c> says when to try again.</response>
    [HttpPut("{nodeId}", Name = nameof(UserNodeCredentialsController) + "." + nameof(Save))]
    [RequestSizeLimit(MaxBodyBytes)]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(NodeCredentialDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<NodeCredentialDto>> Save([FromRoute, Required] string nodeId,
        [FromBody] NodeCredentialSaveDto? request, CancellationToken ct) =>
        Answer(await _credentials.SaveAsync(nodeId, request, ct));

    /// <summary>Removes the caller's token for a node. The answer is the same when there is none. The body, if any, is ignored.</summary>
    /// <param name="nodeId">The id of the node in the configuration.</param>
    /// <response code="403">The nodes users add are off for the caller.</response>
    /// <response code="404">The id names no configured node.</response>
    [HttpDelete("{nodeId}", Name = nameof(UserNodeCredentialsController) + "." + nameof(Delete))]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete([FromRoute, Required] string nodeId, CancellationToken ct)
    {
        await _credentials.DeleteAsync(nodeId, ct);
        return NoContent();
    }

    /// <summary>Tests the caller's stored token with one probe, and stores the answer.</summary>
    /// <remarks>A URL that does not answer as a node is told to the caller and changes nothing.</remarks>
    /// <param name="nodeId">The id of the node in the configuration.</param>
    /// <response code="403">The nodes users add are off for the caller.</response>
    /// <response code="404">The id names no configured node, or the caller stored no token for it.</response>
    /// <response code="429">The host was probed a moment ago; <c>Retry-After</c> says when to try again.</response>
    [HttpPost("{nodeId}/test", Name = nameof(UserNodeCredentialsController) + "." + nameof(Test))]
    [ProducesResponseType(typeof(NodeTestResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<NodeTestResultDto>> Test([FromRoute, Required] string nodeId, CancellationToken ct) =>
        await _credentials.TestAsync(nodeId, ct);
}

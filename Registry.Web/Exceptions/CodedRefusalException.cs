using System.Collections.Generic;
using Registry.Web.Utilities;

namespace Registry.Web.Exceptions;

/// <summary>
/// A refusal that a client tells apart from the others of the same status: <see cref="ApiErrorResponder"/> writes its
/// <see cref="Code"/> as the <c>code</c> member of the ProblemDetails body, with the other members given.
/// </summary>
public class CodedRefusalException : RegistryException
{
    /// <param name="statusCode">HTTP status of the response.</param>
    /// <param name="code">The name of the refusal, fixed: clients compare it.</param>
    /// <param name="message">Client-facing message.</param>
    /// <param name="members">What the body says besides, by member name.</param>
    public CodedRefusalException(int statusCode, string code, string message,
        IReadOnlyDictionary<string, object?>? members = null) : base(statusCode, message)
    {
        Code = code;
        ProblemMembers = new Dictionary<string, object?>(members ?? new Dictionary<string, object?>())
        {
            [ApiErrorResponder.CodeMember] = code
        };
    }

    /// <summary>The name of the refusal.</summary>
    public string Code { get; }
}

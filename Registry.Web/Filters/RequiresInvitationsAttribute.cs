using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;

namespace Registry.Web.Filters;

/// <summary>Refuses with 404 while invitations are off (declared with <see cref="RequiresInvitationsAttribute"/>).</summary>
public class RequiresInvitationsFilter : IResourceFilter
{
    private readonly AccountOptions _accounts;

    public RequiresInvitationsFilter(IOptions<AccountOptions> accounts)
    {
        _accounts = accounts.Value;
    }

    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if (!_accounts.EnableInvitations)
            throw new NotFoundException("Invitations are not enabled on this server");
    }

    public void OnResourceExecuted(ResourceExecutedContext context)
    {
        // Nothing to do after the action
    }
}

/// <summary>The endpoints of invitations and of the people of an owner: they are not there (404) while invitations are off.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequiresInvitationsAttribute : ServiceFilterAttribute
{
    public RequiresInvitationsAttribute() : base(typeof(RequiresInvitationsFilter))
    {
    }
}

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.ShareLinks;

/// <summary>Opens a share link for a visitor: checks it, verifies its password and starts the link session.</summary>
public sealed class ShareLinkOpener
{
    /// <summary>State of the answer of a link that is open.</summary>
    public const string Open = "open";

    /// <summary>State of the answer of a link that asks for its password.</summary>
    public const string PasswordRequired = "password-required";

    private readonly RegistryContext _context;
    private readonly IAuthManager _authManager;
    private readonly ShareLinkGuessLimits _limits;
    private readonly ShareLinkPasswords _passwords;
    private readonly IShareLinkSessions _sessions;
    private readonly TimeProvider _time;
    private readonly ILogger<ShareLinkOpener> _logger;

    public ShareLinkOpener(RegistryContext context, IAuthManager authManager, ShareLinkGuessLimits limits,
        ShareLinkPasswords passwords, IShareLinkSessions sessions, TimeProvider time, ILogger<ShareLinkOpener> logger)
    {
        _context = context;
        _authManager = authManager;
        _limits = limits;
        _passwords = passwords;
        _sessions = sessions;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Answers in the order of these checks, the first that applies: the request has no token; the link does not exist
    /// (or the owner of its organization is not active); it has ended; it has no password; the request has none; a limit
    /// of attempts is reached; the password is not correct. No password is asked for a link that cannot open, and the
    /// limits keep nobody from a link that has no password.
    /// </summary>
    /// <param name="context">The request of the visitor, whose address the attempts are counted for.</param>
    /// <param name="request">The token and, when the visitor was asked for it, the password.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Where the dataset is, or that the password is required.</returns>
    /// <exception cref="NotFoundException">The link does not work.</exception>
    /// <exception cref="GoneException">The link has ended.</exception>
    /// <exception cref="TooManyRequestsException">A limit of attempts is reached.</exception>
    /// <exception cref="InvalidFieldException">The request has no token, or the password is not correct.</exception>
    public async Task<ShareLinkOpenResultDto> OpenAsync(HttpContext context, ShareLinkOpenDto? request,
        CancellationToken ct = default)
    {
        if (request?.Token is not { } token)
            throw ShareLinkRules.Missing("token");

        var link = await FindAsync(token, ct);
        if (link == null || !await _authManager.IsOwnerActive(link.Dataset.Organization.OwnerId))
            throw new NotFoundException("This link does not work");

        if (ShareLinkState.IsEnded(link.ExpiresAtUtc, _time.GetUtcNow()))
        {
            LogRefusal(link, "ended");
            throw new GoneException("This link has ended");
        }

        if (link.PasswordHash != null)
        {
            if (string.IsNullOrEmpty(request.Password))
                return new ShareLinkOpenResultDto { State = PasswordRequired };

            VerifyPassword(context, link, request.Password);
        }

        _sessions.Start(link);

        return new ShareLinkOpenResultDto
        {
            State = Open,
            OrgSlug = link.Dataset.Organization.Slug,
            DsSlug = link.Dataset.Slug
        };
    }

    private async Task<DatasetShareLink?> FindAsync(string token, CancellationToken ct)
    {
        // A token of another length is no link, and MySQL would match one with spaces at its end
        if (token.Length != DatasetShareLink.TokenLength)
            return null;

        return await _context.DatasetShareLinks
            .AsNoTracking()
            .Include(l => l.Dataset)
            .ThenInclude(d => d.Organization)
            .FirstOrDefaultAsync(l => l.Token == token, ct);
    }

    private void VerifyPassword(HttpContext context, DatasetShareLink link, string password)
    {
        try
        {
            var guess = _limits.Begin(context, link.Id);
            if (_passwords.Matches(link.PasswordHash!, password))
            {
                guess.Correct();
                return;
            }

            guess.Incorrect();
        }
        catch (TooManyRequestsException)
        {
            LogRefusal(link, "limit");
            throw;
        }

        LogRefusal(link, "password");
        throw new InvalidFieldException("password", "The password is not correct");
    }

    private void LogRefusal(DatasetShareLink link, string reason) =>
        _logger.LogInformation("Refused to open share link {LinkId}: {Reason}", link.Id, reason);
}

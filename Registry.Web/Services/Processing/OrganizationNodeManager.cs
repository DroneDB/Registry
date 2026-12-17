using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.Objects;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Processing;

/// <summary>
/// The processing nodes of an organization: members who write to it list them, and its administrators add,
/// change and remove them. A node is a URL and an optional token that everyone in the organization can run photogrammetry
/// with; the token is stored encrypted, never returned and never logged. A URL is checked by the rules of the Hub before
/// anything is stored or dialed, and a new or changed URL or token is probed once (the node must answer as a NodeODX node;
/// a rejected token or an unreachable node is stored as the state of the row). Every change names the version it read and is
/// refused (409) when it is no longer the stored one, so two administrators never overwrite each other unseen.
/// </summary>
public sealed class OrganizationNodeManager
{
    private readonly UserNodeRouteGate _access;
    private readonly OrganizationNodeStore _store;
    private readonly OrganizationNodeRules _rules;
    private readonly OrganizationNodeProber _prober;
    private readonly INodeCredentialProtector _protector;
    private readonly IAuthManager _auth;
    private readonly ILogger<OrganizationNodeManager> _log;

    // One per process, not per request (the manager is scoped): the adds of one organization count and write one at a time
    private static readonly KeyedAsyncLock AddLocks = new();

    /// <summary>Initializes the manager.</summary>
    public OrganizationNodeManager(UserNodeRouteGate access, OrganizationNodeStore store, OrganizationNodeRules rules,
        OrganizationNodeProber prober, INodeCredentialProtector protector, IAuthManager auth,
        ILogger<OrganizationNodeManager> log)
    {
        _access = access;
        _store = store;
        _rules = rules;
        _prober = prober;
        _protector = protector;
        _auth = auth;
        _log = log;
    }

    /// <summary>The nodes of the organization, oldest first (members who write to it).</summary>
    public async Task<IReadOnlyList<OrganizationNodeDto>> ListAsync(string orgSlug, CancellationToken ct)
    {
        await _access.EnsureWriteMemberAsync(orgSlug, ct);
        return [.. (await _store.ListAsync(orgSlug, ct)).Select(Describe)];
    }

    /// <summary>
    /// Adds a node (administrators of the organization): the fields are checked, the limit and the title are checked, the
    /// URL is probed once with the token, and the row is stored with the state the probe found.
    /// </summary>
    /// <exception cref="InvalidFieldException">A field is refused, or the URL does not answer as a node (400).</exception>
    /// <exception cref="ConflictException">The organization has reached its limit, or has a node with this title (409).</exception>
    /// <exception cref="TooManyRequestsException">The host was probed less than the interval ago (429).</exception>
    public async Task<OrganizationNodeDto> CreateAsync(string orgSlug, OrganizationNodeCreateDto? request,
        CancellationToken ct)
    {
        // The organization's own slug: the limit is counted and held by it, whatever spelling of it the route had
        orgSlug = await _access.EnsureOrganizationAdminAsync(orgSlug, ct);
        if (request == null)
            throw new BadRequestException("The node is missing.");

        var errors = new FieldErrors();
        if (!string.IsNullOrEmpty(request.NodeId))
            errors.Add("nodeId", "The id of a node is made by the server.");
        var title = errors.Check(() => OrganizationNodeRules.Title(request.Title));
        var token = errors.Check(() => OrganizationNodeRules.Token(request.Token));
        var preset = errors.Check(() => _rules.Preset(request.Provider));
        // A preset whose address is locked gives its own, whatever the request sent
        var url = errors.Check(() => _rules.Url(OrganizationNodeRules.UrlSent(preset, request.Url)));
        errors.ThrowIfAny();

        return await AddAsync(orgSlug, new NewNode(title!, url!, token, preset?.Id), importedFrom: null, ct);
    }

    /// <summary>The fields of a node that is being added, after the rules of each (<see cref="OrganizationNodeRules"/>).</summary>
    /// <param name="Title">The title, trimmed.</param>
    /// <param name="Url">The URL, after the rules of the Hub.</param>
    /// <param name="Token">The token to store and to probe with; null for none.</param>
    /// <param name="Provider">The id of the preset the node is made from; null for a custom node.</param>
    public sealed record NewNode(string Title, NodeUrl Url, string? Token, string? Provider);

    /// <summary>Where a node that is being imported was copied from: the organization and the id of the node there (for the log).</summary>
    public sealed record ImportedFrom(string OrgSlug, string NodeId);

    /// <summary>
    /// Stores a new node of the organization, for the add of a node and the import of one: the limit and the title are
    /// checked, the URL is probed once with the token, and the row is stored with the state the probe found. The caller
    /// has checked who may add, and the fields.
    /// </summary>
    /// <param name="orgSlug">
    /// The organization the node is added to, by the slug it is stored with
    /// (<see cref="UserNodeRouteGate.EnsureOrganizationAdminAsync"/>): the adds of one organization are serialized by it.
    /// </param>
    /// <param name="node">The node.</param>
    /// <param name="importedFrom">The node it is copied from, when it is an import.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="InvalidFieldException">The URL does not answer as a node (400).</exception>
    /// <exception cref="ConflictException">The organization has reached its limit, or has a node with this title (409).</exception>
    /// <exception cref="TooManyRequestsException">The host was probed less than the interval ago (429).</exception>
    public async Task<OrganizationNodeDto> AddAsync(string orgSlug, NewNode node, ImportedFrom? importedFrom,
        CancellationToken ct)
    {
        // Refused before the probe, so an organization at its limit dials nothing
        await EnsureBelowLimitAsync(orgSlug, ct);

        var titleKey = OrganizationProcessingNode.TitleKeyOf(node.Title);
        if (await _store.TitleTakenAsync(orgSlug, titleKey, null, ct))
            throw DuplicateTitle();

        var probe = await _prober.ProbeAsync(orgSlug, null, node.Url, node.Token, ct);
        if (!probe.IsNodeState)
            throw new InvalidFieldException("url", probe.Sentence!);

        var user = await _auth.SafeGetCurrentUserName();

        // The probe takes up to the request timeout, and two adds (or imports) may both have passed the count above while
        // theirs ran: the count is taken again and the row written before the next add of the organization counts, so the
        // last place is given once
        using var lease = await AddLocks.AcquireAsync([orgSlug], ct);
        await EnsureBelowLimitAsync(orgSlug, ct);

        var now = DateTime.UtcNow;
        var row = new OrganizationProcessingNode
        {
            NodeId = OrganizationNodeStore.NewId(),
            OrgSlug = orgSlug,
            Title = node.Title,
            TitleKey = titleKey,
            Url = node.Url.Canonical,
            ProtectedToken = node.Token == null ? null : _protector.Protect(node.Token),
            Provider = node.Provider,
            CreatedBy = user,
            CreatedAtUtc = now,
            UpdatedBy = user,
            UpdatedAtUtc = now,
            Version = 1
        };
        Apply(row, probe, now);

        _store.Add(row);
        await SaveAsync(row);

        if (importedFrom == null)
            _log.LogInformation("Processing node added to organization {OrgSlug}: node {NodeId} at {DisplayHost} ({Outcome})",
                orgSlug, row.NodeId, node.Url.DisplayHost, probe.Outcome);
        else
            _log.LogInformation(
                "Processing node imported to organization {OrgSlug} from organization {SourceOrgSlug} node {SourceNodeId}: " +
                "node {NodeId} at {DisplayHost} ({Outcome})",
                orgSlug, importedFrom.OrgSlug, importedFrom.NodeId, row.NodeId, node.Url.DisplayHost, probe.Outcome);
        return Describe(row);
    }

    /// <summary>
    /// Changes a node (administrators of the organization). A member left out stays as it is; the token is kept unless the
    /// request sends one (a string replaces it, null removes it), and a request that changes the URL of a node with a token
    /// must send one: the stored token never goes to another address. The URL is probed only when it or the token changes: an
    /// edit that leaves them as they are neither probes nor changes the state. A node whose preset fixes its address keeps it:
    /// another URL is refused unless the same request makes the node custom. Every successful change adds one to the version.
    /// </summary>
    /// <exception cref="NotFoundException">The id names no node of the organization.</exception>
    /// <exception cref="ConflictException">The version is not the stored one, or the title is taken (409).</exception>
    /// <exception cref="InvalidFieldException">A field is refused, or the URL does not answer as a node (400).</exception>
    /// <exception cref="TooManyRequestsException">The change probes and the host was probed less than the interval ago (429).</exception>
    public async Task<OrganizationNodeDto> UpdateAsync(string orgSlug, string nodeId, OrganizationNodeUpdateDto? request,
        CancellationToken ct)
    {
        await _access.EnsureOrganizationAdminAsync(orgSlug, ct);
        var row = await _store.FindAsync(orgSlug, nodeId, ct, tracking: true)
                  ?? throw new NotFoundException(NodeSentences.NotConfigured(nodeId));
        if (request?.Version is not { } version)
            throw new InvalidFieldException("version", "Send the version of the node you read.");
        if (version != row.Version)
            throw StaleVersion();

        var errors = new FieldErrors();
        var title = request.Title == null ? null : errors.Check(() => OrganizationNodeRules.Title(request.Title));
        // A provider left out keeps the node's preset. A preset whose address is locked gives the node its own address: moving
        // a node to it is a change of address (and so probes) when the address it has differs, and another address sent for a
        // node already of it is refused unless the same update makes the node custom
        var stored = _rules.StoredPreset(row.Provider);
        var preset = request.Provider == null
            ? stored
            : errors.Check(() => _rules.Preset(request.Provider, row.Provider));
        var provider = request.Provider == null ? row.Provider : preset?.Id;
        var sentUrl = errors.Check(() => OrganizationNodeRules.UrlSentForUpdate(stored, preset, request.Url));
        var url = sentUrl == null ? null : errors.Check(() => _rules.UrlOfUpdate(sentUrl, row.Url));
        var token = TokenOf(request.Token, errors);
        errors.ThrowIfAny();

        var urlChanged = url != null && url.Canonical != row.Url;
        var tokenChanged = token.Change switch
        {
            TokenChange.Replace => true,
            TokenChange.Remove => row.ProtectedToken != null,
            _ => false
        };
        // The stored token is for the address it was entered for. An administrator who never knew it could otherwise read it
        // by moving the node to a server of their own, which the probe sends it to
        if (urlChanged && token.Change == TokenChange.Keep && row.ProtectedToken != null)
            throw new InvalidFieldException("token",
                "The address of the node changes: enter its token again, or remove the stored one.");

        var newTitleKey = title == null ? row.TitleKey : OrganizationProcessingNode.TitleKeyOf(title);
        if (newTitleKey != row.TitleKey && await _store.TitleTakenAsync(orgSlug, newTitleKey, row.NodeId, ct))
            throw DuplicateTitle();

        NodeProbeResult? probe = null;
        if (urlChanged || tokenChanged)
        {
            // The URL that is dialed passes every rule of the Hub, the one that was stored too
            var target = _rules.Url(url?.Canonical ?? row.Url);
            var probedToken = token.Change switch
            {
                TokenChange.Replace => token.Value,
                TokenChange.Remove => null,
                _ => row.ProtectedToken == null ? null : _protector.Unprotect(row.ProtectedToken)
            };
            probe = await _prober.ProbeAsync(orgSlug, row.NodeId, target, probedToken, ct);
            if (!probe.IsNodeState)
                throw new InvalidFieldException("url", probe.Sentence!);
        }

        var now = DateTime.UtcNow;
        row.Title = title ?? row.Title;
        row.TitleKey = newTitleKey;
        row.Provider = provider;
        if (urlChanged)
            row.Url = url!.Canonical;
        if (tokenChanged)
            row.ProtectedToken = token.Change == TokenChange.Replace ? _protector.Protect(token.Value!) : null;
        if (probe != null)
            Apply(row, probe, now);
        row.UpdatedBy = await _auth.SafeGetCurrentUserName();
        row.UpdatedAtUtc = now;
        row.Version = version + 1;

        await SaveAsync(row);

        _log.LogInformation(
            "Processing node of organization {OrgSlug} changed: node {NodeId} at {DisplayHost} to version {Version} ({Outcome})",
            orgSlug, row.NodeId, DisplayHostOf(row), row.Version, probe?.Outcome.ToString() ?? "not probed");
        return Describe(row);
    }

    /// <summary>Removes a node (administrators of the organization). The tasks that ran on it keep their record of it.</summary>
    /// <exception cref="NotFoundException">The id names no node of the organization.</exception>
    public async Task DeleteAsync(string orgSlug, string nodeId, CancellationToken ct)
    {
        await _access.EnsureOrganizationAdminAsync(orgSlug, ct);
        var row = await _store.FindAsync(orgSlug, nodeId, ct) ?? throw new NotFoundException(NodeSentences.NotConfigured(nodeId));

        if (!await _store.DeleteAsync(orgSlug, row.NodeId, ct))
            throw new NotFoundException(NodeSentences.NotConfigured(nodeId));

        _log.LogInformation("Processing node removed from organization {OrgSlug}: node {NodeId} at {DisplayHost}",
            orgSlug, row.NodeId, DisplayHostOf(row));
    }

    #region Rules

    private async Task EnsureBelowLimitAsync(string orgSlug, CancellationToken ct)
    {
        if (await _store.CountAsync(orgSlug, ct) >= _rules.MaxNodes)
            throw new ConflictException($"This organization has reached the limit of {_rules.MaxNodes} processing nodes.");
    }

    private static ConflictException DuplicateTitle() => new("A node with this name already exists in this organization.")
    {
        FieldErrors = new Dictionary<string, string[]> { ["title"] = ["A node with this name already exists in this organization."] }
    };

    private static ConflictException StaleVersion() =>
        new("The node was changed since it was loaded; load it again and repeat the change");

    private enum TokenChange { Keep, Replace, Remove }

    private readonly record struct TokenEdit(TokenChange Change, string? Value);

    // What the token member of an update says: absent keeps the token, null removes it, a string replaces it
    private static TokenEdit TokenOf(JsonElement token, FieldErrors errors)
    {
        switch (token.ValueKind)
        {
            case JsonValueKind.Undefined:
                return new TokenEdit(TokenChange.Keep, null);
            case JsonValueKind.Null:
                return new TokenEdit(TokenChange.Remove, null);
            case JsonValueKind.String:
                var value = errors.Check(() => OrganizationNodeRules.Token(token.GetString()));
                if (value == null && !errors.Has("token"))
                    errors.Add("token", "Leave the token out to keep it, or send null to remove it.");
                return new TokenEdit(TokenChange.Replace, value);
            default:
                errors.Add("token", "The token is text.");
                return new TokenEdit(TokenChange.Keep, null);
        }
    }

    #endregion

    #region Storage

    // The state a probe found goes with the row it was made for
    private static void Apply(OrganizationProcessingNode row, NodeProbeResult probe, DateTime now)
    {
        row.VerifiedAtUtc = probe.IsVerified ? now : null;
        row.VerifyError = probe.IsVerified ? null : probe.Sentence;
    }

    private async Task SaveAsync(OrganizationProcessingNode row)
    {
        switch (await _store.SaveAsync(row))
        {
            case NodeSave.Stale:
                throw StaleVersion();
            case NodeSave.TitleTaken:
                throw DuplicateTitle();
        }
    }

    // The stored URL is canonical and was accepted when it was saved: it parses
    private static NodeUrl? UrlOf(OrganizationProcessingNode row) => NodeUrl.TryParse(row.Url, out var url) ? url : null;

    private static string? DisplayHostOf(OrganizationProcessingNode row) => UrlOf(row)?.DisplayHost;

    private static OrganizationNodeDto Describe(OrganizationProcessingNode row)
    {
        var url = UrlOf(row);
        return new OrganizationNodeDto(row.NodeId, row.Title, row.Provider, url?.DisplayHost, row.VerifiedAtUtc != null,
            row.VerifyError, row.UpdatedBy, DateTime.SpecifyKind(row.UpdatedAtUtc, DateTimeKind.Utc), row.Version,
            NodeSources.Org, row.ProtectedToken != null, url is { IsHttps: false });
    }

    #endregion

    /// <summary>The refusals of the fields of one request, collected so a client shows them all at once.</summary>
    private sealed class FieldErrors
    {
        private readonly Dictionary<string, string[]> _errors = new();

        public bool Has(string field) => _errors.ContainsKey(field);

        public void Add(string field, string message) => _errors[field] = [message];

        // The value of a rule, or default (and the refusal kept) when the rule refuses it
        public T? Check<T>(Func<T> rule)
        {
            try
            {
                return rule();
            }
            catch (InvalidFieldException ex)
            {
                _errors[ex.Field] = ex.FieldErrors![ex.Field];
                return default;
            }
        }

        public void ThrowIfAny()
        {
            if (_errors.Count == 0)
                return;

            throw new BadRequestException(_errors.Values.First()[0], noRetry: true) { FieldErrors = _errors };
        }
    }
}

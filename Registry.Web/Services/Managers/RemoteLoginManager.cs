using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Registry.Common;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Managers;

/// <summary>
/// External login via remote Registry HTTP API.
/// </summary>
public class RemoteLoginManager : ILoginManager
{
    private const string UnavailableMessage = "Sign-in is not available at the moment. Try again in a few minutes.";
    private const int UnavailableRetryAfterSeconds = 60;

    private readonly ILogger<ILoginManager> _logger;
    private readonly IdentityProviderOptions _settings;
    private readonly IHttpClientFactory _httpClientFactory;

    public RemoteLoginManager(ILogger<RemoteLoginManager> logger,
        IOptions<IdentityProviderOptions> settings,
        IHttpClientFactory httpClientFactory)
    {
        _logger = logger;
        _settings = settings.Value;
        _httpClientFactory = httpClientFactory;
    }

    public AuthProviderCapabilities Capabilities => AuthProviderCapabilities.External;

    public Task<LoginResultDto> CheckAccess(string token) =>
        SendAsync([new KeyValuePair<string, string>("token", token)], typedName: null);

    // A service that sends plans answers for an account without one too, when told so: the Registry decides
    private IEnumerable<KeyValuePair<string, string>> WithPlanRequest(IEnumerable<KeyValuePair<string, string>> form) =>
        _settings.ExternalAuthSendsPlans ? form.Append(new KeyValuePair<string, string>("acceptNoPlan", "1")) : form;

    public Task<LoginResultDto> CheckAccess(string userName, string password)
    {
        List<KeyValuePair<string, string>> form =
        [
            new("username", userName),
            new("password", password)
        ];

        // Only a service that is told so matches the name against the e-mail addresses
        if (_settings.ExternalAuthAcceptsEmail)
            form.Add(new KeyValuePair<string, string>("acceptEmail", "1"));

        return SendAsync(form, userName);
    }

    /// <summary>Sends the credentials to the service and reads its answer.</summary>
    /// <param name="form">The fields of the request.</param>
    /// <param name="typedName">The name of a password sign-in; null for a token.</param>
    private async Task<LoginResultDto> SendAsync(IEnumerable<KeyValuePair<string, string>> form, string? typedName)
    {
        var client = _httpClientFactory.CreateClient();
        client.DefaultRequestHeaders.Add("Accept", "application/json");

        var refused = new LoginResultDto { Success = false, UserName = typedName };
        Dictionary<string, object>? obj;
        var askedAt = Stopwatch.GetTimestamp();

        try
        {
            using var res = await client.PostAsync(_settings.ExternalAuthUrl, new FormUrlEncodedContent(WithPlanRequest(form)));

            if (res.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
                throw new NoActivePlanException();

            if ((int)res.StatusCode >= StatusCodes.Status500InternalServerError)
                throw Unavailable((int)res.StatusCode);

            var body = await res.Content.ReadAsStringAsync();

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogInformation("Error while calling external auth service on url {Url}, result code: {ResultCode}, content {Result}",
                    _settings.ExternalAuthUrl, res.StatusCode, body);
                return refused;
            }

            try
            {
                using var document = JsonDocument.Parse(body);
                obj = PlainValue.ObjectFrom(document.RootElement);
            }
            catch (JsonException ex)
            {
                throw Unavailable((int)res.StatusCode, ex);
            }
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable((int?)ex.StatusCode, ex);
        }
        // The timeout of the client: nothing else cancels the request
        catch (TaskCanceledException ex)
        {
            throw Unavailable(null, ex);
        }

        var userName = obj?.SafeGetValue("username") as string;
        if (string.IsNullOrWhiteSpace(userName))
            userName = null;

        // It describes this sign-in and not the user: it does not become part of the metadata
        object? matchedBy = null;
        obj?.Remove("matchedBy", out matchedBy);
        var byEmail = matchedBy is "email";

        if (byEmail && userName == null)
        {
            _logger.LogWarning("Sign-in refused: the external auth service on url {Url} matched an e-mail address but named no user",
                _settings.ExternalAuthUrl);
            return refused;
        }

        // The answer holds personal data (the e-mail address): only the user name goes to the log
        if (typedName == null)
            _logger.LogInformation("CheckAccess (token): user {User} accepted", userName);
        else if (byEmail)
            _logger.LogInformation("CheckAccess for user {User}: accepted, matched by e-mail", userName);
        else
            _logger.LogInformation("CheckAccess for user {User}: accepted", typedName);

        return new LoginResultDto
        {
            Success = true,
            UserName = userName ?? typedName,
            MatchedByEmail = byEmail,
            Metadata = obj,
            AskedAt = askedAt
        };
    }

    // The service cannot answer: it says nothing about the credentials, so the sign-in is not refused
    private TransientException Unavailable(int? statusCode, Exception? cause = null)
    {
        _logger.LogError(cause, "External auth service on url {Url} is not available, result code: {ResultCode}",
            _settings.ExternalAuthUrl, statusCode);
        return new TransientException(UnavailableMessage, cause, UnavailableRetryAfterSeconds);
    }
}

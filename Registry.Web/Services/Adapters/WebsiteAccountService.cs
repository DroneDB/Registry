using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// <see cref="IAccountService"/> at <c>AppSettings:ExternalAccountUrl</c>: a form post with the shared secret. Neither the
/// secret nor the password is logged.
/// </summary>
public sealed class WebsiteAccountService : IAccountService
{
    /// <summary>The longest wait for an answer.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private const string UnavailableMessage = "Joining is not available at the moment. Try again in a few minutes.";
    private const int UnavailableRetryAfterSeconds = 60;

    private readonly IdentityProviderOptions _settings;
    private readonly HttpClient _client;
    private readonly ILogger<WebsiteAccountService> _logger;

    public WebsiteAccountService(IOptions<IdentityProviderOptions> settings, HttpClient client,
        ILogger<WebsiteAccountService> logger)
    {
        _settings = settings.Value;
        _client = client;
        _logger = logger;
    }

    public async Task<AccountCreation> CreateAsync(string email, string userName, string password)
    {
        // The options validation requires both with invitations and an external sign-in service
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["secret"] = _settings.ExternalAccountSecret!,
            ["email"] = email,
            ["username"] = userName,
            ["password"] = password
        });

        HttpStatusCode status;
        string body;
        try
        {
            using var response = await _client.PostAsync(_settings.ExternalAccountUrl, form);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync();
        }
        catch (HttpRequestException ex)
        {
            throw Unavailable(null, ex);
        }
        // The timeout of the client: nothing else cancels the request
        catch (TaskCanceledException ex)
        {
            throw Unavailable(null, ex);
        }

        switch (status)
        {
            case HttpStatusCode.Created:
                return AccountCreation.Created;
            case HttpStatusCode.Conflict when Member(body, "code") == "emailExists":
                return AccountCreation.EmailExists;
            case HttpStatusCode.Conflict when Member(body, "code") == "usernameExists":
                return AccountCreation.UserNameExists;
            case HttpStatusCode.BadRequest when Member(body, "field") == "email":
                return AccountCreation.EmailRefused;
            case HttpStatusCode.BadRequest when Member(body, "field") == "username":
                return AccountCreation.UserNameExists;
            case HttpStatusCode.BadRequest when Member(body, "field") == "password":
                return AccountCreation.PasswordRefused;
            default:
                // A 401 (a wrong secret) included: it says nothing about the person, who can try again when it is set
                throw Unavailable((int)status);
        }
    }

    // A text member of the answer, or null
    private static string? Member(string body, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private TransientException Unavailable(int? statusCode, Exception? cause = null)
    {
        _logger.LogError(cause, "The account service on url {Url} is not available, result code: {ResultCode}",
            _settings.ExternalAccountUrl, statusCode);
        return new TransientException(UnavailableMessage, cause, UnavailableRetryAfterSeconds);
    }
}

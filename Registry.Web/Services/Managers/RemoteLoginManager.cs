using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Registry.Common;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Ports;

namespace Registry.Web.Services.Managers;

/// <summary>
/// External login via remote Registry HTTP API.
/// </summary>
public class RemoteLoginManager : ILoginManager
{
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

    public async Task<LoginResultDto> CheckAccess(string token)
    {

        var client = _httpClientFactory.CreateClient();

        try
        {
            var content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("token", token)
            ]);

            var res = await client.PostAsync(_settings.ExternalAuthUrl, content);

            if (!res.IsSuccessStatusCode)
                return new LoginResultDto
                {
                    Success = false
                };

            var result = await res.Content.ReadAsStringAsync();

            var obj = PlainValue.ObjectFrom(JsonDocument.Parse(result).RootElement);

            var userName = obj?.SafeGetValue("username") as string;

            // The answer holds personal data (the e-mail address): only the user name goes to the log
            _logger.LogInformation("CheckAccess (token): user {User} accepted", userName);

            return new LoginResultDto
            {
                Success = true,
                UserName = userName,
                Metadata = obj
            };
        }
        catch (WebException ex)
        {
            _logger.LogError(ex, "Exception in calling CheckAccess (token)");
            return new LoginResultDto
            {
                Success = false,
            };
        }
    }

    public async Task<LoginResultDto> CheckAccess(string userName, string password)
    {

        var client = _httpClientFactory.CreateClient();

        try
        {
            var content = new FormUrlEncodedContent([
                new KeyValuePair<string, string>("username", userName),
                new KeyValuePair<string, string>("password", password)
            ]);

            client.DefaultRequestHeaders.Add("Accept", "application/json");

            var res = await client.PostAsync(_settings.ExternalAuthUrl, content);

            if (!res.IsSuccessStatusCode)
            {
                var c = await res.Content.ReadAsStringAsync();
                _logger.LogInformation("Error while calling external auth service on url {Url}, result code: {ResultCode}, content {Result}",
                    _settings.ExternalAuthUrl, res.StatusCode, c);

                return new LoginResultDto
                {
                    UserName = userName,
                    Success = false
                };
            }

            var result = await res.Content.ReadAsStringAsync();
            _logger.LogInformation("CheckAccess for user {User}: accepted", userName);

            var obj = PlainValue.ObjectFrom(JsonDocument.Parse(result).RootElement);

            return new LoginResultDto
            {
                Success = true,
                UserName = obj?.SafeGetValue("username") as string ?? userName,
                Metadata = obj
            };
        }
        catch (WebException ex)
        {
            _logger.LogError(ex, "Exception in calling CheckAccess for user {User}", userName);
            return new LoginResultDto
            {
                Success = false,
                UserName = userName
            };
        }
    }

}
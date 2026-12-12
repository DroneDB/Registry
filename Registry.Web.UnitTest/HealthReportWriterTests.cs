using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using NUnit.Framework;
using Registry.Web.HealthChecks;
using Registry.Web.Identity.Models;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The full health report never carries a credential: the user manager check does not put the password of its
/// throwaway user in its data, and the writer of <c>/health</c> redacts the value of any data key that names a
/// credential, whatever check wrote it.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~HealthReportWriterTests"
/// </summary>
[TestFixture]
public sealed class HealthReportWriterTests
{
    [Test]
    public async Task TheUserManagerCheck_ReportsNoPassword()
    {
        using var factory = new RegistryWebFactory();
        using var scope = factory.Services.CreateScope();
        var check = new UserManagerHealthCheck(scope.ServiceProvider.GetRequiredService<UserManager<User>>(),
            scope.ServiceProvider.GetRequiredService<ILoginManager>());

        var result = await check.CheckHealthAsync(new HealthCheckContext());

        result.Status.ShouldBe(HealthStatus.Healthy, result.Description);
        result.Data.Keys.ShouldNotContain(key => key.Contains("password", StringComparison.OrdinalIgnoreCase));
        result.Data.Keys.ShouldContain("TestUserName");
    }

    [Test]
    public async Task TheReport_RedactsEveryCredential_AndKeepsTheOtherData()
    {
        var data = new Dictionary<string, object>
        {
            ["TestPassword"] = "pw-value-1",
            ["SmtpPassword"] = "pw-value-2",
            ["ClientSecret"] = "secret-value",
            ["AccessToken"] = "token-value",
            ["ApiKey"] = "api-key-value",
            ["TestUserName"] = "test-user",
            ["TestKey"] = "cache-key"
        };
        var report = new HealthReport(new Dictionary<string, HealthReportEntry>
        {
            ["Some check"] = new(HealthStatus.Healthy, "fine", TimeSpan.FromMilliseconds(3), null, data)
        }, TimeSpan.FromMilliseconds(3));

        var body = await WriteAsync(report);

        foreach (var secret in new[] { "pw-value-1", "pw-value-2", "secret-value", "token-value", "api-key-value" })
            body.ShouldNotContain(secret);
        body.ShouldContain(HealthReportWriter.Redacted);
        body.ShouldContain("test-user");
        body.ShouldContain("cache-key");
    }

    [TestCase("TestPassword", true)]
    [TestCase("ldap_secret", true)]
    [TestCase("MonitorToken", true)]
    [TestCase("TestUserName", false)]
    [TestCase("TestKey", false)]
    [TestCase("StorageFreeSpace", false)]
    public void ACredential_IsToldByItsKey(string key, bool credential) =>
        HealthReportWriter.IsCredential(key).ShouldBe(credential);

    private static async Task<string> WriteAsync(HealthReport report)
    {
        var context = new DefaultHttpContext();
        await using var body = new MemoryStream();
        context.Response.Body = body;

        await HealthReportWriter.WriteAsync(context, report);

        return Encoding.UTF8.GetString(body.ToArray());
    }
}

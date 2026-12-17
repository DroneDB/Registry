using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// A graceful stop of the server while a browser follows the tasks of a dataset (<c>GET /orgs/{o}/ds/{d}/tasks/events</c>,
/// a server-sent event stream that lasts as long as the page is open): the stream ends as soon as the application starts
/// stopping, the stop takes a moment instead of the whole shutdown timeout of the host, and it logs no error. Before,
/// the web server waited for the stream until the timeout (30 s), and then the Hangfire servers, stopped with the
/// cancelled token, failed the stop ("One or more hosted services failed to stop", logged as a fatal error).
/// The host is the real one on Kestrel (the test server does not wait for the responses in flight when it stops), as a
/// Default instance, so its three Hangfire servers are stopped too.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~GracefulStopHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class GracefulStopHttpTests
{
    private const string Owner = "gracefulstopowner";
    private const string Org = "gracefulstop-org";
    private const string Ds = "gracefulstop-ds";

    // Far below the shutdown timeout of the host (30 s): what the stop takes when nothing holds it
    private static readonly TimeSpan PromptStop = TimeSpan.FromSeconds(5);

    [Test]
    public async Task AStopWithATaskEventStreamOpen_EndsTheStream_AndEndsPromptlyWithoutAnError()
    {
        var logs = new LogCapture();
        using var factory = new RegistryWebFactory(
            new Dictionary<string, string>
            {
                // Real Hangfire servers (Startup registers them only for the Default instance type)
                ["InstanceType"] = nameof(InstanceType.Default),
                // The only per-minute recurring job: keep it from firing while the servers run
                ["AppSettings:RecoverIndexedJobPublicationsCron"] = "disabled"
            },
            services => services.AddSingleton<ILogEventSink>(logs));
        // A dataset without visibility metadata is private (native ddb throws on a missing key)
        factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Throws(new DdbException("Key not found"));
        // The datasets are empty: the upgrade rescan a Default instance runs at its start has nothing to do
        factory.DdbWrapper.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>())).Returns([]);
        factory.UseKestrel(0);
        factory.StartServer();
        using var client = factory.CreateClient();

        var owner = await factory.CreateUserAsync(Owner);
        using (var scope = factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            Seed.Dataset(context, Seed.Organization(context, Org, ownerId: owner.Id), Ds);
            await context.SaveChangesAsync();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/orgs/{Org}/ds/{Ds}/tasks/events").AsUser(Owner);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var body = await response.Content.ReadAsStreamAsync();
        // The stream is open: its first field came
        (await ReadSomeAsync(body).WaitAsync(PromptStop)).ShouldStartWith("retry: ");

        var host = factory.Services.GetRequiredService<IHost>();
        var watch = Stopwatch.StartNew();
        await Should.NotThrowAsync(() => host.StopAsync());
        watch.Stop();

        watch.Elapsed.ShouldBeLessThan(PromptStop, "the open event stream must not hold the stop");
        // The response ended: the client reads the end of the stream (and reconnects, to the next instance)
        (await ReadSomeAsync(body).WaitAsync(PromptStop)).ShouldBeEmpty();
        logs.AtLeast(LogLevel.Error).ShouldBeEmpty();
        logs.Records.ShouldNotContain(r => r.Message.Contains("failed to stop", StringComparison.OrdinalIgnoreCase));
    }

    // What the next read returns: empty at the end of the stream
    private static async Task<string> ReadSomeAsync(Stream body)
    {
        var buffer = new byte[4096];
        var read = await body.ReadAsync(buffer);
        return Encoding.UTF8.GetString(buffer, 0, read);
    }
}

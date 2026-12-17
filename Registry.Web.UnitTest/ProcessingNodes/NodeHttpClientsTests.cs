using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Utilities;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The two HTTP clients of the nodes as the host builds them (<c>AddProcessingPlatform</c> and the client factory): the
/// client of the nodes users add never goes through a proxy, and nothing logged during their requests has the token that
/// travels in the URL, at any level: the client factory writes no line of its own for them (its categories are
/// <c>System.Net.Http.HttpClient.{name}.*</c>).
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeHttpClientsTests"
/// </summary>
[TestFixture]
public class NodeHttpClientsTests
{
    private const string Token = "log-Tok/en+9f1c==";
    private const string Info = """{"version":"2.4.0","taskQueueCount":0,"engine":"odx"}""";

    // The nodes users add may be on this machine here: the node of the test listens on the loopback address
    private static ServiceProvider BuildProvider(RecordingLoggerProvider logs) =>
        new ServiceCollection()
            .AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(logs))
            .AddSingleton(Microsoft.Extensions.Options.Options.Create(new ProcessingPlatformSettings { AllowPrivateNetworkNodes = true }))
            .AddSingleton(TestHeadroom.Default)
            .AddProcessingPlatform()
            .BuildServiceProvider();

    [Test]
    public void TheHandlerOfTheNodesUsersAdd_HasNoProxy_AndThePlainOneKeepsTheProxyOfTheProcess()
    {
        using var provider = BuildProvider(new RecordingLoggerProvider());
        var handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        UsesProxy(handlers.CreateHandler(NodeOdxClient.GuardedHttpClientName)).ShouldBeFalse();
        UsesProxy(handlers.CreateHandler(NodeOdxClient.PlainHttpClientName)).ShouldBeTrue();
    }

    [Test]
    public void TheHandlerOfTheNodesUsersAdd_KeepsNoCookies()
    {
        // It is shared by the nodes of every user, and a download may be redirected to a node's object storage, which must
        // receive nothing a node set
        using var provider = BuildProvider(new RecordingLoggerProvider());
        var handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>();

        PrimaryOf(handlers.CreateHandler(NodeOdxClient.GuardedHttpClientName)).ShouldBeOfType<SocketsHttpHandler>()
            .UseCookies.ShouldBeFalse();
    }

    [Test]
    public async Task TheClientFactory_LogsNoRequestOfEitherClient_AndNothingLoggedHasTheToken()
    {
        var logs = new RecordingLoggerProvider();
        using var provider = BuildProvider(logs);
        using var node = LoopbackNode.Start(target => LoopbackNode.Ok(target.StartsWith("/options", StringComparison.Ordinal) ? "[]" : Info));
        var client = provider.GetRequiredService<INodeOdxClient>();
        var guarded = new NodeOdxEndpoint("user", node.Url, Token, null, Guarded: true);
        var plain = new NodeOdxEndpoint("config", node.Url, Token, null);

        foreach (var endpoint in new[] { guarded, plain })
        {
            (await client.ProbeInfoAsync(endpoint, CancellationToken.None)).StatusCode.ShouldBe(200);
            await client.GetOptionsAsync(endpoint, CancellationToken.None);
        }

        // The node had the token: the requests carried it
        node.Targets.Count.ShouldBe(4);
        node.Targets.ShouldAllBe(target => target.Contains("token=" + Uri.EscapeDataString(Token)));

        // The client factory writes no line for a request of a node: its lines have the URL, with the token in its query as
        // soon as the runtime's redaction of the query is turned off (DOTNET_SYSTEM_NET_HTTP_DISABLEURIREDACTION)
        logs.Entries.Where(e => e.Category.StartsWith("System.Net.Http.HttpClient.nodeodx", StringComparison.Ordinal))
            .ShouldBeEmpty();
        // And no line of anything else has it either
        foreach (var (category, text) in logs.Entries)
        {
            text.ShouldNotContain(Token, Case.Insensitive, category);
            text.ShouldNotContain(Uri.EscapeDataString(Token), Case.Insensitive, category);
            text.ShouldNotContain("token=", Case.Insensitive, category);
        }
    }

    // Whether the handler that opens the connections, under the handlers the client factory adds, uses a proxy
    private static bool UsesProxy(HttpMessageHandler handler) =>
        PrimaryOf(handler) switch
        {
            SocketsHttpHandler sockets => sockets.UseProxy,
            HttpClientHandler client => client.UseProxy,
            var other => throw new InvalidOperationException($"Unexpected primary handler {other.GetType()}")
        };

    // The handler that opens the connections, under the handlers the client factory adds
    private static HttpMessageHandler PrimaryOf(HttpMessageHandler handler)
    {
        while (handler is DelegatingHandler delegating)
            handler = delegating.InnerHandler!;
        return handler;
    }

    /// <summary>What the loggers wrote: the category, the message and every value of the entry.</summary>
    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Text)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(categoryName, Entries);

        public void Dispose()
        {
        }

        private sealed class Logger(string category, ConcurrentQueue<(string, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                entries.Enqueue((category, "scope " + Describe(state)));
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                entries.Enqueue((category, formatter(state, exception) + " " + Describe(state) + " " + exception));

            private static string Describe<TState>(TState state) =>
                state is IEnumerable<KeyValuePair<string, object?>> values
                    ? string.Join(" ", values.Select(v => $"{v.Key}={v.Value}"))
                    : state?.ToString() ?? "";
        }
    }
}

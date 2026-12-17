using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Test.Support;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// A handler that answers every request of a client with what a function says, and keeps the requests it saw (as the URL
/// they were sent to), so a test can tell which hosts were asked.
/// </summary>
internal sealed class StubNodeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    public List<string> Urls { get; } = [];

    public List<HttpMethod> Methods { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Urls.Add(request.RequestUri!.ToString());
        Methods.Add(request.Method);
        return Task.FromResult(responder(request));
    }

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body) };

    public static HttpResponseMessage Redirect(string location, HttpStatusCode status = HttpStatusCode.Found)
    {
        // The raw value, as a node sends it: the Location property would parse "/path" as a file URI on Linux
        var response = new HttpResponseMessage(status);
        response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }
}

/// <summary>A handler that fails every request with a given exception, as the connection of a real request would.</summary>
internal sealed class FailingNodeHandler(Func<Exception> failure) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        Task.FromException<HttpResponseMessage>(failure());
}

/// <summary>An <see cref="IHttpClientFactory"/> that hands out one handler for every name, and remembers the names asked for.</summary>
internal sealed class StubNodeHttpFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public List<string> Names { get; } = [];

    public HttpClient CreateClient(string name)
    {
        Names.Add(name);
        return new HttpClient(handler, disposeHandler: false);
    }
}

internal static class NodeClients
{
    public static NodeOdxClient Over(HttpMessageHandler handler, ProcessingPlatformSettings? settings = null,
        ILogger<NodeOdxClient>? log = null, VolumeHeadroom? headroom = null, TimeProvider? time = null) =>
        Over(new StubNodeHttpFactory(handler), settings, log, headroom, time);

    public static NodeOdxClient Over(IHttpClientFactory factory, ProcessingPlatformSettings? settings = null,
        ILogger<NodeOdxClient>? log = null, VolumeHeadroom? headroom = null, TimeProvider? time = null) =>
        new(factory, Microsoft.Extensions.Options.Options.Create(settings ?? new ProcessingPlatformSettings()),
            headroom ?? TestHeadroom.Default, log ?? NullLogger<NodeOdxClient>.Instance, time);

    public static NodeOdxEndpoint Guarded(string url = "https://node.example", string? token = "tok-123456") =>
        new("probe", url, token, null, Guarded: true);
}

/// <summary>
/// A node on the loopback address, behind a real socket: it answers each request with the raw HTTP response a function makes
/// of its target, and keeps the request targets it saw.
/// </summary>
internal sealed class LoopbackNode : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<string, string> _respond;

    private LoopbackNode(Func<string, string> respond)
    {
        _respond = respond;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    public ConcurrentQueue<string> Targets { get; } = new();

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string Url => $"http://127.0.0.1:{Port}";

    public static LoopbackNode Start(Func<string, string> respond) => new(respond);

    /// <summary>A 200 answer with a JSON body.</summary>
    public static string Ok(string body) =>
        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
        $"Connection: close\r\n\r\n{body}";

    /// <summary>A redirect to <paramref name="location"/>, with no body.</summary>
    public static string Redirect(string location) =>
        $"HTTP/1.1 301 Moved Permanently\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient connection;
            try
            {
                connection = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => AnswerAsync(connection));
        }
    }

    private async Task AnswerAsync(TcpClient connection)
    {
        using (connection)
        {
            var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var target = (await reader.ReadLineAsync())?.Split(' ')[1] ?? "";
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
            {
            }

            Targets.Enqueue(target);
            await stream.WriteAsync(Encoding.UTF8.GetBytes(_respond(target)));
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _stop.Dispose();
    }
}

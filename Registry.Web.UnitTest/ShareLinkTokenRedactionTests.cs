using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;
using Registry.Web.Utilities;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>The token in the address of the page of a share link or of an invitation is not written to the log.</summary>
[TestFixture]
public class ShareLinkTokenRedactionTests
{
    private const string Token = "Ab3dEf6hIj9kLm2nOp5qRs8tUv1wXy4z";

    private sealed class Records : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [TestCase("/s/" + Token, "/s/***")]
    [TestCase("/s/" + Token + "/view/a%2Fb.tif/map", "/s/***/view/a%2Fb.tif/map")]
    [TestCase("http://hub.example/S/" + Token + "?select=a", "http://hub.example/S/***?select=a")]
    [TestCase("/orgs/s/ds/survey/list", "/orgs/s/ds/survey/list")]
    [TestCase("/r/acme/survey/view/s/photo.jpg", "/r/acme/survey/view/s/photo.jpg")]
    [TestCase("/invite/" + Token, "/invite/***")]
    [TestCase("https://hub.example/Invite/" + Token, "https://hub.example/Invite/***")]
    public void EveryPathProperty_LosesTheToken(string path, string expected)
    {
        var records = new Records();
        using var logger = new LoggerConfiguration()
            .Enrich.With(new ShareLinkTokenRedaction())
            .WriteTo.Sink(records)
            .CreateLogger();

        // As text, and as the path of a request where it is one
        object asPath = path.StartsWith('/') ? new PathString(path) : new Uri(path);
        logger.Information("Request {Path} {RequestPath}", asPath, path);

        var record = records.Events.ShouldHaveSingleItem();
        record.Properties["RequestPath"].ShouldBe(new ScalarValue(expected));
        record.RenderMessage(CultureInfo.InvariantCulture).ShouldNotContain(Token);
    }
}

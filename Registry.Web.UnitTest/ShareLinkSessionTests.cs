using System;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Threading;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Ports;
using Registry.Web.Services.ShareLinks;
using Registry.Web.Services.Users;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The link session (which request reads which dataset) and the limit on the passwords of one link.
/// </summary>
[TestFixture]
public class ShareLinkSessionTests
{
    private RegistryContext _context = null!;
    private Dataset _dataset = null!;
    private Dataset _other = null!;
    private DatasetShareLink _link = null!;
    private FakeTime _time = null!;
    private ShareLinkCache _cache = null!;
    private readonly IDataProtectionProvider _protection = new EphemeralDataProtectionProvider();

    // The queries for links that the database got
    private sealed class LinkQueries : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (command.CommandText.Contains("FROM \"DatasetShareLinks\"", StringComparison.Ordinal))
                Count++;
            return ValueTask.FromResult(result);
        }
    }

    private LinkQueries _queries = null!;

    [SetUp]
    public async Task Setup()
    {
        _queries = new LinkQueries();
        _context = TestDb.CreateContext<RegistryContext>(configure: o => o.AddInterceptors(_queries));
        var org = Seed.Organization(_context, "acme", ownerId: "owner-id");
        _dataset = Seed.Dataset(_context, org, "survey");
        _other = Seed.Dataset(_context, org, "other");
        await _context.SaveChangesAsync();

        _link = new DatasetShareLink
        {
            Id = Guid.NewGuid(), DatasetId = _dataset.Id, Dataset = _dataset, Token = new string('a', 32),
            CreatedAtUtc = DateTime.UtcNow, CreatedBy = "owner", Version = 1
        };
        _context.Add(_link);
        await _context.SaveChangesAsync();

        _time = new FakeTime(new DateTime(2027, 1, 10, 12, 0, 0, DateTimeKind.Utc));
        _cache = new ShareLinkCache(new MemoryCache(new MemoryCacheOptions { Clock = _time.SystemClock }));
    }

    [TearDown]
    public void TearDown() => _context.Dispose();

    // The sessions of one request that has this cookie
    private ShareLinkSessions Request(string? cookie, out HttpContext context)
    {
        var http = new DefaultHttpContext();
        if (cookie != null)
            http.Request.Headers.Cookie = $"{ShareLinkSessions.CookieName}={cookie}";
        context = http;

        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(a => a.HttpContext).Returns(http);
        var snapshots = new Mock<IUserAuthSnapshotProvider>();
        snapshots.Setup(s => s.GetAsync("owner-id")).ReturnsAsync(new UserAuthSnapshot(true, "owner", false, false));

        return new ShareLinkSessions(accessor.Object, _context, _cache, _protection, snapshots.Object, _time);
    }

    private string OpenedCookie()
    {
        Request(null, out var context).Start(_link);
        var header = context.Response.Headers.SetCookie.ToString();
        header.ShouldContain("path=/orgs/acme/ds/survey;");
        header.ShouldContain("samesite=strict");
        header.ShouldContain("httponly");
        return header[(header.IndexOf('=') + 1)..header.IndexOf(';')];
    }

    private async Task<bool> Reads(string? cookie, Dataset dataset) =>
        await Request(cookie, out _).FindAsync(dataset) != null;

    [Test]
    public async Task Session_ReadsTheDatasetOfItsLink_For24Hours()
    {
        var cookie = OpenedCookie();

        (await Reads(cookie, _dataset)).ShouldBeTrue();
        (await Reads(cookie, _other)).ShouldBeFalse();
        (await Reads(null, _dataset)).ShouldBeFalse();
        (await Reads("not-a-payload", _dataset)).ShouldBeFalse();

        _time.Advance(TimeSpan.FromHours(24));
        (await Reads(cookie, _dataset)).ShouldBeFalse();
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Session_EndsWithTheEndDateAndWithThePassword(bool endDatePasses, bool passwordChanges)
    {
        var cookie = OpenedCookie();
        (await Reads(cookie, _dataset)).ShouldBeTrue();

        if (endDatePasses)
            _link.ExpiresAtUtc = _time.Now.AddHours(1);
        if (passwordChanges)
            _link.PasswordVersion++;
        await _context.SaveChangesAsync();
        _cache.Invalidate(_link.Id);
        _time.Advance(TimeSpan.FromHours(2));

        (await Reads(cookie, _dataset)).ShouldBeFalse();
    }

    [Test]
    public async Task NoCookie_NoQuery_AndASessionAsksOnceIn30Seconds()
    {
        var cookie = OpenedCookie();
        var before = _queries.Count;

        (await Reads(null, _dataset)).ShouldBeFalse();
        (await Reads("not-a-payload", _dataset)).ShouldBeFalse();
        _queries.Count.ShouldBe(before);

        for (var i = 0; i < 20; i++)
            (await Reads(cookie, _dataset)).ShouldBeTrue();
        _queries.Count.ShouldBe(before + 1);

        // A change made by another process, which drops no record here, is seen when the 30 seconds are over
        _link.PasswordVersion++;
        await _context.SaveChangesAsync();
        _time.Advance(TimeSpan.FromSeconds(29));
        (await Reads(cookie, _dataset)).ShouldBeTrue();
        _queries.Count.ShouldBe(before + 1);

        _time.Advance(TimeSpan.FromSeconds(2));
        (await Reads(cookie, _dataset)).ShouldBeFalse();
        _queries.Count.ShouldBe(before + 2);
    }

    [Test]
    public void GuessesSentTogether_DoNotPassTheLimitOfALink()
    {
        var limits = new ShareLinkGuessLimits(new SignInThrottle(new ClientIpResolver()), _time);
        var context = new DefaultHttpContext { Connection = { RemoteIpAddress = IPAddress.Loopback } };
        var link = Guid.NewGuid();

        var guesses = new System.Collections.Concurrent.ConcurrentBag<ShareLinkGuessLimits.Guess>();
        var refused = 0;
        Parallel.For(0, 80, _ =>
        {
            try
            {
                guesses.Add(limits.Begin(context, link));
            }
            catch (TooManyRequestsException)
            {
                System.Threading.Interlocked.Increment(ref refused);
            }
        });

        guesses.Count.ShouldBe(ShareLinkGuessLimits.IncorrectPerLink);
        refused.ShouldBe(30);

        // A correct password gives its attempt back; another link and the next hour start from nothing
        guesses.First().Correct();
        limits.Begin(context, link);
        Should.Throw<TooManyRequestsException>(() => limits.Begin(context, link)).Message
            .ShouldStartWith("Too many incorrect passwords, try again in ");
        limits.Begin(context, Guid.NewGuid());
        _time.Advance(ShareLinkGuessLimits.LinkWindow);
        limits.Begin(context, link);
    }
}

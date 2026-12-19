using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;
using Registry.Web.Test.Support;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The e-mail address of a user an external login service signs in: the service owns the profile, so its address is
/// stored at each sign-in (no other path can set it, and the notification e-mails need it), and it stays out of the log.
/// </summary>
[TestFixture]
public class ExternalSignInEmailTests
{
    private const string Stored = "old@example.com";

    private TestDb<ApplicationDbContext> _db = null!;
    private ApplicationDbContext _context = null!;
    private UserProvisioning _provisioning = null!;
    private Mock<UserManager<User>> _users = null!;

    [SetUp]
    public void SetUp()
    {
        _db = TestDb.Create<ApplicationDbContext>();
        _context = _db.NewContext();
        _users = new Mock<UserManager<User>>(new Mock<IUserStore<User>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);
        _users.Setup(u => u.NormalizeEmail(It.IsAny<string>())).Returns((string email) => email.ToUpperInvariant());
        _provisioning = new UserProvisioning(_users.Object,
            new Mock<RoleManager<IdentityRole>>(new Mock<IRoleStore<IdentityRole>>().Object, null!, null!, null!, null!).Object,
            _context, new Mock<IPasswordPolicyValidator>().Object,
            new NewUserOrganization(TestSettings.Options<AccountOptions>(TestSettings.Mutable()),
                new Mock<IOrganizationsManager>().Object), NullLogger<UserProvisioning>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _context.Dispose();
        _db.Dispose();
    }

    private User AddUser(string? email)
    {
        var user = new User { UserName = "jane", Email = email, NormalizedEmail = email?.ToUpperInvariant() };
        _context.Users.Add(user);
        _context.SaveChanges();
        return user;
    }

    private static IEnumerable<TestCaseData> Addresses()
    {
        static TestCaseData Case(string name, string? stored, object? sent, string? expected, bool managesProfile = true) =>
            new TestCaseData(stored, sent, managesProfile, expected).SetName(name);

        yield return Case("the first address", null, "jane@example.com", "jane@example.com");
        yield return Case("a changed address", Stored, " jane@example.com ", "jane@example.com");
        yield return Case("none sent: the stored one is kept", Stored, null, Stored);
        yield return Case("a blank one (a directory without the attribute): the stored one is kept", Stored, " ", Stored);
        yield return Case("not one mailbox: the stored one is kept", Stored, "a@example.com, b@example.com", Stored);
        yield return Case("longer than the column: the stored one is kept", Stored, new string('a', 250) + "@example.com", Stored);
        yield return Case("not a text: the stored one is kept", Stored, 5L, Stored);
        yield return Case("a local user: the administrator sets the address, not the metadata", Stored, "jane@example.com", Stored,
            managesProfile: false);
    }

    [TestCaseSource(nameof(Addresses))]
    public async Task TheAddressTheProviderSends(string? stored, object? sent, bool managesProfile, string? expected)
    {
        var user = AddUser(stored);
        var metadata = new Dictionary<string, object> { ["username"] = "jane" };
        if (sent != null)
            metadata["email"] = sent;

        await _provisioning.SyncFromProviderAsync(user, metadata, managesProfile);

        using var check = _db.NewContext();
        var saved = check.Users.Single();
        saved.Email.ShouldBe(expected);
        saved.NormalizedEmail.ShouldBe(expected?.ToUpperInvariant());
    }

    [Test]
    public async Task ASignInThroughTheLoginService_StoresItsAddress_AndTheLogDoesNotHaveIt([Values] bool withToken)
    {
        var user = AddUser(null);
        _users.Setup(u => u.FindByNameAsync("jane")).ReturnsAsync(user);
        _users.Setup(u => u.GetRolesAsync(user)).ReturnsAsync([]);
        var settings = TestSettings.Mutable();
        settings.Value = new AppSettings
        {
            ExternalAuthUrl = "https://login.example/auth", Secret = new string('s', 64), TokenExpirationInDays = 1
        };
        var identity = TestSettings.Options<IdentityProviderOptions>(settings);
        var log = new RecordingLogger<RemoteLoginManager>();
        var sessions = new UserSessions(
            new RemoteLoginManager(log, identity,
                new LoginService("""{"username":"jane","email":"jane@example.com","maxStorageMB":1024,"roles":[]}""")),
            _users.Object, _provisioning,
            new JwtTokenIssuer(TestSettings.Options<AuthTokenOptions>(settings), _users.Object, TimeProvider.System),
            new Mock<IAuthManager>().Object, identity, NullLogger<UserSessions>.Instance);

        var session = withToken ? await sessions.Authenticate("a-token") : await sessions.Authenticate("jane", "secret");

        session.ShouldNotBeNull();
        using var check = _db.NewContext();
        check.Users.Single().Email.ShouldBe("jane@example.com");
        log.Entries.ShouldNotBeEmpty();
        log.Entries.ShouldAllBe(entry => !entry.Message.Contains("jane@example.com"));
    }

    /// <summary>A login service that accepts everybody with the same answer.</summary>
    private sealed class LoginService(string answer) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer) });
    }
}

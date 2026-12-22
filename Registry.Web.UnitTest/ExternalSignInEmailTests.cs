using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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
/// A sign-in through an external login service: which user of the Registry it opens (the typed name can be an e-mail
/// address, or a name the service rewrites), and the e-mail address the service sends. The service owns the profile, so
/// its address is stored at each sign-in (no other path can set it, and the notification e-mails need it), and it stays
/// out of the log.
/// </summary>
[TestFixture]
public class ExternalSignInEmailTests
{
    private const string Stored = "old@example.com";

    private TestDb<ApplicationDbContext> _db = null!;
    private ApplicationDbContext _context = null!;
    private UserProvisioning _provisioning = null!;
    private UserManager<User> _users = null!;
    private RoleManager<IdentityRole> _roles = null!;

    [SetUp]
    public void SetUp()
    {
        _db = TestDb.Create<ApplicationDbContext>();
        _context = _db.NewContext();
        // The real store and normalizer: a user is found whatever the letter case of the name, as in the application
        var normalizer = new UpperInvariantLookupNormalizer();
        _users = new UserManager<User>(new UserStore<User>(_context), Microsoft.Extensions.Options.Options.Create(new IdentityOptions()),
            new PasswordHasher<User>(), [new UserValidator<User>()], [], normalizer, new IdentityErrorDescriber(), null!,
            NullLogger<UserManager<User>>.Instance);
        _roles = new RoleManager<IdentityRole>(new RoleStore<IdentityRole>(_context), [], normalizer,
            new IdentityErrorDescriber(), NullLogger<RoleManager<IdentityRole>>.Instance);
        var policy = new Mock<IPasswordPolicyValidator>();
        policy.Setup(p => p.Validate(It.IsAny<string?>())).Returns(PasswordValidationResult.Success());
        _provisioning = new UserProvisioning(_users, _roles, _context, policy.Object,
            new NewUserOrganization(TestSettings.Options<AccountOptions>(TestSettings.Mutable()),
                new Mock<IOrganizationsManager>().Object), NullLogger<UserProvisioning>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _users.Dispose();
        _roles.Dispose();
        _context.Dispose();
        _db.Dispose();
    }

    private async Task<User> AddUserAsync(string userName, string? email = null)
    {
        var user = new User { UserName = userName, Email = email };
        (await _users.CreateAsync(user)).Succeeded.ShouldBeTrue();
        return user;
    }

    private UserSessions Sessions(LoginService service, bool acceptsEmail, ILogger<RemoteLoginManager>? log = null)
    {
        var settings = TestSettings.Mutable();
        settings.Value = new AppSettings
        {
            ExternalAuthUrl = "https://login.example/auth", ExternalAuthAcceptsEmail = acceptsEmail,
            Secret = new string('s', 64), TokenExpirationInDays = 1
        };
        var identity = TestSettings.Options<IdentityProviderOptions>(settings);
        return new UserSessions(
            new RemoteLoginManager(log ?? NullLogger<RemoteLoginManager>.Instance, identity, service),
            _users, _provisioning,
            new JwtTokenIssuer(TestSettings.Options<AuthTokenOptions>(settings), _users, TimeProvider.System),
            new Mock<IAuthManager>().Object, identity, NullLogger<UserSessions>.Instance);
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
        var user = await AddUserAsync("jane", stored);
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
    public async Task ASignInThroughTheLoginService_StoresItsAddress_AndTheLogDoesNotHaveIt([Values] bool withToken,
        [Values] bool acceptsEmail)
    {
        await AddUserAsync("jane");
        // Where addresses are accepted, a password sign-in types one, and the service says that it matched it
        var byEmail = acceptsEmail && !withToken;
        var service = new LoginService("""{"username":"jane","email":"jane@example.com","maxStorageMB":1024,"roles":[]""" +
                                       (byEmail ? ""","matchedBy":"email"}""" : "}"));
        var log = new RecordingLogger<RemoteLoginManager>();
        var sessions = Sessions(service, acceptsEmail, log);

        var session = withToken
            ? await sessions.Authenticate("a-token")
            : await sessions.Authenticate(byEmail ? "jane@example.com" : "jane", "secret");

        session.ShouldNotBeNull().Username.ShouldBe("jane");
        using var check = _db.NewContext();
        check.Users.Single().Email.ShouldBe("jane@example.com");
        log.Entries.ShouldNotBeEmpty();
        log.Entries.ShouldAllBe(entry => !entry.Message.Contains("jane@example.com"));
        // The service is told that addresses are accepted only where they are, and never with a token
        service.Form.ContainsKey("acceptEmail").ShouldBe(byEmail);
        if (byEmail)
            service.Form["acceptEmail"].ShouldBe("1");
    }

    private static IEnumerable<TestCaseData> PasswordSignIns()
    {
        static TestCaseData Case(string name, string[] users, string typed, string answer, string? signedIn,
            string[] usersAfter, bool acceptsEmail = true) =>
            new TestCaseData(users, typed, answer, signedIn, usersAfter, acceptsEmail).SetName(name);

        yield return Case("matched by e-mail: the user the service names, though a user has the address as name",
            ["jane", "jane@example.com"], "jane@example.com", """{"username":"jane","matchedBy":"email"}""",
            "jane", ["jane", "jane@example.com"]);
        yield return Case("matched by e-mail with no user name: refused, nobody is created",
            [], "jane@example.com", """{"matchedBy":"email"}""", null, []);
        yield return Case("a rewritten name: the user of exactly the typed name is kept",
            ["name@gmail.com"], "name@gmail.com", """{"username":"namegmailcom"}""",
            "name@gmail.com", ["name@gmail.com"]);
        yield return Case("a user whose capital the service deletes is kept",
            ["Faso65"], "Faso65", """{"username":"aso65"}""", "Faso65", ["Faso65"]);
        yield return Case("the typed name in another letter case: the user of the answer, whatever its case",
            ["Faso65"], "faso65", """{"username":"faso65"}""", "Faso65", ["Faso65"]);

        foreach (var accepts in new[] { true, false })
        {
            var setting = accepts ? "addresses accepted" : "addresses not accepted";
            yield return Case($"no user of the typed name: the user of the answer ({setting})",
                ["namegmailcom"], "name@gmail.com", """{"username":"namegmailcom"}""",
                "namegmailcom", ["namegmailcom"], accepts);
            yield return Case($"first sign-in: the user of the answer is created ({setting})",
                [], "name@gmail.com", """{"username":"namegmailcom"}""", "namegmailcom", ["namegmailcom"], accepts);
        }

        yield return Case("an answer with no user name: the typed name", ["jane"], "jane", "{}", "jane", ["jane"]);
        yield return Case("an answer with a blank user name, first sign-in: the typed name",
            [], "jane", """{"username":" "}""", "jane", ["jane"]);
    }

    [TestCaseSource(nameof(PasswordSignIns))]
    public async Task TheUserAPasswordSignInOpens(string[] users, string typed, string answer, string? signedIn,
        string[] usersAfter, bool acceptsEmail)
    {
        foreach (var name in users)
            await AddUserAsync(name);

        var session = await Sessions(new LoginService(answer), acceptsEmail).Authenticate(typed, "secret");

        session?.Username.ShouldBe(signedIn);
        (session == null).ShouldBe(signedIn == null);
        using var check = _db.NewContext();
        var stored = check.Users.AsNoTracking().ToList();
        stored.Select(user => user.UserName).ShouldBe(usersAfter, ignoreOrder: true);
        // It says how this sign-in was matched, not something about the user
        stored.ShouldAllBe(user => user.Metadata == null || !user.Metadata.ContainsKey("matchedBy"));
    }

    // The website deletes the capital of "Mike1" and accepts the password of its account "ike1": the user "mike1" of
    // the Registry is another person
    [Test]
    public async Task ARewrittenName_NeverOpensTheUserWhoDiffersOnlyInLetterCase()
    {
        var other = await AddUserAsync("mike1", "mike@example.com");
        await _roles.CreateAsync(new IdentityRole("editor"));
        await _users.AddToRoleAsync(other, "editor");
        var service = new LoginService("""{"username":"ike1","email":"ike@example.com","roles":[]}""");

        var session = await Sessions(service, acceptsEmail: false).Authenticate("Mike1", "secret");

        session.ShouldNotBeNull().Username.ShouldBe("ike1");
        using var check = _db.NewContext();
        var mike = check.Users.Single(user => user.UserName == "mike1");
        mike.Email.ShouldBe("mike@example.com");
        check.UserRoles.Count(role => role.UserId == mike.Id).ShouldBe(1);
    }

    /// <summary>A login service that gives every request the same answer, or fails it, and records what it was sent.</summary>
    internal sealed class LoginService(string answer, HttpStatusCode status = HttpStatusCode.OK, Exception? failure = null)
        : HttpMessageHandler, IHttpClientFactory
    {
        /// <summary>The fields of the last request.</summary>
        public Dictionary<string, string> Form { get; private set; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))
                .ToDictionary(field => field.Key, field => field.Value.ToString());
            if (failure != null)
                throw failure;

            return new HttpResponseMessage(status) { Content = new StringContent(answer) };
        }
    }
}

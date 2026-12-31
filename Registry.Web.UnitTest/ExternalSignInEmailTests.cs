using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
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
using Microsoft.Extensions.Caching.Memory;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Exceptions;
using Registry.Web.Models;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.Users;
using Registry.Web.Test.Support;
using Shouldly;
using Registry.Web.Utilities.Auth;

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
    private TestDb<RegistryContext> _registryDb = null!;
    private RegistryContext _registry = null!;
    private Mock<IOrganizationsManager> _organizations = null!;
    private UserAuthSnapshotCache _snapshots = null!;
    private MemoryCache _memory = null!;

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
        _registryDb = TestDb.Create<RegistryContext>();
        _registry = _registryDb.NewContext();
        // Long-lived, as on a server: a write must drop what was cached
        _memory = new MemoryCache(new MemoryCacheOptions());
        _snapshots = new UserAuthSnapshotCache(_memory, TimeSpan.FromMinutes(5));
        _organizations = new Mock<IOrganizationsManager>();
        _organizations.Setup(o => o.AddUserDefaultAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string ownerId, string name, CancellationToken _) => AddOrganizationAsync(name, ownerId));
        var policy = new Mock<IPasswordPolicyValidator>();
        policy.Setup(p => p.Validate(It.IsAny<string?>())).Returns(PasswordValidationResult.Success());
        _provisioning = new UserProvisioning(_users, _roles, policy.Object,
            new NewUserOrganization(TestSettings.Options<AccountOptions>(TestSettings.Mutable()),
                _organizations.Object), TestAuth.MetadataWriter(_context, _snapshots),
            NullLogger<UserProvisioning>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _users.Dispose();
        _roles.Dispose();
        _context.Dispose();
        _db.Dispose();
        _registry.Dispose();
        _registryDb.Dispose();
        _memory.Dispose();
    }

    private async Task<User> AddUserAsync(string userName, string? email = null)
    {
        var user = new User { UserName = userName, Email = email };
        (await _users.CreateAsync(user)).Succeeded.ShouldBeTrue();
        return user;
    }

    private async Task<OrganizationDto> AddOrganizationAsync(string slug, string? ownerId, params string[] members)
    {
        _registry.Organizations.Add(new Organization
        {
            Slug = slug, Name = slug, OwnerId = ownerId, CreationDate = DateTime.UtcNow,
            Users = [.. members.Select(id => new OrganizationUser { UserId = id, OrganizationSlug = slug })]
        });
        await _registry.SaveChangesAsync();
        return new OrganizationDto { Slug = slug };
    }

    private UserPlans Plans(bool sendsPlans, bool invitations = false)
    {
        var identity = TestAuth.Identity(sendsPlans);
        var accounts = Microsoft.Extensions.Options.Options.Create(new AccountOptions
        {
            EnableInvitations = invitations
        });
        return new UserPlans(_registry, new NewUserOrganization(accounts, _organizations.Object),
            TestAuth.MetadataWriter(_context, _snapshots), TestAuth.Snapshots(_users, _snapshots, sendsPlans),
            identity, accounts, NullLogger<UserPlans>.Instance);
    }

    private UserPlanUpdates PlanUpdates(bool sendsPlans) =>
        new(_users, Plans(sendsPlans), TestAuth.MetadataWriter(_context, _snapshots), TestAuth.Identity(sendsPlans),
            NullLogger<UserPlanUpdates>.Instance);

    private UserSessions Sessions(LoginService service, bool acceptsEmail, ILogger<RemoteLoginManager>? log = null,
        bool sendsPlans = false, bool invitations = false)
    {
        var settings = TestSettings.Mutable();
        settings.Value = new AppSettings
        {
            ExternalAuthUrl = "https://login.example/auth", ExternalAuthAcceptsEmail = acceptsEmail,
            ExternalAuthSendsPlans = sendsPlans,
            Secret = new string('s', 64), TokenExpirationInDays = 1
        };
        var identity = TestSettings.Options<IdentityProviderOptions>(settings);
        return new UserSessions(
            new RemoteLoginManager(log ?? NullLogger<RemoteLoginManager>.Instance, identity, service),
            _users, _provisioning,
            new JwtTokenIssuer(TestSettings.Options<AuthTokenOptions>(settings), _users, TimeProvider.System),
            new Mock<IAuthManager>().Object, Plans(sendsPlans, invitations), NullLogger<UserSessions>.Instance);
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
        [Values] bool acceptsEmail, [Values] bool sendsPlans)
    {
        await AddUserAsync("jane");
        // Where addresses are accepted, a password sign-in types one, and the service says that it matched it
        var byEmail = acceptsEmail && !withToken;
        var service = new LoginService("""{"username":"jane","email":"jane@example.com","maxStorageMB":1024,"roles":[]""" +
                                       (byEmail ? ""","matchedBy":"email"}""" : "}"));
        var log = new RecordingLogger<RemoteLoginManager>();
        var sessions = Sessions(service, acceptsEmail, log, sendsPlans);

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
        // Only a service that sends plans is asked to answer for an account without one
        service.Form.ContainsKey("acceptNoPlan").ShouldBe(sendsPlans);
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

    // ---- Plans ----

    private const string Studio =
        """{"active":true,"trial":false,"name":"Studio","maxEditors":1,"maxViewers":20,"branding":true,"subdomain":false,"poweredBy":true}""";

    private const string Basic = """{"active":true,"name":"Basic","maxEditors":1,"maxViewers":0}""";
    private const string NoPlan = """{"active":false}""";

    private static string Answer(string? plan, string roles = "[]") =>
        "{\"username\":\"jane\",\"maxStorageMB\":1024,\"roles\":" + roles + (plan == null ? "" : ",\"plan\":" + plan) + "}";

    private async Task<User> AddUserWithPlanAsync(string userName, string? plan)
    {
        var user = await AddUserAsync(userName);
        if (plan != null)
            await _provisioning.SyncFromProviderAsync(user, Metadata(plan), managesProfile: false);
        return user;
    }

    private static Dictionary<string, object> Metadata(string plan)
    {
        using var document = JsonDocument.Parse(plan);
        return new Dictionary<string, object> { ["plan"] = PlainValue.From(document.RootElement)! };
    }

    private PlanState StoredPlan(string userName)
    {
        using var check = _db.NewContext();
        return AccountPlan.Stored(check.Users.Single(u => u.UserName == userName).Metadata).State;
    }

    /// <summary>What jane is before the sign-in.</summary>
    public enum Before
    {
        Unknown,
        Stored,
        MemberOfATeam,
        MemberOfNoTeam,
        Administrator,
        OwnsAnOrganization
    }

    // The plan of the answer, what jane is, whether she gets a session, the plan stored afterwards (null: no user) and
    // the number of organizations made for her
    [TestCase(NoPlan, Before.Unknown, false, null, 0, TestName = "No plan, unknown user: refused, nobody is created")]
    [TestCase(NoPlan, Before.Stored, false, PlanState.Active, 0, TestName = "No plan, no team: refused, the stored plan stays")]
    [TestCase(NoPlan, Before.MemberOfNoTeam, false, PlanState.Active, 0, TestName = "No plan, the owner has no team: refused")]
    [TestCase(NoPlan, Before.MemberOfATeam, true, PlanState.None, 0, TestName = "No plan, member of a team: a guest without organization")]
    [TestCase(NoPlan, Before.Administrator, true, PlanState.None, 0, TestName = "No plan, administrator by the stored role: signs in")]
    [TestCase(Studio, Before.Unknown, true, PlanState.Active, 1, TestName = "A plan, unknown user: created with an organization")]
    [TestCase(Studio, Before.Stored, true, PlanState.Active, 1, TestName = "A plan, no own organization: one is made")]
    [TestCase(Studio, Before.OwnsAnOrganization, true, PlanState.Active, 0, TestName = "A plan and an own organization: none is made")]
    [TestCase(null, Before.Unknown, true, PlanState.Unknown, 1, TestName = "No plan information, unknown user: as before")]
    public async Task ASignInWithPlans(string? plan, Before before, bool signsIn, PlanState? stored, int organizations)
    {
        if (before != Before.Unknown)
        {
            var jane = await AddUserWithPlanAsync("jane", before == Before.Administrator ? null : Basic);
            var owner = await AddUserWithPlanAsync("owner", before == Before.MemberOfNoTeam ? Basic : Studio);
            if (before is Before.MemberOfATeam or Before.MemberOfNoTeam)
                await AddOrganizationAsync("shared", owner.Id, jane.Id);
            if (before == Before.OwnsAnOrganization)
                await AddOrganizationAsync("jane", jane.Id);
            if (before == Before.Administrator)
            {
                await _roles.CreateAsync(new IdentityRole(ApplicationDbContext.AdminRoleName));
                await _users.AddToRoleAsync(jane, ApplicationDbContext.AdminRoleName);
            }
        }

        // A list of roles in the answer replaces the stored ones, so the stored administrator is one who sends none
        var answer = before == Before.Administrator ? Answer(plan, "null") : Answer(plan);
        var sessions = Sessions(new LoginService(answer), acceptsEmail: false, sendsPlans: true, invitations: true);

        if (signsIn)
            (await sessions.Authenticate("jane", "secret")).ShouldNotBeNull();
        else
            (await Should.ThrowAsync<NoActivePlanException>(() => sessions.Authenticate("jane", "secret")))
                .Message.ShouldContain("not in any team");

        using var check = _db.NewContext();
        check.Users.Any(u => u.UserName == "jane").ShouldBe(stored != null);
        if (stored != null)
            StoredPlan("jane").ShouldBe(stored.Value);
        _organizations.Verify(o => o.AddUserDefaultAsync(It.IsAny<string>(), "jane", It.IsAny<CancellationToken>()),
            Times.Exactly(organizations));
    }

    [Test]
    public async Task TheAdministratorRoleOfTheAnswer_IsReadBeforeThePlanRefusesTheSignIn()
    {
        var sessions = Sessions(new LoginService(Answer(NoPlan, "[\"admin\"]")), acceptsEmail: false, sendsPlans: true);
        await _roles.CreateAsync(new IdentityRole(ApplicationDbContext.AdminRoleName));

        (await sessions.Authenticate("jane", "secret")).ShouldNotBeNull();

        _organizations.Verify(o => o.AddUserDefaultAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task APlanForAGuest_IsSeenAtOnce_AndMakesTheOrganizationOnce([Values] bool withToken)
    {
        var jane = await AddUserWithPlanAsync("jane", NoPlan);
        var accounts = TestAuth.Snapshots(_users, _snapshots, sendsPlans: true);
        (await accounts.GetAsync(jane.Id)).IsGuest.ShouldBeTrue();
        using var plan = JsonDocument.Parse(Studio);
        using var quota = JsonDocument.Parse("2048");

        await PlanUpdates(sendsPlans: true).SetAsync("jane", plan.RootElement, withToken ? quota.RootElement : default);
        // The website repeats what it sent, after jane deleted the organization
        _registry.Organizations.RemoveRange(_registry.Organizations);
        await _registry.SaveChangesAsync();
        await PlanUpdates(sendsPlans: true).SetAsync("jane", plan.RootElement, default);

        (await accounts.GetAsync(jane.Id)).HasTeam.ShouldBeTrue();
        _organizations.Verify(o => o.AddUserDefaultAsync(jane.Id, "jane", It.IsAny<CancellationToken>()), Times.Once);
        using var check = _db.NewContext();
        check.Users.Single().Metadata.GetValueOrDefault("maxStorageMB").ShouldBe(withToken ? 2048L : null);
    }

    // The website answers a sign-in, and before the answer is stored it sends a newer plan
    [TestCase(true, "Studio", 2048L)]
    [TestCase(false, "Basic", 1024L)]
    public async Task APlanSentWhileASignInRuns_IsNotReplacedByTheOlderAnswer(bool during, string plan, long quota)
    {
        await AddUserWithPlanAsync("jane", NoPlan);
        using var studio = JsonDocument.Parse(Studio);
        using var storage = JsonDocument.Parse("2048");
        Task SendPlan() => PlanUpdates(sendsPlans: true).SetAsync("jane", studio.RootElement, storage.RootElement);
        var service = new LoginService(Answer(Basic));
        if (during)
            service.Answered = SendPlan;
        else
            await SendPlan();

        (await Sessions(service, acceptsEmail: false, sendsPlans: true).Authenticate("jane", "secret")).ShouldNotBeNull();

        using var check = _db.NewContext();
        var stored = check.Users.Single().Metadata;
        AccountPlan.Stored(stored).Name.ShouldBe(plan);
        stored["maxStorageMB"].ShouldBe(quota);
        // The rest of the answer is stored
        stored["username"].ShouldBe("jane");
    }

    [TestCase(false, "jane", Studio, "1", typeof(NotFoundException), "not enabled")]
    [TestCase(true, "nobody", Studio, "1", typeof(NotFoundException), "User 'nobody' does not exist")]
    [TestCase(true, "jane", "\"Studio\"", "1", typeof(InvalidFieldException), "plan")]
    [TestCase(true, "jane", """{"active":"yes"}""", "1", typeof(InvalidFieldException), "plan")]
    [TestCase(true, "jane", Studio, "-1", typeof(InvalidFieldException), "storage quota")]
    public async Task APlanThatIsNotTaken_ChangesNothing(bool sendsPlans, string userName, string plan, string quota,
        Type refusal, string message)
    {
        await AddUserWithPlanAsync("jane", Basic);
        using var planDocument = JsonDocument.Parse(plan);
        using var quotaDocument = JsonDocument.Parse(quota);

        var error = await Should.ThrowAsync<Exception>(() =>
            PlanUpdates(sendsPlans).SetAsync(userName, planDocument.RootElement, quotaDocument.RootElement));

        error.ShouldBeOfType(refusal);
        error.Message.ShouldContain(message);
        using var check = _db.NewContext();
        check.Users.Single().Metadata.Keys.ShouldBe(["plan"]);
        StoredPlan("jane").ShouldBe(PlanState.Active);
    }

    /// <summary>A login service that gives every request the same answer, or fails it, and records what it was sent.</summary>
    internal sealed class LoginService(string answer, HttpStatusCode status = HttpStatusCode.OK, Exception? failure = null)
        : HttpMessageHandler, IHttpClientFactory
    {
        /// <summary>The fields of the last request.</summary>
        public Dictionary<string, string> Form { get; private set; } = [];

        /// <summary>Runs when the answer is made and has not arrived yet.</summary>
        public Func<Task>? Answered { get; set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))
                .ToDictionary(field => field.Key, field => field.Value.ToString());
            if (failure != null)
                throw failure;
            if (Answered != null)
                await Answered();

            return new HttpResponseMessage(status) { Content = new StringContent(answer) };
        }
    }
}

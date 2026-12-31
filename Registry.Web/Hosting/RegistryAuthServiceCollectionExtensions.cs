using System.Net.Http;
using System;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Registry.Web.Filters;
using Registry.Web.Services.Users;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Middlewares;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.Managers;
using Registry.Web.Services.Ports;
using Registry.Web.Services.ShareLinks;
using Registry.Web.Services.Teams;
using Registry.Web.Utilities;
using Registry.Web.Utilities.Auth;
using Serilog.Core;

namespace Registry.Web.Hosting;

/// <summary>Authentication and authorization of the web host.</summary>
public static class RegistryAuthServiceCollectionExtensions
{
    /// <summary>
    /// The identity store over the identity database, which the shared job services register
    /// (<c>AddProcessingNodeServices</c>) for every host that runs jobs (one Identity builder; the sign-in manager for local accounts
    /// only), the login manager of the configured provider (LDAP, external or local), JWT bearer
    /// authentication, the authorization policies and handlers, the token manager and the auth
    /// middlewares, the cached auth facts, the dataset access resolver and the membership service.
    /// </summary>
    public static IServiceCollection AddRegistryAuth(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var identity = configuration.GetRegistryOptions<IdentityProviderOptions>();

        var identityBuilder = services.AddIdentityCore<User>()
            .AddUserManager<RegistryUserManager>()
            .AddRoles<IdentityRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders();

        if (identity.LdapEnabled)
            services.AddScoped<ILoginManager, LdapLoginManager>();
        else if (identity.ExternalAuthEnabled)
            services.AddScoped<ILoginManager, RemoteLoginManager>();
        else
        {
            identityBuilder.AddSignInManager();
            services.AddScoped<ILoginManager, LocalLoginManager>();
        }

        services.AddOptions<IdentityOptions>().Configure<IOptions<IdentityProviderOptions>>((options, provider) =>
            ConfigureIdentity(options, provider.Value.PasswordPolicy));

        services.AddAuthentication(auth =>
            {
                auth.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                auth.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthTokenOptions>>((jwt, tokens) =>
            {
                jwt.RequireHttpsMetadata = false;
                jwt.SaveToken = true;
                jwt.EventsType = typeof(RegistryJwtBearerEvents);
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.ASCII.GetBytes(tokens.Value.Secret!)),
                    ValidateIssuer = false,
                    ValidateAudience = false
                };
            });

        services.AddAuthorization(options => options.AddRegistryPolicies());
        services.AddScoped<RegistryJwtBearerEvents>();
        // A refused token is the handler's one line with its reason, without its other record that carries the stack
        services.AddSingleton<ILogEventFilter, BearerTokenRefusalLog>();
        // The token of a share link never reaches the log
        services.AddSingleton<ILogEventEnricher, ShareLinkTokenRedaction>();
        services.AddScoped<IAuthorizationHandler, AdminAuthorizationHandler>();
        services.AddSingleton<IAuthorizationHandler, PresentedTokenAuthorizationHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, RegistryAuthorizationResultHandler>();

        services.AddTransient<TokenManagerMiddleware>();
        services.AddTransient<JwtInCookieMiddleware>();
        services.AddTransient<UserEnrichmentMiddleware>();
        services.AddTransient<ITokenManager, TokenManager>();
        services.AddSingleton<SignInThrottle>();
        services.AddSingleton<UnknownAccountLockout>();
        services.AddScoped<BasicAuthFilter>();
        services.AddScoped<SignInAttemptFilter>();

        services.AddSingleton<UserAuthSnapshotCache>();
        services.Replace(ServiceDescriptor.Scoped<IUserAuthSnapshotProvider, UserAuthSnapshotProvider>());
        services.AddScoped<AccessControls>();
        services.AddScoped<IAuthManager, AuthManager>();
        AddShareLinks(services);
        // A request queues builds as its signed-in user (the job hosts' requester is the service)
        services.Replace(ServiceDescriptor.Scoped<Services.Builds.IBuildRequester, Services.Builds.CurrentUserBuildRequester>());
        services.AddScoped<IDatasetAccessResolver, DatasetAccessResolver>();
        services.AddScoped<OrganizationMembershipService>();
        services.AddScoped<TeamSeats>();
        services.AddScoped<AccountActivityLog>();
        services.AddScoped<TeamPeople>();
        AddInvitations(services);
        services.AddSingleton<IPasswordPolicyValidator, PasswordPolicyValidator>();

        return services;
    }

    // The invitations: their management, their e-mails and their acceptance
    private static void AddInvitations(IServiceCollection services)
    {
        services.AddScoped<RequiresInvitationsFilter>();
        services.AddScoped<InvitationRights>();
        services.AddScoped<TeamInvitations>();
        services.AddScoped<InvitationMailer>();
        services.AddScoped<InvitationLookup>();
        services.AddScoped<InvitedAccounts>();
        services.AddScoped<InvitationSignIn>();
        services.AddScoped<InvitationChecks>();
        services.AddScoped<InvitedUsers>();
        services.AddScoped<InvitationMemberships>();
        services.AddScoped<InvitationJoin>();
        services.AddScoped<InvitationAcceptance>();
        services.AddScoped<OwnedOpenData>();
        // No redirect is followed: the form would take the secret and the password to another address
        services.AddHttpClient<IAccountService, WebsiteAccountService>(
                client => client.Timeout = WebsiteAccountService.Timeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
    }

    // The share links: their sessions (which the access rules ask), their management and their opening
    private static void AddShareLinks(IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ShareLinkCache>();
        services.AddSingleton<ShareLinkGuessLimits>();
        services.AddScoped<ShareLinkPasswords>();
        services.AddScoped<IShareLinkSessions, ShareLinkSessions>();
        services.AddScoped<ShareLinkManager>();
        services.AddScoped<ShareLinkOpener>();
    }

    /// <summary>Identity's password, lockout and user name rules (<paramref name="policy"/> null: no password requirements).</summary>
    internal static void ConfigureIdentity(IdentityOptions options, PasswordPolicy? policy)
    {
        options.Password.RequireDigit = policy?.RequireDigit ?? false;
        options.Password.RequireLowercase = policy?.RequireLowercase ?? false;
        options.Password.RequireNonAlphanumeric = policy?.RequireNonAlphanumeric ?? false;
        options.Password.RequireUppercase = policy?.RequireUppercase ?? false;
        options.Password.RequiredLength = policy?.MinLength ?? 1;
        options.Password.RequiredUniqueChars = 0;

        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.AllowedForNewUsers = true;

        options.User.AllowedUserNameCharacters =
            "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._@+";
        options.User.RequireUniqueEmail = false;
    }
}

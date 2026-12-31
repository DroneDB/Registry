using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Registry.Common;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Shouldly;

namespace Registry.Web.Test.Support;

/// <summary>
/// What the tables of the invitations and of the account log must do on each database, checked on a database the
/// migrations made.
/// </summary>
public static class InvitationStorageChecks
{
    /// <summary>
    /// A token hash is found in its exact letter case only; an address is invited once to an organization, and one that
    /// differs in an accent is another address; times and a
    /// missing send time come back as written; the deletion of an organization deletes its invitations and keeps the log.
    /// </summary>
    /// <param name="host">The services of a migrated database.</param>
    /// <param name="organization">Slug of an organization that is in it.</param>
    public static async Task RunAsync(IServiceProvider host, string organization)
    {
        var lower = new string('a', OrganizationInvitation.TokenHashMaxLength);
        var upper = lower.ToUpperInvariant();
        var expiresAt = new DateTime(2027, 3, 1, 10, 20, 30, 123, DateTimeKind.Utc);

        OrganizationInvitation Invitation(string email, string tokenHash) => new()
        {
            Id = Guid.NewGuid(), OrganizationSlug = organization, Email = email,
            Permissions = OrganizationPermissions.ReadWrite, TokenHash = tokenHash, InvitedBy = "owner",
            CreatedAtUtc = expiresAt, ExpiresAtUtc = expiresAt
        };

        async Task<T> With<T>(Func<RegistryContext, Task<T>> work)
        {
            using var scope = host.CreateScope();
            return await work(scope.ServiceProvider.GetRequiredService<RegistryContext>());
        }

        await With(c =>
        {
            c.OrganizationInvitations.Add(Invitation("first@example.com", lower));
            c.AccountActivities.Add(new AccountActivity
            {
                OwnerId = "owner-id", AtUtc = expiresAt, ActorName = "owner", Action = "invitation.sent",
                Target = "first@example.com", OrganizationSlug = organization, Details = """{"emailId":"one"}"""
            });
            return c.SaveChangesAsync();
        });

        var stored = await With(c => c.OrganizationInvitations.AsNoTracking().SingleAsync(i => i.TokenHash == lower));
        stored.ShouldSatisfyAllConditions(i => i.SentAtUtc.ShouldBeNull(), i => i.ExpiresAtUtc.ShouldBe(expiresAt));
        (await With(c => c.OrganizationInvitations.CountAsync(i => i.TokenHash == upper))).ShouldBe(0);

        await Should.ThrowAsync<DbUpdateException>(() => With(c =>
        {
            c.OrganizationInvitations.Add(Invitation("first@example.com", "other"));
            return c.SaveChangesAsync();
        }));

        await With(c =>
        {
            c.OrganizationInvitations.Add(Invitation("fïrst@example.com", "accent"));
            return c.SaveChangesAsync();
        });
        (await With(c => c.OrganizationInvitations.CountAsync(i => i.Email == "first@example.com"))).ShouldBe(1);

        await With(c => c.Organizations.Where(o => o.Slug == organization).ExecuteDeleteAsync());

        (await With(c => c.OrganizationInvitations.CountAsync())).ShouldBe(0);
        (await With(c => c.AccountActivities.AsNoTracking().SingleAsync())).Details.ShouldBe("""{"emailId":"one"}""");
    }
}

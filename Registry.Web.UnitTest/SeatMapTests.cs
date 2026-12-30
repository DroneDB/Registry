using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Registry.Common;
using Registry.Web.Services.Teams;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// How the persons of an owner account are counted against its plan.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~SeatMapTests"
/// </summary>
[TestFixture]
public class SeatMapTests
{
    private const string OwnerId = "owner";
    private const OrganizationPermissions Viewer = OrganizationPermissions.ReadOnly;
    private const OrganizationPermissions Editor = OrganizationPermissions.ReadWrite;

    // "u1@a:1" is user u1 as a level of organization a, "u1:" an open invitation to the address of u1
    private static Seat Parse(string text)
    {
        var parts = text.Split(':');
        var at = parts[0].Split('@');
        var (who, organization) = (at[0], at[1]);
        var invited = who.StartsWith('+');
        var name = who.TrimStart('+');
        return new Seat(invited ? null : name, name + "@example.com", organization,
            Enum.Parse<OrganizationPermissions>(parts[1]));
    }

    private static SeatMap Map(string seats) =>
        new(OwnerId, "owner@example.com", Seats(seats));

    private static List<Seat> Seats(string seats) =>
        seats.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToList();

    [TestCase("", 1, 0, TestName = "The owner is one editor")]
    [TestCase("u1@a:1 u1@b:0 u1@c:3", 2, 0, TestName = "A person in three organizations counts once")]
    [TestCase("u1@a:0 +u1@b:1", 2, 0, TestName = "A viewer with an editor invitation is one editor")]
    [TestCase("+u2@a:0 +u2@b:0", 1, 1, TestName = "An invited address counts once")]
    [TestCase("+owner@a:0", 1, 0, TestName = "An invitation to the address of the owner is the owner")]
    public void Count(string seats, int editors, int viewers) =>
        Map(seats).Count().ShouldBe(new SeatCount(editors, viewers));

    // The seats, what is about to be written, the limits (-1: none), and what is missing
    [TestCase("u1@a:1", "u2@a:1", 2, 1, true, TestName = "One editor too many")]
    [TestCase("u1@a:1", "u2@a:0", 2, 1, null, TestName = "A viewer with the editors full")]
    [TestCase("u1@a:1 u2@a:0", "u3@a:0", 3, 1, false, TestName = "One viewer too many")]
    [TestCase("u1@a:1", "u1@b:3", 2, 0, null, TestName = "A member of one organization joins another")]
    [TestCase("u1@a:1 u2@a:0", "u1@a:0", 2, 1, null, TestName = "A lower level works with the viewers full")]
    [TestCase("u1@a:0", "u1@a:1", 1, 1, true, TestName = "A higher level is a new editor")]
    [TestCase("u1@a:1 u2@a:1 u3@a:1", "u1@a:3", 2, 0, null, TestName = "Over the limit, an editor gets a higher level")]
    [TestCase("u1@a:1 u2@a:1 u3@a:0", "u3@a:1", 2, 0, true, TestName = "Over the limit, no further editor")]
    [TestCase("u1@a:1 u2@a:1", "u1@b:0", 2, 0, null, TestName = "Over the limit, the people stay where they count")]
    [TestCase("+u1@a:1", "u1@a:1", 2, 0, null, TestName = "Who is invited as an editor becomes that member")]
    [TestCase("", "+u1@a:1 +u1@b:1", 2, 0, null, TestName = "One address in two organizations takes one place")]
    [TestCase("", "+u1@a:1 +u2@a:1", 2, 0, true, TestName = "Two addresses take two places")]
    [TestCase("u1@a:1 u2@a:1", "u3@a:1", -1, -1, null, TestName = "No limit")]
    public void Missing(string seats, string changes, int maxEditors, int maxViewers, bool? missing) =>
        Map(seats).Missing(Seats(changes), maxEditors < 0 ? null : maxEditors, maxViewers < 0 ? null : maxViewers)
            .ShouldBe(missing);

    // The invitations being accepted are among the seats already
    [TestCase("u1@a:1 +u2@a:1", "+u2@a:1", null, 3, null, TestName = "A new account takes the place of its invitation")]
    [TestCase("u1@a:1 +u2@a:1", "+u2@a:1", "u2", 3, null, TestName = "An existing account takes the place of its invitation")]
    [TestCase("u1@a:1 u2@a:1 +u3@a:1", "+u3@a:1", null, 2, true, TestName = "The plan got smaller for the editors")]
    [TestCase("u1@a:1 u2@a:1 +u3@a:0", "+u3@a:0", null, 2, null, TestName = "A viewer is not judged by the editors")]
    [TestCase("u1@a:1 u2@b:0 +u3@a:1", "+u3@a:1", "u2", 2, true, TestName = "Who has another address counts as who accepts")]
    public void MissingToAccept(string seats, string accepted, string? userId, int maxEditors, bool? missing) =>
        Map(seats).MissingToAccept(Seats(accepted), userId, maxEditors, 1).ShouldBe(missing);
}

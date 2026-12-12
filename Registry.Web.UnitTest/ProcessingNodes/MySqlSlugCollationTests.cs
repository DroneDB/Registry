using System;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using NUnit.Framework;
using Registry.Web.Data.MySqlMigrations;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The statements that give a column the collation of <c>Organizations.Slug</c>: one helper for every migration with a
/// foreign key to a slug, parameterized by table, column and statement name. The migration of the report settings uses it and
/// runs the very statements it ran before the helper existed.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~MySqlSlugCollationTests"
/// </summary>
[TestFixture]
public class MySqlSlugCollationTests
{
    // The statements of the migration of the report settings as they were written in it
    private static readonly string[] ReportSettingsAsWritten =
    [
        @"SET @ors_match_slug := (SELECT CONCAT('ALTER TABLE `OrganizationReportSettings` MODIFY `OrganizationSlug` varchar(128) CHARACTER SET ',
       CHARACTER_SET_NAME, ' COLLATE ', COLLATION_NAME, ' NOT NULL')
  FROM information_schema.COLUMNS
  WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Organizations' AND COLUMN_NAME = 'Slug');".ReplaceLineEndings("\n"),
        "PREPARE ors_match_slug FROM @ors_match_slug;",
        "EXECUTE ors_match_slug;",
        "DEALLOCATE PREPARE ors_match_slug;"
    ];

    [Test]
    public void TheReportSettingsMigration_RunsTheStatementsItAlwaysRan()
    {
        Registry.Web.Data.MySqlMigrations.Migrations.AddOrganizationReportSettings.MatchSlugCollation
            .ShouldBe(ReportSettingsAsWritten);
        SlugCollation.MatchOrganizationSlug("OrganizationReportSettings", "OrganizationSlug", "ors_match_slug")
            .ShouldBe(ReportSettingsAsWritten);
    }

    [Test]
    public void TheStatements_AreBuiltFromTheTableTheColumnAndTheStatementName()
    {
        var statements = SlugCollation.MatchOrganizationSlug("OrganizationProcessingNodes", "OrgSlug", "opn_match_slug");

        statements.Length.ShouldBe(4);
        statements[0].ShouldStartWith("SET @opn_match_slug := (SELECT CONCAT('ALTER TABLE `OrganizationProcessingNodes` MODIFY `OrgSlug` varchar(128) CHARACTER SET ',");
        statements[0].ShouldContain("TABLE_NAME = 'Organizations' AND COLUMN_NAME = 'Slug'");
        statements.Skip(1).ShouldBe(["PREPARE opn_match_slug FROM @opn_match_slug;", "EXECUTE opn_match_slug;", "DEALLOCATE PREPARE opn_match_slug;"]);
        SlugCollation.MatchOrganizationSlug("T", "C", "s", length: 64)[0].ShouldContain("MODIFY `C` varchar(64)");
    }

    [Test]
    public void TheMigrationOfTheNodes_UsesTheHelper_ForItsOwnTableAndColumn()
    {
        Registry.Web.Data.MySqlMigrations.Migrations.AddUserProcessingNodes.MatchSlugCollation
            .ShouldBe(SlugCollation.MatchOrganizationSlug("OrganizationProcessingNodes", "OrgSlug", "opn_match_slug"));
    }

    // A script of the migrations is run by a person with the mysql client: every statement ends with its semicolon, and the
    // foreign key of the new table comes after the collation fix (a key added with the table is refused on a slug of another
    // collation)
    [Test]
    public void TheForeignKeyOfTheNodes_IsAddedAfterTheCollationOfItsColumnIsFixed()
    {
        var factory = new RegistryContextFactory();
        using var context = factory.CreateDbContext([]);
        var migrations = context.GetService<IMigrationsAssembly>();
        var type = migrations.Migrations.Single(m => m.Key.EndsWith("_AddUserProcessingNodes", StringComparison.Ordinal)).Value;
        var operations = migrations.CreateMigration(type, context.Database.ProviderName!).UpOperations;

        var table = operations.OfType<CreateTableOperation>().Single(t => t.Name == "OrganizationProcessingNodes");
        table.ForeignKeys.ShouldBeEmpty("the key is added after the collation of the column is fixed");
        var firstFix = operations.ToList().FindIndex(o => o is SqlOperation);
        var foreignKey = operations.ToList().FindIndex(o => o is AddForeignKeyOperation);
        firstFix.ShouldBeGreaterThan(operations.ToList().IndexOf(table));
        foreignKey.ShouldBeGreaterThan(firstFix);
        operations.OfType<SqlOperation>().ShouldAllBe(o => o.Sql.TrimEnd().EndsWith(';'));
    }

    [Test]
    public void TheTitleKey_IsABinaryCollationColumn_OnMySql()
    {
        using var context = new RegistryContextFactory().CreateDbContext([]);
        var column = context.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model
            .FindEntityType(typeof(Registry.Web.Data.Models.OrganizationProcessingNode))!
            .FindProperty(nameof(Registry.Web.Data.Models.OrganizationProcessingNode.TitleKey))!;

        column.GetCollation().ShouldBe("utf8mb4_bin");
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registry.Web.Data.MySqlMigrations.Migrations
{
    /// <summary>
    /// The report settings of an organization, one row per organization, deleted with it.
    /// <para>
    /// The key column takes the character set and collation of <c>Organizations.Slug</c>, read from the server when the
    /// migration runs, before the foreign key is added: a foreign key needs both columns to compare strings the same way,
    /// and a new column gets the default collation of its character set on that server, which is not always the one of a
    /// column made years before on an older server (a database made on MariaDB 10 has <c>utf8mb4_general_ci</c> slugs,
    /// and MariaDB 11.5 and later give a new utf8mb4 column <c>utf8mb4_uca1400_ai_ci</c>; MySQL 8 likewise gives
    /// <c>utf8mb4_0900_ai_ci</c> to a database made on 5.7). With the default the server refuses the table (errno 150,
    /// "Foreign key constraint is incorrectly formed") and the host stops at start-up.
    /// </para>
    /// </summary>
    public partial class AddOrganizationReportSettings : Migration
    {
        /// <summary>
        /// Gives <c>OrganizationReportSettings.OrganizationSlug</c> the character set and collation of
        /// <c>Organizations.Slug</c> in the current database. The statement is built from <c>information_schema</c> and run
        /// as a prepared statement, so a script of the migrations also works in the mysql client.
        /// </summary>
        public static readonly string[] MatchSlugCollation =
        [
            @"SET @ors_match_slug := (SELECT CONCAT('ALTER TABLE `OrganizationReportSettings` MODIFY `OrganizationSlug` varchar(128) CHARACTER SET ',
       CHARACTER_SET_NAME, ' COLLATE ', COLLATION_NAME, ' NOT NULL')
  FROM information_schema.COLUMNS
  WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Organizations' AND COLUMN_NAME = 'Slug');",
            "PREPARE ors_match_slug FROM @ors_match_slug;",
            "EXECUTE ors_match_slug;",
            "DEALLOCATE PREPARE ors_match_slug;"
        ];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OrganizationReportSettings",
                columns: table => new
                {
                    OrganizationSlug = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Templates = table.Column<string>(type: "longtext", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Schema = table.Column<string>(type: "longtext", nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Version = table.Column<int>(type: "int", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedBy = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationReportSettings", x => x.OrganizationSlug);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            foreach (var statement in MatchSlugCollation)
                migrationBuilder.Sql(statement);

            migrationBuilder.AddForeignKey(
                name: "FK_OrganizationReportSettings_Organizations_OrganizationSlug",
                table: "OrganizationReportSettings",
                column: "OrganizationSlug",
                principalTable: "Organizations",
                principalColumn: "Slug",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrganizationReportSettings");
        }
    }
}

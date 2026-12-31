using System;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registry.Web.Data.MySqlMigrations.Migrations
{
    /// <summary>
    /// The invitations to the organizations, deleted with them, and the log of the accounts. The organization column of
    /// the invitations takes the character set and collation of <c>Organizations.Slug</c> before its foreign key is
    /// added (<see cref="SlugCollation"/>).
    /// </summary>
    public partial class AddInvitationsAndActivity : Migration
    {
        /// <summary>
        /// Gives <c>OrganizationInvitations.OrganizationSlug</c> the character set and collation of
        /// <c>Organizations.Slug</c> in the current database (<see cref="SlugCollation"/>).
        /// </summary>
        public static readonly string[] MatchSlugCollation =
            SlugCollation.MatchOrganizationSlug("OrganizationInvitations", "OrganizationSlug", "inv_match_slug");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AccountActivities",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("MySql:ValueGenerationStrategy", MySqlValueGenerationStrategy.IdentityColumn),
                    OwnerId = table.Column<string>(type: "varchar(255)", maxLength: 255, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    AtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    ActorName = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Action = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Target = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    OrganizationSlug = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Details = table.Column<string>(type: "longtext", nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountActivities", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "OrganizationInvitations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                    OrganizationSlug = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Email = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false, collation: "utf8mb4_bin")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Permissions = table.Column<int>(type: "int", nullable: false),
                    TokenHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false, collation: "utf8mb4_bin")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    InvitedBy = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    SentAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    SendCount = table.Column<int>(type: "int", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationInvitations", x => x.Id);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            foreach (var statement in MatchSlugCollation)
                migrationBuilder.Sql(statement);

            migrationBuilder.CreateIndex(
                name: "IX_AccountActivities_OwnerId_AtUtc",
                table: "AccountActivities",
                columns: new[] { "OwnerId", "AtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_OrganizationSlug_Email",
                table: "OrganizationInvitations",
                columns: new[] { "OrganizationSlug", "Email" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationInvitations_TokenHash",
                table: "OrganizationInvitations",
                column: "TokenHash");

            migrationBuilder.AddForeignKey(
                name: "FK_OrganizationInvitations_Organizations_OrganizationSlug",
                table: "OrganizationInvitations",
                column: "OrganizationSlug",
                principalTable: "Organizations",
                principalColumn: "Slug",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccountActivities");

            migrationBuilder.DropTable(
                name: "OrganizationInvitations");
        }
    }
}

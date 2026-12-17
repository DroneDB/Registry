using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registry.Web.Data.MySqlMigrations.Migrations
{
    /// <summary>
    /// The nodes organizations add for photogrammetry and the tokens users store for the shared-token nodes of the
    /// configuration, and the record of the node on each task.
    /// <para>
    /// The organization column of the nodes takes the character set and collation of <c>Organizations.Slug</c>, read from the
    /// server when the migration runs, before the foreign key is added (<see cref="SlugCollation"/>: a new column gets the
    /// default collation of the server, which a foreign key to a slug made on an older server refuses).
    /// </para>
    /// </summary>
    public partial class AddUserProcessingNodes : Migration
    {
        /// <summary>
        /// Gives <c>OrganizationProcessingNodes.OrgSlug</c> the character set and collation of <c>Organizations.Slug</c> in
        /// the current database.
        /// </summary>
        public static readonly string[] MatchSlugCollation =
            SlugCollation.MatchOrganizationSlug("OrganizationProcessingNodes", "OrgSlug", "opn_match_slug");

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NodeHost",
                table: "JobIndices",
                type: "varchar(260)",
                maxLength: 260,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "NodeId",
                table: "JobIndices",
                type: "varchar(64)",
                maxLength: 64,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "NodeLabel",
                table: "JobIndices",
                type: "varchar(100)",
                maxLength: 100,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.AddColumn<string>(
                name: "NodeSource",
                table: "JobIndices",
                type: "varchar(16)",
                maxLength: 16,
                nullable: true)
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "OrganizationProcessingNodes",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "varchar(24)", maxLength: 24, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    OrgSlug = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Title = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    TitleKey = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false, collation: "utf8mb4_bin")
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Url = table.Column<string>(type: "varchar(400)", maxLength: 400, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ProtectedToken = table.Column<string>(type: "varchar(8192)", maxLength: 8192, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Provider = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    VerifiedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    VerifyError = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedBy = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedBy = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationProcessingNodes", x => x.NodeId);
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "UserNodeCredentials",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "varchar(128)", maxLength: 128, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ConfigNodeId = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    ProtectedToken = table.Column<string>(type: "varchar(8192)", maxLength: 8192, nullable: false)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    VerifiedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                    VerifyError = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: true)
                        .Annotation("MySql:CharSet", "utf8mb4"),
                    Version = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserNodeCredentials", x => new { x.UserId, x.ConfigNodeId });
                })
                .Annotation("MySql:CharSet", "utf8mb4");

            foreach (var statement in MatchSlugCollation)
                migrationBuilder.Sql(statement);

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationProcessingNodes_OrgSlug_TitleKey",
                table: "OrganizationProcessingNodes",
                columns: new[] { "OrgSlug", "TitleKey" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_OrganizationProcessingNodes_Organizations_OrgSlug",
                table: "OrganizationProcessingNodes",
                column: "OrgSlug",
                principalTable: "Organizations",
                principalColumn: "Slug",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrganizationProcessingNodes");

            migrationBuilder.DropTable(
                name: "UserNodeCredentials");

            migrationBuilder.DropColumn(
                name: "NodeHost",
                table: "JobIndices");

            migrationBuilder.DropColumn(
                name: "NodeId",
                table: "JobIndices");

            migrationBuilder.DropColumn(
                name: "NodeLabel",
                table: "JobIndices");

            migrationBuilder.DropColumn(
                name: "NodeSource",
                table: "JobIndices");
        }
    }
}

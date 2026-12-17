using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registry.Web.Data.SqliteMigrations.Migrations
{
    /// <summary>
    /// The nodes organizations add for photogrammetry and the tokens users store for the shared-token nodes of the
    /// configuration, and the record of the node on each task.
    /// </summary>
    public partial class AddUserProcessingNodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "NodeHost",
                table: "JobIndices",
                type: "TEXT",
                maxLength: 260,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NodeId",
                table: "JobIndices",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NodeLabel",
                table: "JobIndices",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NodeSource",
                table: "JobIndices",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OrganizationProcessingNodes",
                columns: table => new
                {
                    NodeId = table.Column<string>(type: "TEXT", maxLength: 24, nullable: false),
                    OrgSlug = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    TitleKey = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Url = table.Column<string>(type: "TEXT", maxLength: 400, nullable: false),
                    ProtectedToken = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: true),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    VerifiedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    VerifyError = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrganizationProcessingNodes", x => x.NodeId);
                    table.ForeignKey(
                        name: "FK_OrganizationProcessingNodes_Organizations_OrgSlug",
                        column: x => x.OrgSlug,
                        principalTable: "Organizations",
                        principalColumn: "Slug",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UserNodeCredentials",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ConfigNodeId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ProtectedToken = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    VerifiedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    VerifyError = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserNodeCredentials", x => new { x.UserId, x.ConfigNodeId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_OrganizationProcessingNodes_OrgSlug_TitleKey",
                table: "OrganizationProcessingNodes",
                columns: new[] { "OrgSlug", "TitleKey" },
                unique: true);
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

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registry.Web.Data.SqliteMigrations.Migrations
{
    /// <summary>
    /// The receipts of the uploads that carry a client id (<c>UploadReceipts</c>): their state and outcome, held by the
    /// request that runs the upload. They were kept in the distributed cache before, which a restart of Redis or an eviction
    /// emptied: a client that lost the answer of an upload then sent it again, and a second request with the same id could
    /// start while the first one ran. Receipts made before the upgrade are not carried over (they live for hours).
    /// </summary>
    public partial class AddUploadReceipts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "UploadReceipts",
                columns: table => new
                {
                    OrgSlug = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    DsSlug = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    UploadId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Results = table.Column<string>(type: "TEXT", nullable: true),
                    Status = table.Column<int>(type: "INTEGER", nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LeaseUntilUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UploadReceipts", x => new { x.OrgSlug, x.DsSlug, x.UploadId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_UploadReceipts_UpdatedAtUtc",
                table: "UploadReceipts",
                column: "UpdatedAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UploadReceipts");
        }
    }
}

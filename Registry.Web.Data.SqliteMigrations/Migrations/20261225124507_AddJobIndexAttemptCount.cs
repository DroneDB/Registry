using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Registry.Web.Data.SqliteMigrations.Migrations
{
    /// <inheritdoc />
    public partial class AddJobIndexAttemptCount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "AttemptCount",
                table: "JobIndices",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_JobIndices_CurrentState_ProcessingAtUtc",
                table: "JobIndices",
                columns: new[] { "CurrentState", "ProcessingAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_JobIndices_FailedAtUtc",
                table: "JobIndices",
                column: "FailedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_JobIndices_SucceededAtUtc",
                table: "JobIndices",
                column: "SucceededAtUtc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_JobIndices_CurrentState_ProcessingAtUtc",
                table: "JobIndices");

            migrationBuilder.DropIndex(
                name: "IX_JobIndices_FailedAtUtc",
                table: "JobIndices");

            migrationBuilder.DropIndex(
                name: "IX_JobIndices_SucceededAtUtc",
                table: "JobIndices");

            migrationBuilder.DropColumn(
                name: "AttemptCount",
                table: "JobIndices");
        }
    }
}

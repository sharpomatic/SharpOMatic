using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SharpOMatic.Engine.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class RunDiagnosticsCreatedIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Traces_Created",
                schema: "SharpOMatic",
                table: "Traces",
                column: "Created");

            migrationBuilder.CreateIndex(
                name: "IX_Runs_Created",
                schema: "SharpOMatic",
                table: "Runs",
                column: "Created");

            migrationBuilder.CreateIndex(
                name: "IX_Informations_Created",
                schema: "SharpOMatic",
                table: "Informations",
                column: "Created");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Traces_Created",
                schema: "SharpOMatic",
                table: "Traces");

            migrationBuilder.DropIndex(
                name: "IX_Runs_Created",
                schema: "SharpOMatic",
                table: "Runs");

            migrationBuilder.DropIndex(
                name: "IX_Informations_Created",
                schema: "SharpOMatic",
                table: "Informations");
        }
    }
}

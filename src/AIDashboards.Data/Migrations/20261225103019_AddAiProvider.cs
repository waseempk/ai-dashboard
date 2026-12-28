using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIDashboards.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAiProvider : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Active",
                table: "AiSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "AiSettings",
                type: "TEXT",
                nullable: false,
                defaultValue: "claude");

            // Whoever saved settings before this was using Claude.
            migrationBuilder.Sql("UPDATE AiSettings SET Active = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Active",
                table: "AiSettings");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "AiSettings");
        }
    }
}

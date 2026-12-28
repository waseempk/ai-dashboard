using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIDashboards.Data.Migrations
{
    /// <inheritdoc />
    public partial class ShareRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Cards shared before were shared with their records, and stay so. The app always writes a value for new ones.
            migrationBuilder.AddColumn<bool>(
                name: "WithRows",
                table: "CardPlaces",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "WithRows",
                table: "CardPlaces");
        }
    }
}

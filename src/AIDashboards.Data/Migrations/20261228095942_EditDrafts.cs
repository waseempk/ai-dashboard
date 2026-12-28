using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIDashboards.Data.Migrations
{
    /// <inheritdoc />
    public partial class EditDrafts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "DraftReviewJson",
                table: "Cards",
                type: "TEXT",
                nullable: true);

            // A card that was being edited was off every dashboard (state 0). Its approved version comes back.
            migrationBuilder.Sql("""
                UPDATE Cards SET State = 1, DraftReviewJson = ReviewJson
                WHERE State = 0 AND ReviewJson IS NOT NULL AND EXISTS
                    (SELECT 1 FROM CardVersion v WHERE v.CardId = Cards.Id AND v.ConfirmedUtc > '0001-01-02')
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DraftReviewJson",
                table: "Cards");
        }
    }
}

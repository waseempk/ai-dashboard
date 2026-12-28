using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIDashboards.Data.Migrations
{
    /// <inheritdoc />
    public partial class UsersAndSharing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The account that was already there is the administrator, and owns every card.
            migrationBuilder.AddColumn<int>(
                name: "OwnerId",
                table: "Cards",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<bool>(
                name: "Active",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<int>(
                name: "ConnectionId",
                table: "Users",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DisplayName",
                table: "Users",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "Role",
                table: "Users",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "SectionsJson",
                table: "Users",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "Stamp",
                table: "Users",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "UserName",
                table: "Users",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "CardPlaces",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CardId = table.Column<int>(type: "INTEGER", nullable: false),
                    UserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Section = table.Column<string>(type: "TEXT", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CardPlaces", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CardPlaces_Cards_CardId",
                        column: x => x.CardId,
                        principalTable: "Cards",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CardPlaces_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            // Only one account could exist before this.
            migrationBuilder.Sql("UPDATE Users SET UserName = 'admin', Role = 2, Active = 1, Stamp = lower(hex(randomblob(16)))");
            migrationBuilder.Sql(
                "UPDATE Users SET SectionsJson = COALESCE((SELECT SectionsJson FROM Connections WHERE SectionsJson NOT IN ('', '[]') LIMIT 1), '[]')");
            migrationBuilder.Sql(
                "INSERT INTO CardPlaces (CardId, UserId, Section, SortOrder) " +
                "SELECT c.Id, u.Id, c.Section, c.SortOrder FROM Cards c CROSS JOIN (SELECT Id FROM Users ORDER BY Id LIMIT 1) u");
            migrationBuilder.Sql("UPDATE Cards SET OwnerId = COALESCE((SELECT Id FROM Users ORDER BY Id LIMIT 1), 1)");

            migrationBuilder.DropColumn(
                name: "SectionsJson",
                table: "Connections");

            migrationBuilder.DropColumn(
                name: "Section",
                table: "Cards");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "Cards");

            migrationBuilder.CreateIndex(
                name: "IX_Users_UserName",
                table: "Users",
                column: "UserName",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CardPlaces_CardId",
                table: "CardPlaces",
                column: "CardId");

            migrationBuilder.CreateIndex(
                name: "IX_CardPlaces_UserId_CardId",
                table: "CardPlaces",
                columns: new[] { "UserId", "CardId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CardPlaces");

            migrationBuilder.DropIndex(
                name: "IX_Users_UserName",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "Active",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ConnectionId",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "DisplayName",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "Role",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "SectionsJson",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "Stamp",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "UserName",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "Cards");

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "Cards",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "SectionsJson",
                table: "Connections",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "Section",
                table: "Cards",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }
    }
}

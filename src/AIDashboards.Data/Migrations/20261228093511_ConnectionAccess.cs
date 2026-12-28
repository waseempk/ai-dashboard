using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AIDashboards.Data.Migrations
{
    /// <inheritdoc />
    public partial class ConnectionAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ConnectionAccess",
                columns: table => new
                {
                    UserId = table.Column<int>(type: "INTEGER", nullable: false),
                    ConnectionId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ConnectionAccess", x => new { x.UserId, x.ConnectionId });
                    table.ForeignKey(
                        name: "FK_ConnectionAccess_Connections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "Connections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ConnectionAccess_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ConnectionAccess_ConnectionId",
                table: "ConnectionAccess",
                column: "ConnectionId");

            // Nobody loses anything by upgrading: everyone who makes cards (role 1) keeps every database connected
            // now, and everyone else keeps the databases of the cards they own.
            migrationBuilder.Sql("""
                INSERT INTO ConnectionAccess (UserId, ConnectionId)
                SELECT u.Id, c.Id FROM Users u CROSS JOIN Connections c
                WHERE c.DbType <> 'sqlite' AND u.Role <> 2 AND (u.Role = 1 OR EXISTS
                    (SELECT 1 FROM Cards k WHERE k.OwnerId = u.Id AND k.ConnectionId = c.Id))
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ConnectionAccess");
        }
    }
}

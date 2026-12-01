using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Knowz.SelfHosted.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddVaultSyncItemState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "VaultSyncItemStates",
                columns: table => new
                {
                    VaultSyncLinkId = table.Column<Guid>(type: "uuid", nullable: false),
                    RemoteId = table.Column<Guid>(type: "uuid", nullable: false),
                    LocalId = table.Column<Guid>(type: "uuid", nullable: false),
                    LocalDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    RemoteDigest = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VaultSyncItemStates", x => new { x.VaultSyncLinkId, x.RemoteId });
                    table.ForeignKey(
                        name: "FK_VaultSyncItemStates_VaultSyncLinks_VaultSyncLinkId",
                        column: x => x.VaultSyncLinkId,
                        principalTable: "VaultSyncLinks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VaultSyncItemStates_VaultSyncLinkId_LocalId",
                table: "VaultSyncItemStates",
                columns: new[] { "VaultSyncLinkId", "LocalId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VaultSyncItemStates");
        }
    }
}

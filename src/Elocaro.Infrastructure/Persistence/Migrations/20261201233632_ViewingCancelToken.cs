using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elocaro.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201233632_ViewingCancelToken : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "cancel_token_hash",
            table: "viewing_slots",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_viewing_slots_cancel_token_hash",
            table: "viewing_slots",
            column: "cancel_token_hash",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_viewing_slots_cancel_token_hash",
            table: "viewing_slots");

        migrationBuilder.DropColumn(
            name: "cancel_token_hash",
            table: "viewing_slots");
    }
}

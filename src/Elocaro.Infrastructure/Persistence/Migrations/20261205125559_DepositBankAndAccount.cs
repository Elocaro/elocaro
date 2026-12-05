using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elocaro.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261205125559_DepositBankAndAccount : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "deposit_entry_id",
            table: "transaction_assignments",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "deposit_entry_id",
            table: "payments",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "transaction_id",
            table: "deposit_entries",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_payments_deposit_entry_id",
            table: "payments",
            column: "deposit_entry_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_payments_deposit_entry_id",
            table: "payments");

        migrationBuilder.DropColumn(
            name: "deposit_entry_id",
            table: "transaction_assignments");

        migrationBuilder.DropColumn(
            name: "deposit_entry_id",
            table: "payments");

        migrationBuilder.DropColumn(
            name: "transaction_id",
            table: "deposit_entries");
    }
}

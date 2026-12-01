using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elocaro.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201001043_ReturnedDirectDebits : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "charge_id",
            table: "transaction_assignments",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "reverses_payment_id",
            table: "payments",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_transaction_assignments_charge_id",
            table: "transaction_assignments",
            column: "charge_id");

        migrationBuilder.CreateIndex(
            name: "ix_payments_reverses_payment_id",
            table: "payments",
            column: "reverses_payment_id");

        migrationBuilder.AddForeignKey(
            name: "fk_transaction_assignments_charges_charge_id",
            table: "transaction_assignments",
            column: "charge_id",
            principalTable: "charges",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "fk_transaction_assignments_charges_charge_id",
            table: "transaction_assignments");

        migrationBuilder.DropIndex(
            name: "ix_transaction_assignments_charge_id",
            table: "transaction_assignments");

        migrationBuilder.DropIndex(
            name: "ix_payments_reverses_payment_id",
            table: "payments");

        migrationBuilder.DropColumn(
            name: "charge_id",
            table: "transaction_assignments");

        migrationBuilder.DropColumn(
            name: "reverses_payment_id",
            table: "payments");
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elocaro.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261130233525_PrepaymentSettlement : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateOnly>(
            name: "period_from",
            table: "charges",
            type: "date",
            nullable: true);

        migrationBuilder.AddColumn<DateOnly>(
            name: "period_to",
            table: "charges",
            type: "date",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "statement_id",
            table: "charges",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_charges_statement_id",
            table: "charges",
            column: "statement_id");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_charges_statement_id",
            table: "charges");

        migrationBuilder.DropColumn(
            name: "period_from",
            table: "charges");

        migrationBuilder.DropColumn(
            name: "period_to",
            table: "charges");

        migrationBuilder.DropColumn(
            name: "statement_id",
            table: "charges");
    }
}

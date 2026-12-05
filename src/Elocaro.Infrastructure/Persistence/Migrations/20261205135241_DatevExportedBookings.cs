using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elocaro.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261205135241_DatevExportedBookings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "account",
            table: "datev_exported_items",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "account_key",
            table: "datev_exported_items",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "amount",
            table: "datev_exported_items",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "counter_account",
            table: "datev_exported_items",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<DateOnly>(
            name: "date",
            table: "datev_exported_items",
            type: "date",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "debit",
            table: "datev_exported_items",
            type: "boolean",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "document_number",
            table: "datev_exported_items",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "text",
            table: "datev_exported_items",
            type: "text",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "account",
            table: "datev_exported_items");

        migrationBuilder.DropColumn(
            name: "account_key",
            table: "datev_exported_items");

        migrationBuilder.DropColumn(
            name: "amount",
            table: "datev_exported_items");

        migrationBuilder.DropColumn(
            name: "counter_account",
            table: "datev_exported_items");

        migrationBuilder.DropColumn(
            name: "date",
            table: "datev_exported_items");

        migrationBuilder.DropColumn(
            name: "debit",
            table: "datev_exported_items");

        migrationBuilder.DropColumn(
            name: "document_number",
            table: "datev_exported_items");

        migrationBuilder.DropColumn(
            name: "text",
            table: "datev_exported_items");
    }
}

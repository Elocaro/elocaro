using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Elocaro.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261201235827_HeatingSettingsValidFrom : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_heating_settings_property_id",
            table: "heating_settings");

        migrationBuilder.AddColumn<DateOnly>(
            name: "valid_from",
            table: "heating_settings",
            type: "date",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ix_heating_settings_property_id_valid_from",
            table: "heating_settings",
            columns: new[] { "property_id", "valid_from" },
            unique: true,
            filter: "NOT deleted")
            .Annotation("Npgsql:NullsDistinct", false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ix_heating_settings_property_id_valid_from",
            table: "heating_settings");

        migrationBuilder.DropColumn(
            name: "valid_from",
            table: "heating_settings");

        migrationBuilder.CreateIndex(
            name: "ix_heating_settings_property_id",
            table: "heating_settings",
            column: "property_id",
            unique: true,
            filter: "NOT deleted");
    }
}

using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RudhraLekha.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261228181902_AddProductStock : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateOnly>(
            name: "OpeningAsOf",
            table: "Products",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "OpeningQuantity",
            table: "Products",
            type: "TEXT",
            precision: 18,
            scale: 3,
            nullable: false,
            defaultValue: 0m);

        migrationBuilder.AddColumn<decimal>(
            name: "OpeningRate",
            table: "Products",
            type: "TEXT",
            precision: 18,
            scale: 2,
            nullable: false,
            defaultValue: 0m);

        migrationBuilder.AddColumn<bool>(
            name: "TrackStock",
            table: "Products",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "OpeningAsOf",
            table: "Products");

        migrationBuilder.DropColumn(
            name: "OpeningQuantity",
            table: "Products");

        migrationBuilder.DropColumn(
            name: "OpeningRate",
            table: "Products");

        migrationBuilder.DropColumn(
            name: "TrackStock",
            table: "Products");
    }
}

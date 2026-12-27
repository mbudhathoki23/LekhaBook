using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RudhraLekha.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261227171126_AddRegisteredTax : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>(
            name: "RegisteredTax",
            table: "Invoices",
            type: "TEXT",
            precision: 18,
            scale: 2,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "RegisteredTax",
            table: "Invoices");
    }
}

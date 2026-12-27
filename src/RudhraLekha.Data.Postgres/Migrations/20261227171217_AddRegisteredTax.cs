using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RudhraLekha.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261227171217_AddRegisteredTax : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>(
            name: "RegisteredTax",
            table: "Invoices",
            type: "numeric(18,2)",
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

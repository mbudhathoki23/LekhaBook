using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RudhraLekha.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261229050248_IndexInvoiceLineProduct : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_InvoiceLines_ProductId",
            table: "InvoiceLines",
            column: "ProductId");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_InvoiceLines_ProductId",
            table: "InvoiceLines");
    }
}

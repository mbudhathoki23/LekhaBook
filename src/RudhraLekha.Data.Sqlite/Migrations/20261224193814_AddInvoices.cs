using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RudhraLekha.Data.Sqlite.Migrations;

/// <inheritdoc />
public partial class _20261224193814_AddInvoices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "InvoiceId",
            table: "Transactions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "VatRate",
            table: "Companies",
            type: "TEXT",
            precision: 18,
            scale: 2,
            nullable: false,
            defaultValue: 13m);

        migrationBuilder.AddColumn<bool>(
            name: "VatRegistered",
            table: "Companies",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<Guid>(
            name: "InvoiceId",
            table: "Attachments",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Role",
            table: "Accounts",
            type: "TEXT",
            maxLength: 32,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Invoices",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Number = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                FiscalYear = table.Column<int>(type: "INTEGER", nullable: true),
                Sequence = table.Column<int>(type: "INTEGER", nullable: true),
                Date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                DueDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                PartyId = table.Column<Guid>(type: "TEXT", nullable: false),
                PartyName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                PartyAddress = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                PartyPan = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                SupplierBillNo = table.Column<string>(type: "TEXT", maxLength: 40, nullable: true),
                Remarks = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                DiscountType = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                DiscountValue = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                Subtotal = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                DiscountAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                TaxableAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                ExemptAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                TaxAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                Total = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                TaxClaimable = table.Column<bool>(type: "INTEGER", nullable: false),
                Status = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                SourceInvoiceId = table.Column<Guid>(type: "TEXT", nullable: true),
                CompanyId = table.Column<Guid>(type: "TEXT", nullable: false),
                Version = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                CreatedBy = table.Column<Guid>(type: "TEXT", nullable: true),
                UpdatedBy = table.Column<Guid>(type: "TEXT", nullable: true),
                UpdatedOnDevice = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Invoices", x => x.Id);
                table.ForeignKey(
                    name: "FK_Invoices_Accounts_PartyId",
                    column: x => x.PartyId,
                    principalTable: "Accounts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_Invoices_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "Products",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Unit = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                SaleRate = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                PurchaseRate = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                Taxable = table.Column<bool>(type: "INTEGER", nullable: false),
                IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                CompanyId = table.Column<Guid>(type: "TEXT", nullable: false),
                Version = table.Column<long>(type: "INTEGER", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                CreatedBy = table.Column<Guid>(type: "TEXT", nullable: true),
                UpdatedBy = table.Column<Guid>(type: "TEXT", nullable: true),
                UpdatedOnDevice = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                IsDeleted = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Products", x => x.Id);
                table.ForeignKey(
                    name: "FK_Products_Companies_CompanyId",
                    column: x => x.CompanyId,
                    principalTable: "Companies",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "InvoiceLines",
            columns: table => new
            {
                InvoiceId = table.Column<Guid>(type: "TEXT", nullable: false),
                LineNo = table.Column<int>(type: "INTEGER", nullable: false),
                ProductId = table.Column<Guid>(type: "TEXT", nullable: true),
                Description = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                Quantity = table.Column<decimal>(type: "TEXT", precision: 18, scale: 3, nullable: false),
                Unit = table.Column<string>(type: "TEXT", maxLength: 20, nullable: true),
                Rate = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                DiscountType = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                DiscountValue = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                Taxable = table.Column<bool>(type: "INTEGER", nullable: false),
                TaxRate = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                Gross = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                DiscountAmount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                Net = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false),
                BillDiscount = table.Column<decimal>(type: "TEXT", precision: 18, scale: 2, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InvoiceLines", x => new { x.InvoiceId, x.LineNo });
                table.ForeignKey(
                    name: "FK_InvoiceLines_Invoices_InvoiceId",
                    column: x => x.InvoiceId,
                    principalTable: "Invoices",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Transactions_InvoiceId",
            table: "Transactions",
            column: "InvoiceId");

        migrationBuilder.CreateIndex(
            name: "IX_Attachments_InvoiceId",
            table: "Attachments",
            column: "InvoiceId");

        migrationBuilder.CreateIndex(
            name: "IX_Invoices_CompanyId_Kind_Date",
            table: "Invoices",
            columns: new[] { "CompanyId", "Kind", "Date" });

        migrationBuilder.CreateIndex(
            name: "IX_Invoices_CompanyId_SourceInvoiceId",
            table: "Invoices",
            columns: new[] { "CompanyId", "SourceInvoiceId" });

        migrationBuilder.CreateIndex(
            name: "IX_Invoices_CompanyId_Version",
            table: "Invoices",
            columns: new[] { "CompanyId", "Version" });

        migrationBuilder.CreateIndex(
            name: "IX_Invoices_PartyId",
            table: "Invoices",
            column: "PartyId");

        migrationBuilder.CreateIndex(
            name: "IX_Products_CompanyId_Version",
            table: "Products",
            columns: new[] { "CompanyId", "Version" });

        migrationBuilder.AddForeignKey(
            name: "FK_Attachments_Invoices_InvoiceId",
            table: "Attachments",
            column: "InvoiceId",
            principalTable: "Invoices",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_Transactions_Invoices_InvoiceId",
            table: "Transactions",
            column: "InvoiceId",
            principalTable: "Invoices",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_Attachments_Invoices_InvoiceId",
            table: "Attachments");

        migrationBuilder.DropForeignKey(
            name: "FK_Transactions_Invoices_InvoiceId",
            table: "Transactions");

        migrationBuilder.DropTable(
            name: "InvoiceLines");

        migrationBuilder.DropTable(
            name: "Products");

        migrationBuilder.DropTable(
            name: "Invoices");

        migrationBuilder.DropIndex(
            name: "IX_Transactions_InvoiceId",
            table: "Transactions");

        migrationBuilder.DropIndex(
            name: "IX_Attachments_InvoiceId",
            table: "Attachments");

        migrationBuilder.DropColumn(
            name: "InvoiceId",
            table: "Transactions");

        migrationBuilder.DropColumn(
            name: "VatRate",
            table: "Companies");

        migrationBuilder.DropColumn(
            name: "VatRegistered",
            table: "Companies");

        migrationBuilder.DropColumn(
            name: "InvoiceId",
            table: "Attachments");

        migrationBuilder.DropColumn(
            name: "Role",
            table: "Accounts");
    }
}

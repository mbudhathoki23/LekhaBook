using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RudhraLekha.Data.Postgres.Migrations;

/// <inheritdoc />
public partial class _20261224193810_AddInvoices : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "InvoiceId",
            table: "Transactions",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<decimal>(
            name: "VatRate",
            table: "Companies",
            type: "numeric(18,2)",
            precision: 18,
            scale: 2,
            nullable: false,
            defaultValue: 13m);

        migrationBuilder.AddColumn<bool>(
            name: "VatRegistered",
            table: "Companies",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<Guid>(
            name: "InvoiceId",
            table: "Attachments",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Role",
            table: "Accounts",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "Invoices",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                Number = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                FiscalYear = table.Column<int>(type: "integer", nullable: true),
                Sequence = table.Column<int>(type: "integer", nullable: true),
                Date = table.Column<DateOnly>(type: "date", nullable: false),
                DueDate = table.Column<DateOnly>(type: "date", nullable: true),
                PartyId = table.Column<Guid>(type: "uuid", nullable: false),
                PartyName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                PartyAddress = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                PartyPan = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                SupplierBillNo = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                Remarks = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                DiscountType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DiscountValue = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                Subtotal = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                DiscountAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                TaxableAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                ExemptAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                TaxAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                Total = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                TaxClaimable = table.Column<bool>(type: "boolean", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                SourceInvoiceId = table.Column<Guid>(type: "uuid", nullable: true),
                CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                UpdatedOnDevice = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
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
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                SaleRate = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                PurchaseRate = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                Taxable = table.Column<bool>(type: "boolean", nullable: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                CompanyId = table.Column<Guid>(type: "uuid", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                UpdatedBy = table.Column<Guid>(type: "uuid", nullable: true),
                UpdatedOnDevice = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                IsDeleted = table.Column<bool>(type: "boolean", nullable: false)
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
                InvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                LineNo = table.Column<int>(type: "integer", nullable: false),
                ProductId = table.Column<Guid>(type: "uuid", nullable: true),
                Description = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                Quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                Unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                Rate = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                DiscountType = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                DiscountValue = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                Taxable = table.Column<bool>(type: "boolean", nullable: false),
                TaxRate = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                Gross = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                DiscountAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                Net = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                BillDiscount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false)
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
            name: "IX_Invoices_CompanyId_Kind_FiscalYear_Sequence",
            table: "Invoices",
            columns: new[] { "CompanyId", "Kind", "FiscalYear", "Sequence" },
            unique: true);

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

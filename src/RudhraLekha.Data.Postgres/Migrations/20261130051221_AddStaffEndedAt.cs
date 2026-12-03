using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RudhraLekha.Data.Postgres.Migrations
{
    /// <inheritdoc />
    public partial class AddStaffEndedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "StaffEndedAtUtc",
                table: "Subscriptions",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StaffEndedAtUtc",
                table: "Subscriptions");
        }
    }
}

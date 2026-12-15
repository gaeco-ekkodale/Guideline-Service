using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gaeco.Guideline.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "archived_at",
                table: "guideline",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "archived_from",
                table: "guideline",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "owner",
                table: "guideline",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "admin");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "archived_at",
                table: "guideline");

            migrationBuilder.DropColumn(
                name: "archived_from",
                table: "guideline");

            migrationBuilder.DropColumn(
                name: "owner",
                table: "guideline");
        }
    }
}

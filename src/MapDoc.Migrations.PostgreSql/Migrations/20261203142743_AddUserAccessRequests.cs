using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MapDoc.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class AddUserAccessRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AccessRequestNote",
                table: "Users",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AccessRequestedAtUtc",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AccessReviewedAtUtc",
                table: "Users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AccessReviewedBy",
                table: "Users",
                type: "character varying(320)",
                maxLength: 320,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AccessStatus",
                table: "Users",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_Users_AccessStatus",
                table: "Users",
                column: "AccessStatus");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Users_AccessStatus",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AccessRequestNote",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AccessRequestedAtUtc",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AccessReviewedAtUtc",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AccessReviewedBy",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AccessStatus",
                table: "Users");
        }
    }
}

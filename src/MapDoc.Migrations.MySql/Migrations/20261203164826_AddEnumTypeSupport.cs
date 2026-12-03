using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MapDoc.Migrations.MySql.Migrations
{
    /// <inheritdoc />
    public partial class AddEnumTypeSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "EnumMembers",
                table: "Types",
                type: "longtext",
                nullable: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsFlagsEnum",
                table: "Types",
                type: "tinyint(1)",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "Kind",
                table: "Types",
                type: "int",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EnumMembers",
                table: "Types");

            migrationBuilder.DropColumn(
                name: "IsFlagsEnum",
                table: "Types");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "Types");
        }
    }
}

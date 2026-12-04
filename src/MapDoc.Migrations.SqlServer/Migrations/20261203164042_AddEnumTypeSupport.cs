using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MapDoc.Migrations.SqlServer.Migrations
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
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "IsFlagsEnum",
                table: "Types",
                type: "bit",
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

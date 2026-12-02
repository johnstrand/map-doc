using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MapDoc.Migrations.MySql.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterDatabase()
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "Functoids",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    PresetKey = table.Column<string>(type: "varchar(120)", maxLength: 120, nullable: true),
                    IsPreset = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    Name = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Category = table.Column<int>(type: "int", nullable: false),
                    Symbol = table.Column<string>(type: "varchar(24)", maxLength: 24, nullable: false),
                    Description = table.Column<string>(type: "varchar(4000)", maxLength: 4000, nullable: false),
                    Inputs = table.Column<string>(type: "longtext", nullable: false),
                    IsVariadic = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    VariadicInputName = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false),
                    VariadicInputType = table.Column<string>(type: "longtext", nullable: true),
                    OutputType = table.Column<string>(type: "longtext", nullable: false),
                    OutputInference = table.Column<int>(type: "int", nullable: false),
                    OutputInferencePinIndex = table.Column<int>(type: "int", nullable: false),
                    AggregatesRepeatingInput = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    ConfigParams = table.Column<string>(type: "longtext", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Functoids", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "Types",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    Name = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Namespace = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Tags = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    Description = table.Column<string>(type: "varchar(4000)", maxLength: 4000, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Types", x => x.Id);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "Mappings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    Name = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Namespace = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Tags = table.Column<string>(type: "varchar(500)", maxLength: 500, nullable: false),
                    Description = table.Column<string>(type: "varchar(4000)", maxLength: 4000, nullable: false),
                    SourceTypeId = table.Column<Guid>(type: "char(36)", nullable: false),
                    TargetTypeId = table.Column<Guid>(type: "char(36)", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Mappings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Mappings_Types_SourceTypeId",
                        column: x => x.SourceTypeId,
                        principalTable: "Types",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_Mappings_Types_TargetTypeId",
                        column: x => x.TargetTypeId,
                        principalTable: "Types",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "Properties",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    OwnerTypeId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Name = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: false),
                    Description = table.Column<string>(type: "varchar(2000)", maxLength: 2000, nullable: false),
                    Type = table.Column<string>(type: "longtext", nullable: false),
                    ReferencedTypeId = table.Column<Guid>(type: "char(36)", nullable: true),
                    IsNullable = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    IsOptional = table.Column<bool>(type: "tinyint(1)", nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Properties", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Properties_Types_OwnerTypeId",
                        column: x => x.OwnerTypeId,
                        principalTable: "Types",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Properties_Types_ReferencedTypeId",
                        column: x => x.ReferencedTypeId,
                        principalTable: "Types",
                        principalColumn: "Id");
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "MappingGridPages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    MappingId = table.Column<Guid>(type: "char(36)", nullable: false),
                    Name = table.Column<string>(type: "varchar(150)", maxLength: 150, nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MappingGridPages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MappingGridPages_Mappings_MappingId",
                        column: x => x.MappingId,
                        principalTable: "Mappings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "MappingFunctoidInstances",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    GridPageId = table.Column<Guid>(type: "char(36)", nullable: false),
                    FunctoidDefinitionId = table.Column<Guid>(type: "char(36)", nullable: false),
                    X = table.Column<double>(type: "double", nullable: false),
                    Y = table.Column<double>(type: "double", nullable: false),
                    Comment = table.Column<string>(type: "varchar(4000)", maxLength: 4000, nullable: false),
                    LabelOverride = table.Column<string>(type: "varchar(200)", maxLength: 200, nullable: true),
                    ConfigValues = table.Column<string>(type: "longtext", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MappingFunctoidInstances", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MappingFunctoidInstances_Functoids_FunctoidDefinitionId",
                        column: x => x.FunctoidDefinitionId,
                        principalTable: "Functoids",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MappingFunctoidInstances_MappingGridPages_GridPageId",
                        column: x => x.GridPageId,
                        principalTable: "MappingGridPages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateTable(
                name: "MappingLinks",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "char(36)", nullable: false),
                    GridPageId = table.Column<Guid>(type: "char(36)", nullable: false),
                    SourcePropertyPath = table.Column<string>(type: "varchar(1500)", maxLength: 1500, nullable: true),
                    SourceFunctoidInstanceId = table.Column<Guid>(type: "char(36)", nullable: true),
                    TargetPropertyPath = table.Column<string>(type: "varchar(1500)", maxLength: 1500, nullable: true),
                    TargetFunctoidInstanceId = table.Column<Guid>(type: "char(36)", nullable: true),
                    TargetInputIndex = table.Column<int>(type: "int", nullable: true),
                    Comment = table.Column<string>(type: "varchar(4000)", maxLength: 4000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MappingLinks", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MappingLinks_MappingFunctoidInstances_SourceFunctoidInstance~",
                        column: x => x.SourceFunctoidInstanceId,
                        principalTable: "MappingFunctoidInstances",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_MappingLinks_MappingFunctoidInstances_TargetFunctoidInstance~",
                        column: x => x.TargetFunctoidInstanceId,
                        principalTable: "MappingFunctoidInstances",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_MappingLinks_MappingGridPages_GridPageId",
                        column: x => x.GridPageId,
                        principalTable: "MappingGridPages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("MySQL:Charset", "utf8mb4");

            migrationBuilder.CreateIndex(
                name: "IX_Functoids_Category_Name",
                table: "Functoids",
                columns: new[] { "Category", "Name" });

            migrationBuilder.CreateIndex(
                name: "IX_Functoids_PresetKey",
                table: "Functoids",
                column: "PresetKey");

            migrationBuilder.CreateIndex(
                name: "IX_MappingFunctoidInstances_FunctoidDefinitionId",
                table: "MappingFunctoidInstances",
                column: "FunctoidDefinitionId");

            migrationBuilder.CreateIndex(
                name: "IX_MappingFunctoidInstances_GridPageId",
                table: "MappingFunctoidInstances",
                column: "GridPageId");

            migrationBuilder.CreateIndex(
                name: "IX_MappingGridPages_MappingId",
                table: "MappingGridPages",
                column: "MappingId");

            migrationBuilder.CreateIndex(
                name: "IX_MappingLinks_GridPageId",
                table: "MappingLinks",
                column: "GridPageId");

            migrationBuilder.CreateIndex(
                name: "IX_MappingLinks_SourceFunctoidInstanceId",
                table: "MappingLinks",
                column: "SourceFunctoidInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_MappingLinks_TargetFunctoidInstanceId",
                table: "MappingLinks",
                column: "TargetFunctoidInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_Mappings_SourceTypeId",
                table: "Mappings",
                column: "SourceTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_Mappings_TargetTypeId",
                table: "Mappings",
                column: "TargetTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_Properties_OwnerTypeId",
                table: "Properties",
                column: "OwnerTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_Properties_ReferencedTypeId",
                table: "Properties",
                column: "ReferencedTypeId");

            migrationBuilder.CreateIndex(
                name: "IX_Types_Namespace_Name",
                table: "Types",
                columns: new[] { "Namespace", "Name" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MappingLinks");

            migrationBuilder.DropTable(
                name: "Properties");

            migrationBuilder.DropTable(
                name: "MappingFunctoidInstances");

            migrationBuilder.DropTable(
                name: "Functoids");

            migrationBuilder.DropTable(
                name: "MappingGridPages");

            migrationBuilder.DropTable(
                name: "Mappings");

            migrationBuilder.DropTable(
                name: "Types");
        }
    }
}

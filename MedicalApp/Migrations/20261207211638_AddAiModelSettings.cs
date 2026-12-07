using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MedicalApp.Migrations
{
    /// <inheritdoc />
    public partial class AddAiModelSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiModelSettingHistory",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ChangedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    ChangedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Action = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    MainModel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    FallbackModel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    SecondaryFallbackModel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    BlockedModels = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ThinkingLevel = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    TimeoutSeconds = table.Column<int>(type: "int", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiModelSettingHistory", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AiModelSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    MainModel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    FallbackModel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    SecondaryFallbackModel = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: true),
                    BlockedModels = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: true),
                    ThinkingLevel = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: true),
                    TimeoutSeconds = table.Column<int>(type: "int", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiModelSettings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AiModelSettingHistory_ChangedAt",
                table: "AiModelSettingHistory",
                column: "ChangedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiModelSettingHistory");

            migrationBuilder.DropTable(
                name: "AiModelSettings");
        }
    }
}

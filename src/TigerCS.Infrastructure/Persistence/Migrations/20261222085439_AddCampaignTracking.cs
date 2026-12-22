using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace TigerCS.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCampaignTracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CampaignCompanies",
                columns: table => new
                {
                    CampaignCompanyId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    TicketCompany = table.Column<byte>(type: "tinyint", nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CampaignCompanies", x => x.CampaignCompanyId);
                });

            migrationBuilder.CreateTable(
                name: "CampaignCompanyAccess",
                columns: table => new
                {
                    CampaignCompanyAccessId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    EmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CampaignCompanyId = table.Column<int>(type: "int", nullable: false),
                    GrantedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    GrantedByEmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CampaignCompanyAccess", x => x.CampaignCompanyAccessId);
                    table.ForeignKey(
                        name: "FK_CampaignCompanyAccess_CampaignCompanies_CampaignCompanyId",
                        column: x => x.CampaignCompanyId,
                        principalTable: "CampaignCompanies",
                        principalColumn: "CampaignCompanyId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CampaignCompanyAccess_Employees_EmployeeId",
                        column: x => x.EmployeeId,
                        principalTable: "Employees",
                        principalColumn: "EmployeeId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GenesysCampaigns",
                columns: table => new
                {
                    GenesysCampaignRecordId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    GenesysCampaignId = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Channel = table.Column<byte>(type: "tinyint", nullable: false),
                    DivisionName = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Status = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: true),
                    CampaignCompanyId = table.Column<int>(type: "int", nullable: true),
                    Emirate = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
                    DepartmentId = table.Column<int>(type: "int", nullable: true),
                    FirstDiscoveredAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastSeenAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    IsMissingFromGenesys = table.Column<bool>(type: "bit", nullable: false),
                    MappedByEmployeeId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    MappedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GenesysCampaigns", x => x.GenesysCampaignRecordId);
                    table.ForeignKey(
                        name: "FK_GenesysCampaigns_CampaignCompanies_CampaignCompanyId",
                        column: x => x.CampaignCompanyId,
                        principalTable: "CampaignCompanies",
                        principalColumn: "CampaignCompanyId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_GenesysCampaigns_Departments_DepartmentId",
                        column: x => x.DepartmentId,
                        principalTable: "Departments",
                        principalColumn: "DepartmentId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                table: "CampaignCompanies",
                columns: new[] { "CampaignCompanyId", "IsActive", "Name", "TicketCompany" },
                values: new object[,]
                {
                    { 1, true, "Tiger Properties", (byte)1 },
                    { 2, true, "Tasleeh", (byte)2 },
                    { 3, true, "Sabeel", (byte)3 },
                    { 4, true, "Hirmas", (byte)4 },
                    { 5, true, "Holiday Homes", null },
                    { 6, true, "Samaya", null }
                });

            migrationBuilder.CreateIndex(
                name: "IX_CampaignCompanies_Name",
                table: "CampaignCompanies",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CampaignCompanyAccess_CampaignCompanyId",
                table: "CampaignCompanyAccess",
                column: "CampaignCompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_CampaignCompanyAccess_EmployeeId_CampaignCompanyId",
                table: "CampaignCompanyAccess",
                columns: new[] { "EmployeeId", "CampaignCompanyId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_GenesysCampaigns_CampaignCompanyId",
                table: "GenesysCampaigns",
                column: "CampaignCompanyId");

            migrationBuilder.CreateIndex(
                name: "IX_GenesysCampaigns_DepartmentId",
                table: "GenesysCampaigns",
                column: "DepartmentId");

            migrationBuilder.CreateIndex(
                name: "IX_GenesysCampaigns_GenesysCampaignId",
                table: "GenesysCampaigns",
                column: "GenesysCampaignId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CampaignCompanyAccess");

            migrationBuilder.DropTable(
                name: "GenesysCampaigns");

            migrationBuilder.DropTable(
                name: "CampaignCompanies");
        }
    }
}

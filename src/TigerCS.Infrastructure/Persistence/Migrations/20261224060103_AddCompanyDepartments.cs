using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TigerCS.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddCompanyDepartments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CompanyDepartments",
                columns: table => new
                {
                    CompanyDepartmentId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    CampaignCompanyId = table.Column<int>(type: "int", nullable: false),
                    DepartmentId = table.Column<int>(type: "int", nullable: false),
                    RequiresTicketCompany = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CompanyDepartments", x => x.CompanyDepartmentId);
                    table.ForeignKey(
                        name: "FK_CompanyDepartments_CampaignCompanies_CampaignCompanyId",
                        column: x => x.CampaignCompanyId,
                        principalTable: "CampaignCompanies",
                        principalColumn: "CampaignCompanyId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CompanyDepartments_Departments_DepartmentId",
                        column: x => x.DepartmentId,
                        principalTable: "Departments",
                        principalColumn: "DepartmentId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "UX_CompanyDepartments_CompanyDepartment",
                table: "CompanyDepartments",
                columns: new[] { "CampaignCompanyId", "DepartmentId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_CompanyDepartments_WholeDepartment",
                table: "CompanyDepartments",
                column: "DepartmentId",
                unique: true,
                filter: "[RequiresTicketCompany] = 0");

            // Initial configuration from the departments that already exist: configuration rows only, no ticket is read or changed.
            // TicketCompany: 1 Tiger Properties, 2 Tasleeh, 3 Sabeel, 4 Hirmas. LCS is shared, so it needs the company recorded on the ticket.
            migrationBuilder.Sql(
                """
                INSERT INTO [CompanyDepartments] ([CampaignCompanyId], [DepartmentId], [RequiresTicketCompany])
                SELECT c.[CampaignCompanyId], d.[DepartmentId], m.[Shared]
                FROM (VALUES (1, N'CS', 0), (1, N'COL', 0), (1, N'REG', 0), (1, N'HO', 0), (1, N'CC', 0), (1, N'ACC', 0),
                             (2, N'FM', 0), (3, N'LCS', 1), (4, N'LCS', 1)) AS m([TicketCompany], [Code], [Shared])
                INNER JOIN [CampaignCompanies] c ON c.[TicketCompany] = m.[TicketCompany]
                INNER JOIN [Departments] d ON UPPER(LTRIM(RTRIM(d.[Code]))) = m.[Code];
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CompanyDepartments");
        }
    }
}

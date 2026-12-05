using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TigerCS.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTicketCompany : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "Company",
                table: "Tickets",
                type: "tinyint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Tickets_Company",
                table: "Tickets",
                column: "Company");

            // Historical tickets: the company follows the department the ticket ORIGINATED in (a later transfer never changes it), by department code only -
            // no CRM, project or customer data. CS and COL -> Tiger Properties (1), FM -> Tasleeh (2). Leasing (LCS) is deliberately left NULL (Unclassified):
            // its location was never recorded, so no company is guessed; an authorized user confirms it from the ticket. Idempotent: only rows still NULL.
            // EXEC: in the idempotent script the ALTER and this statement share one batch, so a plain reference to the new column would fail to compile ("Invalid column name").
            migrationBuilder.Sql(
                "EXEC(N'UPDATE t SET t.Company = CASE UPPER(LTRIM(RTRIM(d.Code))) WHEN ''CS'' THEN 1 WHEN ''COL'' THEN 1 WHEN ''FM'' THEN 2 END "
                + "FROM Tickets t INNER JOIN Departments d ON d.DepartmentId = t.OriginatingDepartmentId "
                + "WHERE t.Company IS NULL AND UPPER(LTRIM(RTRIM(d.Code))) IN (''CS'', ''COL'', ''FM'')');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Tickets_Company",
                table: "Tickets");

            migrationBuilder.DropColumn(
                name: "Company",
                table: "Tickets");
        }
    }
}

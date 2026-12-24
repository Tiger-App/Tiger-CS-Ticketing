using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TigerCS.Domain.Modules.CampaignTracking;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Infrastructure.Modules.ManagementDashboard;

public class CompanyDepartmentConfiguration : IEntityTypeConfiguration<CompanyDepartment>
{
    public void Configure(EntityTypeBuilder<CompanyDepartment> builder)
    {
        builder.ToTable("CompanyDepartments");
        builder.HasKey(u => u.CompanyDepartmentId);
        builder.HasIndex(u => new { u.CampaignCompanyId, u.DepartmentId }).IsUnique()
            .HasDatabaseName("UX_CompanyDepartments_CompanyDepartment");
        // A department that belongs wholly to a company belongs to one company only.
        builder.HasIndex(u => u.DepartmentId).IsUnique().HasFilter("[RequiresTicketCompany] = 0")
            .HasDatabaseName("UX_CompanyDepartments_WholeDepartment");
        builder.HasOne<CampaignCompany>().WithMany().HasForeignKey(u => u.CampaignCompanyId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Department>().WithMany().HasForeignKey(u => u.DepartmentId).OnDelete(DeleteBehavior.Restrict);
    }
}

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TigerCS.Domain.Modules.CampaignTracking;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.Ticketing;

namespace TigerCS.Infrastructure.Modules.CampaignTracking;

public class CampaignCompanyConfiguration : IEntityTypeConfiguration<CampaignCompany>
{
    public void Configure(EntityTypeBuilder<CampaignCompany> builder)
    {
        builder.ToTable("CampaignCompanies");
        builder.HasKey(c => c.CampaignCompanyId);
        builder.Property(c => c.Name).HasMaxLength(CampaignCompany.NameMaxLength).IsRequired();
        builder.Property(c => c.TicketCompany).HasConversion<byte?>();
        builder.HasIndex(c => c.Name).IsUnique();

        // Reference data: the group companies tickets already use, plus the two further businesses. More are added in the application.
        builder.HasData(
            CampaignCompany.Seed(1, TicketCompanyRules.DisplayName(TicketCompany.TigerProperties), TicketCompany.TigerProperties),
            CampaignCompany.Seed(2, TicketCompanyRules.DisplayName(TicketCompany.Tasleeh), TicketCompany.Tasleeh),
            CampaignCompany.Seed(3, TicketCompanyRules.DisplayName(TicketCompany.Sabeel), TicketCompany.Sabeel),
            CampaignCompany.Seed(4, TicketCompanyRules.DisplayName(TicketCompany.Hermas), TicketCompany.Hermas),
            CampaignCompany.Seed(5, "Holiday Homes", null),
            CampaignCompany.Seed(6, "Samaya", null));
    }
}

public class GenesysCampaignConfiguration : IEntityTypeConfiguration<GenesysCampaign>
{
    public void Configure(EntityTypeBuilder<GenesysCampaign> builder)
    {
        builder.ToTable("GenesysCampaigns");
        builder.HasKey(c => c.GenesysCampaignRecordId);
        builder.Property(c => c.GenesysCampaignId).HasMaxLength(GenesysCampaign.ExternalIdMaxLength).IsRequired();
        builder.Property(c => c.Name).HasMaxLength(GenesysCampaign.NameMaxLength);
        builder.Property(c => c.Channel).HasConversion<byte>().IsRequired();
        builder.Property(c => c.DivisionName).HasMaxLength(GenesysCampaign.NameMaxLength);
        builder.Property(c => c.Status).HasMaxLength(40);
        builder.Property(c => c.Emirate).HasMaxLength(30);
        builder.HasIndex(c => c.GenesysCampaignId).IsUnique();
        builder.HasOne<CampaignCompany>().WithMany().HasForeignKey(c => c.CampaignCompanyId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Department>().WithMany().HasForeignKey(c => c.DepartmentId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class CampaignCompanyAccessConfiguration : IEntityTypeConfiguration<CampaignCompanyAccess>
{
    public void Configure(EntityTypeBuilder<CampaignCompanyAccess> builder)
    {
        builder.ToTable("CampaignCompanyAccess");
        builder.HasKey(a => a.CampaignCompanyAccessId);
        builder.HasIndex(a => new { a.EmployeeId, a.CampaignCompanyId }).IsUnique();
        builder.HasOne<Employee>().WithMany().HasForeignKey(a => a.EmployeeId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<CampaignCompany>().WithMany().HasForeignKey(a => a.CampaignCompanyId).OnDelete(DeleteBehavior.Cascade);
    }
}

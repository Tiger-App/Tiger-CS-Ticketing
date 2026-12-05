using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using static TigerCS.Domain.Modules.Ticketing.TicketCompanyRules;

namespace TigerCS.Tests.ManagementDashboard;

/// <summary>The company rules: which department / Leasing Location decides which company - and nothing else (no CRM project, property or residence).</summary>
public class TicketCompanyRulesTests
{
    [Theory]
    [InlineData("CS", TicketCompany.TigerProperties)]
    [InlineData("cs", TicketCompany.TigerProperties)]
    [InlineData(" COL ", TicketCompany.TigerProperties)]
    [InlineData("FM", TicketCompany.Tasleeh)]
    public void DepartmentCode_DecidesTheCompany(string code, TicketCompany expected) =>
        Assert.Equal(expected, FromDepartmentCode(code));

    [Theory]
    [InlineData("LCS")]
    [InlineData("REG")]
    [InlineData("HOV")]
    [InlineData("CALL")]
    [InlineData("")]
    [InlineData(null)]
    public void LeasingAndUnmappedDepartments_DecideNoCompanyOnTheirOwn(string? code) => Assert.Null(FromDepartmentCode(code));

    [Theory]
    [InlineData("Sharjah", TicketCompany.Sabeel)]
    [InlineData("sharjah", TicketCompany.Sabeel)]
    [InlineData(" Dubai ", TicketCompany.Hermas)]
    [InlineData("DUBAI", TicketCompany.Hermas)]
    public void Leasing_LocationDecidesSabeelOrHirmas(string location, TicketCompany expected)
    {
        var (decision, company) = DecideForCreation("LCS", location, automatedIntake: false);
        Assert.Equal(CreationDecision.Assigned, decision);
        Assert.Equal(expected, company);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Leasing_ByAPersonOrTheApi_RequiresALocation(string? location)
    {
        var (decision, company) = DecideForCreation("LCS", location, automatedIntake: false);
        Assert.Equal(CreationDecision.LocationRequired, decision);
        Assert.Null(company);
    }

    [Theory]
    [InlineData("Abu Dhabi")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData("Both")]
    public void Leasing_RejectsAnythingButSharjahOrDubai(string location)
    {
        var (decision, company) = DecideForCreation("LCS", location, automatedIntake: false);
        Assert.Equal(CreationDecision.LocationInvalid, decision);
        Assert.Null(company);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Abu Dhabi")]
    public void Leasing_AutomatedIntakeWithoutAUsableLocation_IsAllowedButHasNoCompany(string? location)
    {
        var (decision, company) = DecideForCreation("LCS", location, automatedIntake: true);
        Assert.Equal(CreationDecision.AwaitingLocation, decision);
        Assert.Null(company);
    }

    [Fact]
    public void Leasing_AutomatedIntakeWithALocation_GetsTheCompany()
    {
        var (decision, company) = DecideForCreation("LCS", "Dubai", automatedIntake: true);
        Assert.Equal(CreationDecision.Assigned, decision);
        Assert.Equal(TicketCompany.Hermas, company);
    }

    [Fact]
    public void LeasingLocation_ForAnotherDepartment_IsRefusedForPeopleAndIgnoredForAutomation()
    {
        Assert.Equal(CreationDecision.LocationNotApplicable, DecideForCreation("CS", "Dubai", automatedIntake: false).Decision);

        // An AI that sends a location for a Customer Services ticket must not lose the ticket, and the location decides nothing there.
        var (decision, company) = DecideForCreation("CS", "Dubai", automatedIntake: true);
        Assert.Equal(CreationDecision.Assigned, decision);
        Assert.Equal(TicketCompany.TigerProperties, company);
    }

    [Theory]
    [InlineData("CS", TicketCompany.TigerProperties)]
    [InlineData("COL", TicketCompany.TigerProperties)]
    [InlineData("FM", TicketCompany.Tasleeh)]
    public void MappedDepartments_AssignTheirCompanyWithoutALocation(string code, TicketCompany expected)
    {
        var (decision, company) = DecideForCreation(code, null, automatedIntake: false);
        Assert.Equal(CreationDecision.Assigned, decision);
        Assert.Equal(expected, company);
    }

    [Fact]
    public void UnmappedDepartment_StaysUnclassified_NeverAWrongCompany()
    {
        var (decision, company) = DecideForCreation("REG", null, automatedIntake: false);
        Assert.Equal(CreationDecision.NoCompany, decision);
        Assert.Null(company);
    }

    [Fact]
    public void Location_RoundTripsThroughTheCompany()
    {
        Assert.Equal(LeasingLocation.Sharjah, ToLeasingLocation(TicketCompany.Sabeel));
        Assert.Equal(LeasingLocation.Dubai, ToLeasingLocation(TicketCompany.Hermas));
        Assert.Null(ToLeasingLocation(TicketCompany.TigerProperties));
        Assert.Null(ToLeasingLocation(TicketCompany.Tasleeh));
        Assert.Null(ToLeasingLocation(null));
    }

    [Fact]
    public void TheStoredValuesAreStable() =>
        Assert.Equal([1, 2, 3, 4], All.Select(c => (int)c));
}

/// <summary>The persisted company on the ticket: write-once through transfers, and only a Leasing company is ever re-confirmed.</summary>
public class TicketCompanyDomainTests
{
    private static Ticket NewTicket(int departmentId = 1) =>
        Ticket.CreateUnverified("TG-X-1", departmentId, 1, (byte)PriorityLevel.Medium, "request", DateTime.UtcNow);

    [Fact]
    public void NewTicket_HasNoCompany_UntilOneIsAssigned()
    {
        var ticket = NewTicket();
        Assert.Null(ticket.Company);
        Assert.True(ticket.SetCompanyIfUnset(TicketCompany.TigerProperties));
        Assert.Equal(TicketCompany.TigerProperties, ticket.Company);
    }

    [Fact]
    public void SetCompanyIfUnset_NeverOverwrites()
    {
        var ticket = NewTicket();
        ticket.SetCompanyIfUnset(TicketCompany.Sabeel);
        Assert.False(ticket.SetCompanyIfUnset(TicketCompany.Tasleeh));
        Assert.Equal(TicketCompany.Sabeel, ticket.Company);
    }

    [Fact]
    public void TransferBetweenDepartments_PreservesTheCompany()
    {
        var ticket = NewTicket(departmentId: 1);
        ticket.SetCompanyIfUnset(TicketCompany.Hermas);

        ticket.TransferToDepartment(2);
        ticket.TransferToDepartment(3, preserveOwner: true);

        Assert.Equal(3, ticket.CurrentDepartmentId);
        Assert.Equal(1, ticket.OriginatingDepartmentId);
        Assert.Equal(TicketCompany.Hermas, ticket.Company);
    }

    [Fact]
    public void ConfirmLeasingLocation_ClassifiesAnUnclassifiedTicket_AndCorrectsALeasingOne()
    {
        var ticket = NewTicket();
        Assert.True(ticket.ConfirmLeasingLocation(LeasingLocation.Sharjah));
        Assert.Equal(TicketCompany.Sabeel, ticket.Company);

        Assert.False(ticket.ConfirmLeasingLocation(LeasingLocation.Sharjah));
        Assert.True(ticket.ConfirmLeasingLocation(LeasingLocation.Dubai));
        Assert.Equal(TicketCompany.Hermas, ticket.Company);
    }

    [Theory]
    [InlineData(TicketCompany.TigerProperties)]
    [InlineData(TicketCompany.Tasleeh)]
    public void ConfirmLeasingLocation_NeverRewritesANonLeasingCompany(TicketCompany company)
    {
        var ticket = NewTicket();
        ticket.SetCompanyIfUnset(company);
        Assert.Throws<InvalidOperationException>(() => ticket.ConfirmLeasingLocation(LeasingLocation.Dubai));
        Assert.Equal(company, ticket.Company);
    }
}

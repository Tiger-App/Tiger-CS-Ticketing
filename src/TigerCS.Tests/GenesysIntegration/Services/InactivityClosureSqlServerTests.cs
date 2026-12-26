using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TigerCS.Application.Modules.GenesysIntegration.Services;
using TigerCS.Domain.Modules.ClassificationAndRouting;
using TigerCS.Domain.Modules.IdentityAndAccess;
using TigerCS.Domain.Modules.SlaAndEscalation;
using TigerCS.Domain.Modules.Ticketing;
using TigerCS.Infrastructure;
using TigerCS.Integrations.Modules.CrmIntegration;
using TigerCS.Infrastructure.Identity;
using TigerCS.Infrastructure.Persistence;
using TigerCS.Tests.Ticketing.Integration;

namespace TigerCS.Tests.GenesysIntegration.Services;

/// <summary>
/// The inactivity closer on a REAL SQL Server, resolved from the production service registration: the candidate queries translate and order,
/// an AI-only chat closes through the real transaction, evidence of a person keeps it open, and evidence stored by another connection while
/// a closure is in flight makes that closure lose. A throw-away database is created and dropped per test.
/// </summary>
public sealed class InactivityClosureSqlServerTests : IDisposable
{
    private readonly string? _master = Environment.GetEnvironmentVariable(VisibilitySqlServerFactAttribute.Variable);
    private readonly string _database = $"TigerCsInactivityTest_{Guid.NewGuid():N}";
    private ServiceProvider? _services;
    private Guid _actor;
    private long _ticketId, _interactionId;

    private string ConnectionString => new SqlConnectionStringBuilder(_master!) { InitialCatalog = _database }.ConnectionString;

    public void Dispose()
    {
        _services?.Dispose();
        if (string.IsNullOrWhiteSpace(_master)) return;
        SqlConnection.ClearAllPools();
        using var master = new SqlConnection(_master);
        master.Open();
        using var command = master.CreateCommand();
        command.CommandText = $"IF DB_ID(N'{_database}') IS NOT NULL BEGIN ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]; END";
        command.ExecuteNonQuery();
    }

    private async Task SeedAsync(InteractionMessageSender? lastLine)
    {
        using (var master = new SqlConnection(_master))
        {
            master.Open();
            using var command = master.CreateCommand();
            command.CommandText = $"CREATE DATABASE [{_database}]";
            command.ExecuteNonQuery();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:TigerCsDatabase"] = ConnectionString, ["Genesys:Enabled"] = "true" })
            .Build();
        var collection = new ServiceCollection();
        collection.AddSingleton<IConfiguration>(configuration);
        collection.AddLogging();
        collection.AddTigerCsInfrastructure(configuration);
        collection.AddTigerCsIntegrations(configuration); // as the API host does; no gateway is called here
        _services = collection.BuildServiceProvider();

        using var scope = _services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        await context.Database.MigrateAsync();

        var past = DateTime.UtcNow.AddHours(-1);
        var department = new Department("Customer Service", "CSV");
        context.Departments.Add(department);
        await context.SaveChangesAsync();
        if (!context.Priorities.Any(p => p.PriorityId == (byte)PriorityLevel.Medium))
        {
            context.Priorities.Add(new Priority((byte)PriorityLevel.Medium, "Medium", 3));
        }

        var category = new Category("General Inquiry", department.DepartmentId);
        context.Categories.Add(category);
        _actor = Guid.NewGuid();
        context.Users.Add(new ApplicationUser { Id = _actor, UserName = "svc", NormalizedUserName = "SVC", Email = "svc@example.test", SecurityStamp = Guid.NewGuid().ToString() });
        context.Employees.Add(new Employee(_actor, "Genesys Service", isGeynessStaff: false, past));
        await context.SaveChangesAsync();

        var ticket = Ticket.CreateVerifiedFromCrmBuyer(
            "TG-IN-000001", department.DepartmentId, 1, 10, 1, 7, "Customer", "Tiger Tower", "U-1",
            category.CategoryId, (byte)PriorityLevel.Medium, "Chat", past);
        context.Tickets.Add(ticket);
        await context.SaveChangesAsync();
        _ticketId = ticket.TicketId;

        var interaction = TicketInteraction.CreateFromGenesys(
            _ticketId, 2, null, "conv-sql", null, null, null, null, null, null, null, past, isOriginatingInteraction: true);
        interaction.StartTrackingCustomerInteraction(past, _actor);
        context.TicketInteractions.Add(interaction);
        await context.SaveChangesAsync();
        _interactionId = interaction.TicketInteractionId;

        if (lastLine is { } sender)
        {
            context.TicketInteractionMessages.Add(new TicketInteractionMessage(_interactionId, 1, sender, null, null, past, "text", "m1"));
            await context.SaveChangesAsync();
        }
    }

    private async Task<ChatbotInactivityCloseOutcome> CloseAsync()
    {
        using var scope = _services!.CreateScope();
        var closer = scope.ServiceProvider.GetRequiredService<ChatbotInactivityCloseAppService>();
        Assert.Equal(_interactionId, Assert.Single(await closer.ListDueAsync()));
        return await closer.TryCloseAsync(_interactionId);
    }

    private async Task<(TicketStatus Status, DateTime? Clock)> StateAsync()
    {
        using var scope = _services!.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        return (
            (await context.Tickets.AsNoTracking().SingleAsync(t => t.TicketId == _ticketId)).TicketStatus,
            (await context.TicketInteractions.AsNoTracking().SingleAsync(i => i.TicketInteractionId == _interactionId)).LastCustomerInteractionAtUtc);
    }

    [VisibilitySqlServerFact]
    public async Task AiOnlyChat_Closes()
    {
        await SeedAsync(InteractionMessageSender.VirtualAgent);

        Assert.Equal(ChatbotInactivityCloseOutcome.Closed, await CloseAsync());
        Assert.Equal(TicketStatus.Closed, (await StateAsync()).Status);
    }

    [VisibilitySqlServerFact]
    public async Task UnknownState_StaysOpen_WithItsClock()
    {
        await SeedAsync(lastLine: null);

        Assert.Equal(ChatbotInactivityCloseOutcome.LeftOpenUnknown, await CloseAsync());
        var (status, clock) = await StateAsync();
        Assert.NotEqual(TicketStatus.Closed, status);
        Assert.NotNull(clock);
    }

    [VisibilitySqlServerFact]
    public async Task ANamedAgent_StaysOpen_AndTheStoppedClockIsSaved()
    {
        await SeedAsync(InteractionMessageSender.VirtualAgent);
        using (var scope = _services!.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<TigerCsDbContext>();
            (await context.TicketInteractions.SingleAsync()).RecordAgentIfAbsent("some-agent", null);
            await context.SaveChangesAsync();
        }

        Assert.Equal(ChatbotInactivityCloseOutcome.Excluded, await CloseAsync());
        var (status, clock) = await StateAsync();
        Assert.NotEqual(TicketStatus.Closed, status);
        Assert.Null(clock);
    }

    [VisibilitySqlServerFact]
    public async Task AClockStoppedByAnotherConnection_MakesTheClosureInFlightLose()
    {
        await SeedAsync(InteractionMessageSender.VirtualAgent);
        using var closing = _services!.CreateScope();
        var context = closing.ServiceProvider.GetRequiredService<TigerCsDbContext>();
        _ = await context.TicketInteractions.SingleAsync(); // the closer's copy, read before the evidence arrives

        using (var other = _services!.CreateScope())
        {
            var stopper = other.ServiceProvider.GetRequiredService<InteractionClockStopper>();
            Assert.True(await stopper.StopAllAsync(_ticketId));
            await other.ServiceProvider.GetRequiredService<TigerCsDbContext>().SaveChangesAsync();
        }

        var outcome = await closing.ServiceProvider.GetRequiredService<ChatbotInactivityCloseAppService>().TryCloseAsync(_interactionId);

        Assert.Equal(ChatbotInactivityCloseOutcome.LostRace, outcome);
        Assert.NotEqual(TicketStatus.Closed, (await StateAsync()).Status);
    }
}

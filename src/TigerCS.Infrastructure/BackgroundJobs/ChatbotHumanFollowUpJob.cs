using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TigerCS.Application.Modules.GenesysIntegration.Services;

namespace TigerCS.Infrastructure.BackgroundJobs;

/// <summary>
/// Schedules <see cref="ChatbotHumanFollowUpAppService"/>, one DI scope per candidate so a lost concurrency race cannot poison the next.
/// It flags human follow-up only; it closes nothing.
/// </summary>
public sealed class ChatbotHumanFollowUpJob(IServiceScopeFactory scopeFactory, ILogger<ChatbotHumanFollowUpJob> logger)
{
    /// <summary>The Hangfire recurring-job identifier.</summary>
    public const string RecurringJobId = "chatbot-human-follow-up";

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<long> due;
        await using (var listScope = scopeFactory.CreateAsyncScope())
        {
            due = await listScope.ServiceProvider.GetRequiredService<ChatbotHumanFollowUpAppService>().ListDueAsync(cancellationToken);
        }

        int flagged = 0, failed = 0;
        foreach (var interactionId in due)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<ChatbotHumanFollowUpAppService>().TryFlagAsync(interactionId, cancellationToken))
                {
                    flagged++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                logger.LogError(ex, "Human follow-up check failed for interaction {TicketInteractionId}; it will be retried on the next run.", interactionId);
            }
        }

        if (due.Count > 0)
        {
            logger.LogInformation("Chatbot human follow-up pass: {Flagged} flagged, {Failed} failed.", flagged, failed);
        }
    }
}

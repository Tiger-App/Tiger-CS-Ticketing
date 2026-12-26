using TigerCS.Application.Modules.Ticketing.Abstractions;

namespace TigerCS.Application.Modules.GenesysIntegration.Services;

/// <summary>
/// Stops both inactivity clocks on EVERY interaction of a ticket, when evidence of a person arrives. The clocks are concurrency tokens, so a
/// closure already in flight for any of them then fails its save and closes nothing. Changes are saved by the caller, with the evidence.
/// </summary>
public sealed class InteractionClockStopper(ITicketInteractionRepository interactionRepository)
{
    /// <summary>True when a running clock was stopped (there is something to save).</summary>
    public async Task<bool> StopAllAsync(long ticketId, CancellationToken cancellationToken = default)
    {
        var changed = false;
        foreach (var interaction in await interactionRepository.ListByTicketIdAsync(ticketId, cancellationToken))
        {
            changed |= interaction.StopTrackingCustomerInteraction();
            changed |= interaction.CancelAwaitingCustomerReply();
        }

        return changed;
    }
}

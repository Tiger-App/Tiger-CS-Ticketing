using TigerCS.Application.Modules.SlaAndEscalation.Dto;

namespace TigerCS.Web.Models;

/// <summary>One SLA clock as the page words it: a heading, a short state, and the colour key to draw it with.</summary>
/// <param name="Name">"First response" or "Resolution".</param>
/// <param name="State">One short phrase: "Not started", "Due 14:05", "Overdue since 14:05", "Met", "Missed", "Paused — Pending Customer".</param>
/// <param name="CssKey">breached, running, met, paused or na — the existing SLA badge colour keys.</param>
public sealed record SlaClockView(string Name, string State, string CssKey);

/// <summary>
/// The two SLA clocks, each read from its own facts.
///
/// <para>
/// The Api's <c>SlaState</c> is ONE ticket-level summary of both clocks, and <c>Breached</c> is sticky: a ticket that missed its First
/// Response and then resolved on time still reports <c>Breached</c> (<c>Ticket.MarkSlaMet</c>), and a reopened ticket keeps it while
/// the new Resolution cycle starts clean. Printing that one word beside "Resolution" therefore called a perfectly healthy resolution
/// breached. This view reads <c>FirstResponseBreached</c> / <c>ResolutionBreached</c> / the due times / the pause facts per clock
/// instead, and uses the combined state only as the headline. It changes no SLA rule and reads nothing the Api does not return.
/// </para>
/// </summary>
public sealed record TicketSlaView(string Headline, string HeadlineCss, SlaClockView FirstResponse, SlaClockView Resolution, string? NotStartedReason)
{
    public static TicketSlaView Build(TicketSlaSummaryResponseDto sla, string ticketStatus, DateTime nowUtc)
    {
        var finished = ticketStatus is "Resolved" or "Closed";
        var started = sla.Explanation is not { HasActivePeriod: false };

        // A finished ticket's breach is a fact, not a running count: "Breached 12d" would keep growing after the ticket was resolved.
        var (headline, css) = finished ? FinishedBadge(sla, started) : TicketDisplay.SlaBadgeText(sla, nowUtc);

        return new TicketSlaView(
            headline, css, FirstResponseClock(sla, started, finished), ResolutionClock(sla, started, finished),
            started ? null : sla.Explanation?.NotStartedReason);
    }

    private static (string Label, string CssKey) FinishedBadge(TicketSlaSummaryResponseDto sla, bool started) => sla.SlaState switch
    {
        "Breached" => ("Breached", "breached"),
        "Met" => ("Met", "met"),
        _ => started ? ("Stopped", "na") : ("Not started", "na")
    };

    private static SlaClockView FirstResponseClock(TicketSlaSummaryResponseDto sla, bool started, bool finished = false)
    {
        const string name = "First response";
        if (!started)
        {
            return new SlaClockView(name, "Not started", "na");
        }

        if (sla.FirstHumanResponseAtUtc is { } answered)
        {
            return sla.FirstResponseBreached
                ? new SlaClockView(name, $"Answered late, {TicketDisplay.UaeShort(answered)}", "breached")
                : new SlaClockView(name, $"Met, answered {TicketDisplay.UaeShort(answered)}", "met");
        }

        if (sla.FirstResponseBreached)
        {
            // Once finished, the overrun is a fixed amount: "Overdue since" would read as if it were still counting.
            if (finished && Overrun(sla.FirstResponseDueAtUtc, sla.ResolutionStoppedAtUtc) is { } overran)
            {
                return new SlaClockView(name, $"Not answered, overdue by {overran}", "breached");
            }

            return new SlaClockView(
                name,
                sla.FirstResponseDueAtUtc is { } missed ? $"Overdue since {TicketDisplay.UaeShort(missed)}" : "Overdue — no person has replied", "breached");
        }

        if (finished)
        {
            // A finished ticket is not "awaiting" anybody: no person's reply was recorded before it ended (for example a queue-managed ticket,
            // whose service start the Queueing System does not report). Nothing is invented and no response is credited.
            return new SlaClockView(name, "No person reply recorded", "na");
        }

        return new SlaClockView(
            name, sla.FirstResponseDueAtUtc is { } due ? $"Awaiting a person's reply, due {TicketDisplay.UaeShort(due)}" : "Awaiting a person's reply", "running");
    }

    /// <summary>How far past its deadline a finished clock stopped, or null when that is not known.</summary>
    private static string? Overrun(DateTime? dueAtUtc, DateTime? stoppedAtUtc) =>
        dueAtUtc is { } due && stoppedAtUtc is { } stopped && stopped - due >= TimeSpan.FromMinutes(1)
            ? TicketDisplay.FormatMinutes((int)(stopped - due).TotalMinutes)
            : null;

    private static SlaClockView ResolutionClock(TicketSlaSummaryResponseDto sla, bool started, bool finished)
    {
        const string name = "Resolution";
        if (!started)
        {
            return new SlaClockView(name, "Not started", "na");
        }

        if (finished)
        {
            var took = sla.FinalResolutionElapsedMinutes is { } minutes ? $" after {TicketDisplay.FormatMinutes(minutes)}" : string.Empty;
            var over = Overrun(sla.ResolutionDueAtUtc, sla.ResolutionStoppedAtUtc) is { } overran ? $", overdue by {overran}" : string.Empty;
            return sla.ResolutionBreached
                ? new SlaClockView(name, "Missed" + took + over, "breached")
                : new SlaClockView(name, "Met" + took, "met");
        }

        if (sla.ResolutionBreached)
        {
            return new SlaClockView(
                name, sla.ResolutionDueAtUtc is { } missed ? $"Overdue since {TicketDisplay.UaeShort(missed)}" : "Overdue", "breached");
        }

        if (sla.IsCurrentlyPaused)
        {
            return new SlaClockView(name, $"Paused — {sla.CurrentPauseReason}", "paused");
        }

        return new SlaClockView(
            name, sla.ResolutionDueAtUtc is { } due ? $"Due {TicketDisplay.UaeShort(due)}" : "Running", "running");
    }
}

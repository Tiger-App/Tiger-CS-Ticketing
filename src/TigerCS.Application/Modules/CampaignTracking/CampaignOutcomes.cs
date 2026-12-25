namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>What happened to one campaign conversation. Only what Genesys recorded decides it; anything else is <see cref="Unknown"/>, never a failure.</summary>
public enum CampaignOutcome { Success, Machine, Busy, NoAnswer, TechnicalFailure, SendFailed, Skipped, Pending, Unknown }

/// <summary>A recorded value and how many conversations carried it, so a classification can be checked against Genesys.</summary>
public sealed record OutcomeCodeDto(string Kind, string Code, int Count);

/// <summary>One campaign's conversations counted by outcome. <see cref="Total"/> leaves out contacts the dialer skipped without trying.</summary>
public sealed record CampaignOutcomeCounts(
    int Success, int Machine, int Busy, int NoAnswer, int TechnicalFailure, int SendFailed, int Skipped, int Pending, int Unknown,
    int Delivered, int DeliveryFailed, IReadOnlyList<OutcomeCodeDto> Codes, int HumanConfirmed = 0)
{
    public static readonly CampaignOutcomeCounts None = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);

    public int Failed => Machine + Busy + NoAnswer + TechnicalFailure + SendFailed;
    public int Total => Success + Failed + Pending + Unknown;
}

/// <summary>
/// Voice succeeds when the call connected to the automated (AI) flow or a person answered; only the second is confirmed human contact. E-mail and WhatsApp succeed when the message left Genesys; delivery is counted separately.
/// The codes are Genesys's documented outbound wrap-up codes.
/// </summary>
public static class CampaignOutcomeClassifier
{
    public static CampaignOutcome Classify(GenesysConversation conversation)
    {
        var outcome = conversation.MediaType == "voice" ? Voice(conversation) : Message(conversation);
        if (outcome != CampaignOutcome.Unknown) return outcome;
        // Still open and recent: genuinely pending. An old conversation that never closed will not produce a result any more.
        if (!conversation.Ended) return conversation.Stale ? CampaignOutcome.Unknown : CampaignOutcome.Pending;
        return conversation.MediaType == "voice" ? FromSip(conversation) : CampaignOutcome.Unknown;
    }

    /// <summary>
    /// The operational definition of a successful voice connection: Genesys counted the line as connected (nConnected), call analysis said
    /// "lineconnected" and the dialer handed the call to the flow. All three are needed; none of them says who was on the line.
    /// </summary>
    private static bool ConnectedToFlow(GenesysConversation c) =>
        c.Connected
        && c.Disposition?.EndsWith(".lineconnected", StringComparison.OrdinalIgnoreCase) == true
        && c.WrapUpCodes.Any(w => w.Equals("ININ-OUTBOUND-TRANSFERRED-TO-FLOW", StringComparison.OrdinalIgnoreCase));

    /// <summary>A voice success Genesys recorded a person for: the live-voice wrap-up code or a person detection.</summary>
    public static bool HumanConfirmed(GenesysConversation c) =>
        c.MediaType == "voice" && Classify(c) == CampaignOutcome.Success
        && (c.WrapUpCodes.Any(w => w.Equals("ININ-OUTBOUND-LIVE-VOICE", StringComparison.OrdinalIgnoreCase))
            || c.Disposition?.Split('.')[^1].ToLowerInvariant() is "person" or "human"
            || string.Equals(c.Analyzer, "speech.person", StringComparison.OrdinalIgnoreCase));

    /// <summary>For a call that never connected, the carrier's final SIP answer says why. It can only report a failure, never a success.</summary>
    private static CampaignOutcome FromSip(GenesysConversation c) => c.DurationSeconds is not null ? CampaignOutcome.Unknown : c.SipCode switch
    {
        486 or 600 => CampaignOutcome.Busy,
        408 or 480 or 487 or 603 => CampaignOutcome.NoAnswer,
        404 or 410 or 484 or 488 or 500 or 502 or 503 or 504 => CampaignOutcome.TechnicalFailure,
        _ => CampaignOutcome.Unknown
    };

    /// <summary>One plain sentence on why an attempt has its outcome, for people who do not read Genesys codes.</summary>
    public static string Reason(GenesysConversation c)
    {
        var voice = c.MediaType == "voice";
        switch (Classify(c))
        {
            case CampaignOutcome.Success:
                return voice ? HumanConfirmed(c) ? "A person answered the call" : "Connected to the automated flow; human contact not confirmed"
                    : c.DeliveryStatus?.ToUpperInvariant() switch
                    {
                        "DELIVERYSUCCESS" or "READ" => "Sent and delivery confirmed",
                        "DELIVERYFAILED" => "Sent, but delivery failed",
                        _ => "Sent; delivery not confirmed"
                    };
            case CampaignOutcome.Machine: return "Voicemail or answering machine";
            case CampaignOutcome.Busy: return "Line was busy";
            case CampaignOutcome.NoAnswer: return "Call was not answered or was declined";
            case CampaignOutcome.TechnicalFailure: return "Number invalid, unreachable or blocked by the network";
            case CampaignOutcome.SendFailed:
                return c.WrapUpCodes.Any(w => w.Contains("INVALID", StringComparison.OrdinalIgnoreCase)) ? "Invalid address or number" : "Message could not be sent";
            case CampaignOutcome.Skipped: return "Skipped by the dialer before an attempt";
            case CampaignOutcome.Pending: return "Still in progress";
        }

        if (!c.Ended) return "Never closed in Genesys and no result recorded";
        if (!voice) return "Genesys recorded no sending result";
        if (c.WrapUpCodes.Any(w => w.Equals("ININ-OUTBOUND-TRANSFERRED-TO-FLOW", StringComparison.OrdinalIgnoreCase)))
            return "Handed to the automated flow; who answered was not recorded";
        if (c.Disposition?.EndsWith("lineconnected", StringComparison.OrdinalIgnoreCase) == true || c.DurationSeconds is not null)
            return "Line connected; no person or machine detection recorded";
        return "Genesys recorded no result";
    }

    private static CampaignOutcome Voice(GenesysConversation c)
    {
        // The latest code that says what happened wins; codes such as "transferred to flow" do not say, so the call analysis result decides.
        foreach (var code in c.WrapUpCodes.Reverse().Select(w => w.ToUpperInvariant()))
        {
            switch (code)
            {
                case "ININ-OUTBOUND-LIVE-VOICE": return CampaignOutcome.Success;
                case "ININ-OUTBOUND-MACHINE": return CampaignOutcome.Machine;
                case "ININ-OUTBOUND-BUSY": return CampaignOutcome.Busy;
                case "ININ-OUTBOUND-NO-ANSWER" or "ININ-OUTBOUND-DECLINED": return CampaignOutcome.NoAnswer;
                case "ININ-OUTBOUND-SIT-UNCALLABLE" or "ININ-OUTBOUND-SIT-CALLABLE" or "ININ-OUTBOUND-FAX" or "ININ-OUTBOUND-NETWORK-BLOCKED"
                    or "ININ-OUTBOUND-NUMBER_COULD_NOT_BE_DIALED" or "ININ-OUTBOUND-NO-ACTIVE-EDGES" or "ININ-OUTBOUND-INVALID-PHONE-NUMBER":
                    return CampaignOutcome.TechnicalFailure;
                case "ININ-OUTBOUND-EXTERNALLY-THROTTLED": return CampaignOutcome.Skipped;
            }

            if (IsSkip(code)) return CampaignOutcome.Skipped;
        }

        // e.g. "disposition.classification.callable.machine": only the last part is read.
        var analysed = c.Disposition?.Split('.')[^1].ToLowerInvariant() switch
        {
            "person" or "human" => CampaignOutcome.Success,
            "machine" => CampaignOutcome.Machine,
            "busy" => CampaignOutcome.Busy,
            "noanswer" or "no_answer" => CampaignOutcome.NoAnswer,
            "fax" or "sit" => CampaignOutcome.TechnicalFailure,
            _ => CampaignOutcome.Unknown
        };
        // "speech.person" is the analyzer that heard a person, for calls with no readable disposition.
        if (analysed != CampaignOutcome.Unknown) return analysed;
        return string.Equals(c.Analyzer, "speech.person", StringComparison.OrdinalIgnoreCase) || ConnectedToFlow(c)
            ? CampaignOutcome.Success : CampaignOutcome.Unknown;
    }

    private static CampaignOutcome Message(GenesysConversation c)
    {
        foreach (var code in c.WrapUpCodes.Reverse().Select(w => w.ToUpperInvariant()))
        {
            switch (code)
            {
                case "OUTBOUND-MESSAGE-SENT": return CampaignOutcome.Success;
                case "OUTBOUND-MESSAGE-FAILED" or "OUTBOUND-INVALID-EMAIL-ADDRESS" or "OUTBOUND-INVALID-PHONE-NUMBER"
                    or "OUTBOUND-MAX-MESSAGE-LENGTH-EXCEEDED" or "OUTBOUND-MESSAGE-BLANK" or "OUTBOUND-MAX-EMAIL-SUBJECT-LENGTH-EXCEEDED"
                    or "OUTBOUND-MAX-EMAIL-BODY-LENGTH-EXCEEDED" or "OUTBOUND-MESSAGE-HEADER-PARAMETER-VALUE-TOO-LONG"
                    or "OUTBOUND-MESSAGE-BUTTON-URL-PARAMETER-VALUE-TOO-LONG":
                    return CampaignOutcome.SendFailed;
            }

            if (IsSkip(code)) return CampaignOutcome.Skipped;
        }

        return c.DeliveryStatus?.ToUpperInvariant() switch
        {
            "SENT" or "PUBLISHED" or "DELIVERYSUCCESS" or "READ" => CampaignOutcome.Success,
            "FAILED" or "DELIVERYFAILED" => CampaignOutcome.SendFailed,
            _ => CampaignOutcome.Unknown
        };
    }

    private static bool IsSkip(string code) => code.Contains("OUTBOUND-", StringComparison.Ordinal) && code.Contains("SKIPPED", StringComparison.Ordinal);

    /// <summary>The outcome filters of the details page. "all" is every attempt: skipped contacts are in none of them.</summary>
    public static readonly IReadOnlyList<string> Filters =
        ["all", "success", "failed", "open", "machine", "busy", "noanswer", "technical", "sendfailed", "pending", "unknown", "delivered", "deliveryfailed"];

    public static bool Matches(string filter, GenesysConversation conversation)
    {
        var outcome = Classify(conversation);
        if (outcome == CampaignOutcome.Skipped) return false;
        return filter switch
        {
            "all" => true,
            "success" => outcome == CampaignOutcome.Success,
            "failed" => outcome is CampaignOutcome.Machine or CampaignOutcome.Busy or CampaignOutcome.NoAnswer or CampaignOutcome.TechnicalFailure
                or CampaignOutcome.SendFailed,
            "open" => outcome is CampaignOutcome.Pending or CampaignOutcome.Unknown,
            "machine" => outcome == CampaignOutcome.Machine,
            "busy" => outcome == CampaignOutcome.Busy,
            "noanswer" => outcome == CampaignOutcome.NoAnswer,
            "technical" => outcome == CampaignOutcome.TechnicalFailure,
            "sendfailed" => outcome == CampaignOutcome.SendFailed,
            "pending" => outcome == CampaignOutcome.Pending,
            "unknown" => outcome == CampaignOutcome.Unknown,
            "delivered" => conversation.DeliveryStatus?.ToUpperInvariant() is "DELIVERYSUCCESS" or "READ",
            "deliveryfailed" => conversation.DeliveryStatus?.ToUpperInvariant() is "DELIVERYFAILED",
            _ => false
        };
    }

    public static string Label(CampaignOutcome outcome, string mediaType) => outcome switch
    {
        CampaignOutcome.Success => mediaType == "voice" ? "Connected" : "Sent",
        CampaignOutcome.Machine => "Answering machine",
        CampaignOutcome.Busy => "Busy",
        CampaignOutcome.NoAnswer => "No answer",
        CampaignOutcome.TechnicalFailure => "Technical failure",
        CampaignOutcome.SendFailed => "Failed",
        CampaignOutcome.Pending => "Pending",
        CampaignOutcome.Skipped => "Skipped",
        _ => "Unknown"
    };

    /// <summary>One record's outcome: a voice success says whether a person was confirmed.</summary>
    public static string Label(GenesysConversation c)
    {
        var outcome = Classify(c);
        if (outcome != CampaignOutcome.Success || c.MediaType != "voice") return Label(outcome, c.MediaType);
        return HumanConfirmed(c) ? "Human answered" : "Connected to AI flow";
    }

    /// <summary>One entry per UAE day a campaign had attempts, newest first.</summary>
    public static Dictionary<string, List<CampaignExecutionDto>> Executions(IEnumerable<GenesysConversation> conversations) =>
        conversations.Where(c => Classify(c) != CampaignOutcome.Skipped)
            .GroupBy(c => c.CampaignId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.GroupBy(c => Domain.Common.UaeCalendar.Today(c.StartUtc))
                .OrderByDescending(d => d.Key)
                .Select(d => new CampaignExecutionDto(d.Key, d.Min(c => c.StartUtc), d.Max(c => c.StartUtc), d.Count(),
                    d.Count(c => Matches("success", c)), d.Count(c => Matches("failed", c)), d.Count(c => Matches("open", c))))
                .ToList(), StringComparer.OrdinalIgnoreCase);

    public static Dictionary<string, CampaignOutcomeCounts> Count(IEnumerable<GenesysConversation> conversations) =>
        conversations.GroupBy(c => c.CampaignId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g =>
        {
            var by = g.GroupBy(Classify).ToDictionary(o => o.Key, o => o.Count());
            int N(CampaignOutcome o) => by.GetValueOrDefault(o);
            var codes = g.SelectMany(c => new[]
                {
                    ("Wrap-up code", c.WrapUpCodes.Count > 0 ? c.WrapUpCodes[^1] : "(none)"),
                    ("Call analysis", c.MediaType == "voice" ? c.Disposition ?? "(none)" : null),
                    ("Call analyzer", c.MediaType == "voice" ? c.Analyzer ?? "(none)" : null),
                    // What unclassified calls carry, so the cause can be read off the report.
                    ("Unknown calls", c.MediaType == "voice" && Classify(c) == CampaignOutcome.Unknown
                        ? $"wrap-up {(c.WrapUpCodes.Count > 0 ? c.WrapUpCodes[^1] : "(none)")}; analysis {c.Disposition ?? "(none)"}; "
                            + $"{(c.DurationSeconds is null ? "not connected" : "connected")}; nConnected {(c.Connected ? "yes" : "no")}; SIP {c.SipCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "(none)"}"
                        : null),
                    ("Delivery status", c.MediaType == "voice" ? null : c.DeliveryStatus ?? "(none)")
                })
                .Where(p => p.Item2 is not null).GroupBy(p => p)
                .Select(p => new OutcomeCodeDto(p.Key.Item1, p.Key.Item2!, p.Count()))
                .OrderBy(x => x.Kind, StringComparer.Ordinal).ThenByDescending(x => x.Count).ToList();
            return new CampaignOutcomeCounts(N(CampaignOutcome.Success), N(CampaignOutcome.Machine), N(CampaignOutcome.Busy), N(CampaignOutcome.NoAnswer),
                N(CampaignOutcome.TechnicalFailure), N(CampaignOutcome.SendFailed), N(CampaignOutcome.Skipped), N(CampaignOutcome.Pending),
                N(CampaignOutcome.Unknown),
                g.Count(c => c.DeliveryStatus?.ToUpperInvariant() is "DELIVERYSUCCESS" or "READ"),
                g.Count(c => c.DeliveryStatus?.ToUpperInvariant() is "DELIVERYFAILED"), codes, g.Count(HumanConfirmed));
        }, StringComparer.OrdinalIgnoreCase);
}

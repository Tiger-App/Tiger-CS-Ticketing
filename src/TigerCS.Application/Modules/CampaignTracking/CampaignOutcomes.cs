namespace TigerCS.Application.Modules.CampaignTracking;

/// <summary>What happened to one campaign conversation. Only what Genesys recorded decides it; anything else is <see cref="Unknown"/>, never a failure.</summary>
public enum CampaignOutcome { Success, Machine, Busy, NoAnswer, TechnicalFailure, SendFailed, Skipped, Pending, Unknown }

/// <summary>A recorded value and how many conversations carried it, so a classification can be checked against Genesys.</summary>
public sealed record OutcomeCodeDto(string Kind, string Code, int Count);

/// <summary>One campaign's conversations counted by outcome. <see cref="Total"/> leaves out contacts the dialer skipped without trying.</summary>
public sealed record CampaignOutcomeCounts(
    int Success, int Machine, int Busy, int NoAnswer, int TechnicalFailure, int SendFailed, int Skipped, int Pending, int Unknown,
    int Delivered, int DeliveryFailed, IReadOnlyList<OutcomeCodeDto> Codes)
{
    public static readonly CampaignOutcomeCounts None = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, []);

    public int Failed => Machine + Busy + NoAnswer + TechnicalFailure + SendFailed;
    public int Total => Success + Failed + Pending + Unknown;
}

/// <summary>
/// Voice succeeds only when a person answered. E-mail and WhatsApp succeed when the message left Genesys; delivery is counted separately.
/// The codes are Genesys's documented outbound wrap-up codes.
/// </summary>
public static class CampaignOutcomeClassifier
{
    public static CampaignOutcome Classify(GenesysConversation conversation)
    {
        var outcome = conversation.MediaType == "voice" ? Voice(conversation) : Message(conversation);
        return outcome == CampaignOutcome.Unknown && !conversation.Ended ? CampaignOutcome.Pending : outcome;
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
        return c.Disposition?.Split('.')[^1].ToLowerInvariant() switch
        {
            "person" or "human" => CampaignOutcome.Success,
            "machine" => CampaignOutcome.Machine,
            "busy" => CampaignOutcome.Busy,
            "noanswer" or "no_answer" => CampaignOutcome.NoAnswer,
            "fax" or "sit" => CampaignOutcome.TechnicalFailure,
            _ => CampaignOutcome.Unknown
        };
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

    public static Dictionary<string, CampaignOutcomeCounts> Count(IEnumerable<GenesysConversation> conversations) =>
        conversations.GroupBy(c => c.CampaignId, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g =>
        {
            var by = g.GroupBy(Classify).ToDictionary(o => o.Key, o => o.Count());
            int N(CampaignOutcome o) => by.GetValueOrDefault(o);
            var codes = g.SelectMany(c => new[]
                {
                    ("Wrap-up code", c.WrapUpCodes.Count > 0 ? c.WrapUpCodes[^1] : "(none)"),
                    ("Call analysis", c.MediaType == "voice" ? c.Disposition ?? "(none)" : null),
                    ("Delivery status", c.MediaType == "voice" ? null : c.DeliveryStatus ?? "(none)")
                })
                .Where(p => p.Item2 is not null).GroupBy(p => p)
                .Select(p => new OutcomeCodeDto(p.Key.Item1, p.Key.Item2!, p.Count()))
                .OrderBy(x => x.Kind, StringComparer.Ordinal).ThenByDescending(x => x.Count).ToList();
            return new CampaignOutcomeCounts(N(CampaignOutcome.Success), N(CampaignOutcome.Machine), N(CampaignOutcome.Busy), N(CampaignOutcome.NoAnswer),
                N(CampaignOutcome.TechnicalFailure), N(CampaignOutcome.SendFailed), N(CampaignOutcome.Skipped), N(CampaignOutcome.Pending),
                N(CampaignOutcome.Unknown),
                g.Count(c => c.DeliveryStatus?.ToUpperInvariant() is "DELIVERYSUCCESS" or "READ"),
                g.Count(c => c.DeliveryStatus?.ToUpperInvariant() is "DELIVERYFAILED"), codes);
        }, StringComparer.OrdinalIgnoreCase);
}

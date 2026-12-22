using System.Net;
using System.Text;
using TigerCS.Application.Modules.CrmMessages.Dto;

namespace TigerCS.Web.Services;

/// <summary>
/// The page that shows one CRM message body. The body is untrusted markup written by someone else (an email), so it is served as
/// its own document under a <b>sandbox</b> policy — no scripts, no forms, no remote content (images only inline), no framing
/// by other sites, no cookies reachable (the sandbox gives it an opaque origin) — and never as part of the Ticketing page.
/// Plain-text content is HTML-encoded into a <c>&lt;pre&gt;</c>.
/// </summary>
public static class CustomerMessageContentPage
{
    /// <summary><c>HttpContext.Items</c> key that tells the app-wide CSP middleware this response carries its own policy.</summary>
    public const string CspOverrideKey = "TigerCS.CspOverride";

    public const string SandboxPolicy =
        "sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static string Render(CustomerMessageContentDto message)
    {
        var html = new StringBuilder(message.Content.Length + 512);
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<meta name=\"referrer\" content=\"no-referrer\"><title>")
            .Append(WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(message.Subject) ? message.Type + " message" : message.Subject))
            .Append("</title><style>body{font:14px/1.5 system-ui,sans-serif;margin:0;color:#1d1d1f;background:#fff}")
            .Append(".bar{padding:10px 16px;border-bottom:1px solid #ddd;background:#f6f6f6;font-size:13px}.bar strong{font-weight:600}")
            .Append(".body{padding:16px}pre{white-space:pre-wrap;word-break:break-word;font:inherit;margin:0}</style></head><body>")
            .Append("<div class=\"bar\"><strong>").Append(WebUtility.HtmlEncode(message.Type)).Append("</strong>");
        if (!string.IsNullOrWhiteSpace(message.Subject))
        {
            html.Append(" · ").Append(WebUtility.HtmlEncode(message.Subject));
        }

        html.Append("</div><div class=\"body\">");
        if (message.IsHtml)
        {
            html.Append(message.Content);
        }
        else
        {
            html.Append("<pre>").Append(WebUtility.HtmlEncode(message.Content)).Append("</pre>");
        }

        return html.Append("</div></body></html>").ToString();
    }
}

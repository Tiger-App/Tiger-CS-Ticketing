using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.EmployeeReviews.Dto;
using TigerCS.Web.Services.Api;
using TigerCS.Web.Services.EmployeeReviews;

namespace TigerCS.Web.Pages.EmployeeReviews;

public enum TabletPageState
{
    Ready,
    Inactive,
    Unavailable
}

/// <summary>What the tablet's script posts. There is deliberately no employee or device field: the tablet's cookie decides both.</summary>
public sealed record TabletSubmission(Guid SubmissionId, int Rating, string? Comment);

/// <summary>
/// The customer review tablet: always the review screen, no customer login. The tablet's identity is its activation credential, kept in an
/// HttpOnly, SameSite=Strict cookie that script cannot read and no URL parameter can replace — the page never contains an employee id, a
/// device id or the token. Every submission goes through this page's own handler, which attaches the cookie's token as the
/// <c>X-Device-Token</c> header; TigerCS.Api resolves the employee from the tablet's assignment.
/// </summary>
public sealed class TabletModel(EmployeeReviewTabletApiClient tabletApi, ILogger<TabletModel> logger) : PageModel
{
    public const string TokenCookie = "tigercs_review_tablet";
    public const string LanguageCookie = "tigercs_tablet_lang";
    public const string ActivatePath = "/EmployeeReviews/Activate";
    public const string TabletPath = "/EmployeeReviews/Tablet";

    public TabletPageState State { get; private set; }

    public string Language { get; private set; } = TabletText.English;

    public string? EmployeeName { get; private set; }

    public async Task<IActionResult> OnGetAsync(string? lang, CancellationToken cancellationToken)
    {
        ApplyNoStore();
        Language = TabletText.Normalize(lang ?? Request.Cookies[LanguageCookie]);

        var token = Request.Cookies[TokenCookie];
        if (string.IsNullOrWhiteSpace(token))
        {
            // The two log lines on the way to activation tell "the browser did not send the cookie" apart from "the Api no longer knows it".
            logger.LogInformation("Review tablet sent to activation: no device cookie on a {Scheme} request.", Request.Scheme);
            return Redirect(ActivatePath);
        }

        var session = await tabletApi.GetSessionAsync(token, cancellationToken);
        if (session is null)
        {
            State = TabletPageState.Unavailable;
            return Page();
        }

        switch (session.Status)
        {
            case TabletSessionStatus.Invalid:
                // Revoked or replaced. The cookie is left alone: a dead token opens nothing, a new activation overwrites it, and deleting it
                // on one wrong answer (an Api pointed at another database, say) would lose a good activation for good.
                logger.LogWarning("Review tablet sent to activation: the Api does not recognise its device cookie.");
                return Redirect(ActivatePath);
            case TabletSessionStatus.Inactive:
                IssueTokenCookie(Response, Request, token);
                State = TabletPageState.Inactive;
                return Page();
            default:
                // Re-sent on every load: it restarts the browser's own lifetime cap and upgrades cookies issued as SameSite=Strict.
                IssueTokenCookie(Response, Request, token);
                State = TabletPageState.Ready;
                EmployeeName = session.Tablet?.EmployeeName;
                return Page();
        }
    }

    /// <summary>One review from the tablet's script. Answers with a status the script acts on; an unsaved review is never discarded by the script.</summary>
    public async Task<IActionResult> OnPostSubmitAsync([FromBody] TabletSubmission? submission, CancellationToken cancellationToken)
    {
        ApplyNoStore();

        var token = Request.Cookies[TokenCookie];
        if (string.IsNullOrWhiteSpace(token))
        {
            return new JsonResult(new { status = "invalid-device" }) { StatusCode = StatusCodes.Status401Unauthorized };
        }

        if (submission is null)
        {
            return new JsonResult(new { status = "rejected" }) { StatusCode = StatusCodes.Status422UnprocessableEntity };
        }

        var status = await tabletApi.SubmitAsync(
            token, new SubmitEmployeeReviewRequestDto(submission.SubmissionId, submission.Rating, submission.Comment), cancellationToken);
        return status switch
        {
            TabletSubmitStatus.Saved => new JsonResult(new { status = "saved" }),
            TabletSubmitStatus.Rejected => new JsonResult(new { status = "rejected" }) { StatusCode = StatusCodes.Status422UnprocessableEntity },
            TabletSubmitStatus.InvalidDevice => new JsonResult(new { status = "invalid-device" }) { StatusCode = StatusCodes.Status401Unauthorized },
            TabletSubmitStatus.InactiveDevice => new JsonResult(new { status = "inactive" }) { StatusCode = StatusCodes.Status403Forbidden },
            _ => new JsonResult(new { status = "unavailable" }) { StatusCode = StatusCodes.Status503ServiceUnavailable }
        };
    }

    /// <summary>
    /// The tablet's persistent credential cookie. <c>Lax</c>, not <c>Strict</c>: a tablet opened from a link on another page (a message, a QR
    /// reader, a portal) must still send it, or it looks unactivated. Posts from other sites still do not carry it, and submissions need the
    /// anti-forgery token as well.
    /// </summary>
    public static void IssueTokenCookie(HttpResponse response, HttpRequest request, string token) =>
        response.Cookies.Append(TokenCookie, token,
            new CookieOptions { Path = "/", HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = request.IsHttps, MaxAge = TimeSpan.FromDays(3650) });

    private void ApplyNoStore()
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["Referrer-Policy"] = "no-referrer";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
    }
}

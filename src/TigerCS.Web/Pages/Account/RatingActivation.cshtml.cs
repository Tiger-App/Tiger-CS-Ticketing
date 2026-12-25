using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using TigerCS.Application.Modules.EmployeeReviews.Dto;
using TigerCS.Web.Services.Api;

namespace TigerCS.Web.Pages.Account;

/// <summary>
/// "Rating Activation": a Customer Service department employee generates the activation code for a rating tablet assigned to them. The code is shown once, in the
/// response to the post that created it (never redirected, stored in TempData or logged). The page sends no employee id; the Api takes the
/// employee from the sign-in.
/// </summary>
public sealed class RatingActivationModel(EmployeeReviewsApiClient api) : PageModel
{
    public IReadOnlyList<MyReviewTabletDto> Tablets { get; private set; } = [];

    public MyActivationCodeDto? Issued { get; private set; }

    public string? ErrorMessage { get; private set; }

    /// <summary>False when the Api says this employee is not Customer Service, or the tablets could not be read: no form is offered.</summary>
    public bool Loaded { get; private set; }

    public string ActivationUrl(string code) => $"{Request.Scheme}://{Request.Host}/EmployeeReviews/Activate#code={code}";

    public async Task OnGetAsync(CancellationToken cancellationToken) => await LoadAsync(cancellationToken);

    public async Task<IActionResult> OnPostAsync(Guid? deviceId, bool confirmReplace, CancellationToken cancellationToken)
    {
        var result = await api.GenerateMyActivationCodeAsync(new GenerateMyActivationCodeRequestDto(deviceId, confirmReplace), cancellationToken);
        if (result.IsSuccess)
        {
            Issued = result.Value;
        }
        else
        {
            ErrorMessage = result.Detail ?? "The activation code could not be generated. Try again.";
        }

        await LoadAsync(cancellationToken);
        return Page();
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var result = await api.GetMyTabletsAsync(cancellationToken);
        if (result.IsSuccess)
        {
            Tablets = result.Value?.Tablets ?? [];
            Loaded = true;
        }
        else
        {
            ErrorMessage ??= result.Outcome == ApiOutcome.Forbidden
                ? "Rating Activation is for Customer Service department employees."
                : "Your rating tablet could not be loaded. Try again.";
        }
    }
}

using TigerCS.Domain.Modules.IdentityAndAccess.Permissions;
using Microsoft.AspNetCore.Authentication.Cookies;
using TigerCS.Infrastructure.Http;
using TigerCS.Web.Models;
using TigerCS.Web.Services;
using TigerCS.Web.Services.Api;
using TigerCS.Web.Services.Auth;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(TimeProvider.System);

builder.Services.AddRazorPages(options =>
{
    // Every page requires sign-in by default; only Login/Index/AccessDenied
    // (and the anonymous health check below) opt out.
    options.Conventions.AuthorizeFolder("/");
    options.Conventions.AllowAnonymousToPage("/Login");
    options.Conventions.AllowAnonymousToPage("/Index");
    options.Conventions.AllowAnonymousToPage("/AccessDenied");
    // Genesys Secure Screen Pop: opened in a browser with no TigerCS cookie;
    // the one-time token it carries is what signs the agent in.
    options.Conventions.AllowAnonymousToPage("/ScreenPop");
    // Customer satisfaction review: opened from an email link by a customer with no TigerCS login. The opaque token is the
    // credential and TigerCS.Api validates it on every call; a GET never saves anything.
    options.Conventions.AllowAnonymousToPage("/Review");
    // Employee review tablets: a kiosk with no TigerCS login. The tablet's own activation credential (an HttpOnly cookie, checked by
    // TigerCS.Api on every call) is its identity; the dashboard pages in the same folder keep the default sign-in requirement.
    options.Conventions.AllowAnonymousToPage("/EmployeeReviews/Tablet");
    options.Conventions.AllowAnonymousToPage("/EmployeeReviews/Activate");

    // Administration area: System Administrator only. This only decides what
    // the Web renders — every api/admin/* endpoint enforces the same policy
    // server-side, so hiding the pages is never the actual protection.
    options.Conventions.AuthorizeFolder("/Admin", AdministrationPolicy.Name);

    // Reports: the CS Manager tier (CS Manager, General Manager, Chairman/
    // CEO, System Administrator). Same principle as /Admin — the Api's
    // ReportsRead policy is the real protection.
    options.Conventions.AuthorizeFolder("/Reports", ReportsPolicy.Name);

    // Campaign Tracking: the report and the campaign mapping each have their own permission. The Api is the real protection.
    options.Conventions.AuthorizePage("/CampaignTracking/Index", CampaignTrackingPolicy.ViewName);
    options.Conventions.AuthorizePage("/CampaignTracking/Details", CampaignTrackingPolicy.ViewName);
    options.Conventions.AuthorizePage("/CampaignTracking/Mapping", CampaignTrackingPolicy.ManageName);

    // Management Dashboard: CS Manager, General Manager, Chairman/CEO, System Administrator - role-only. The Api policy + service are the real protection.
    options.Conventions.AuthorizeFolder("/ManagementDashboard", ManagementDashboardPolicy.Name);
    options.Conventions.AuthorizePage("/NewTicket", TicketCreationPolicy.NewTicketPagePolicy);

    // Administration -> Collections Tower Assignments: served at /Admin/CollectionsTowerAssignments but the page file lives in
    // Pages/Collections, so the /Admin folder's System-Administrator-only rule does not apply to it. It has its own gate: the Collections
    // managers and the System Administrator. The Api (CollectionsTeam.CanManageTowersAsync) is the real protection.
    options.Conventions.AuthorizePage("/Collections/TowerAssignments", TowerAssignmentsPolicy.Name);

    // The Collections module: every page under /Collections needs module access (System Administrator / CS Manager, or an explicit
    // grant). It combines with the page-specific gates above (both must pass). The Api enforces the same rule on the module's
    // endpoints, so this only decides what the Web renders.
    options.Conventions.AuthorizeFolder("/Collections", CollectionsAccessRequirement.PolicyName);

    // The History page is now the Campaign List (/Collections/CampaignList). The former URLs keep working so bookmarks and links already sent still open it.
    options.Conventions.AddPageRoute("/Collections/CampaignHistory", "Collections/CampaignHistory");
    options.Conventions.AddPageRoute("/Collections/CampaignHistoryDetails", "Collections/CampaignHistory/{id:guid}");
});
builder.Services.AddHttpContextAccessor();

builder.Services.Configure<TigerCsApiOptions>(builder.Configuration.GetSection(TigerCsApiOptions.SectionName));
var apiBaseUrl = builder.Configuration.GetSection(TigerCsApiOptions.SectionName)["BaseUrl"]
    ?? throw new InvalidOperationException("TigerCsApi:BaseUrl is not configured.");

// Bridges the Web app's own session to TigerCS.Api: the browser only ever
// sees this app's encrypted, HttpOnly cookie (below); the Api's JWT lives
// server-side inside that cookie's claims and is attached to every
// outgoing call here, never sent to the client as readable data.
builder.Services.AddTransient<BearerTokenHandler>();
builder.Services.AddScoped<TicketNameResolver>();
builder.Services.AddScoped<ViewerAccessService>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, ViewerPermissionHandler>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, ManagementDashboardPageHandler>();
builder.Services.AddScoped<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, CollectionsAccessHandler>();

// AuthApiClient signs in/out and changes the caller's own password. Login
// and Screen Pop run before any session exists (the handler then attaches
// nothing); logout and change-password run inside one and need the token.
builder.Services.AddHttpClient<AuthApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();

// The public review page calls anonymous endpoints: no session exists, so no bearer handler.
builder.Services.AddHttpClient<ReviewsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl));

// The employee review tablet is anonymous too: its device token (from the tablet's own cookie) is sent as a header per call.
builder.Services.AddHttpClient<EmployeeReviewTabletApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl));
builder.Services.AddHttpClient<EmployeeReviewsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();

// Every other client calls authenticated endpoints.
builder.Services.AddHttpClient<TicketsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<TicketSlaApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<PendingCustomerInteractionsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<UsersApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<IntakeRecordsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CustomerLookupApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CrmBuyerLookupApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CategoriesApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<DepartmentsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<ChannelsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CustomerHistoryApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CustomersApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CustomerUnitsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CustomerContactApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<ProjectCatalogApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
// The receivables read runs two PACT report procedures concurrently; the API's request budget is
// CollectionsSource:PactReceivables:CommandTimeoutSeconds + 30 s (150 s by default), so the Web
// timeout must exceed it or the Web client gives up before the API can answer.
builder.Services.AddHttpClient<CollectionsApiClient>(client => { client.BaseAddress = new Uri(apiBaseUrl); client.Timeout = TimeSpan.FromSeconds(180); })
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<TowerAssignmentsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddScoped<CustomerPaymentPanelLoader>();
// Customer Details · Documents tab. Downloads buffer a CRM file (up to Crm:MaxDocumentBytes), so the timeout is the Api's CRM budget.
builder.Services.AddHttpClient<CustomerDocumentsApiClient>(client => { client.BaseAddress = new Uri(apiBaseUrl); client.Timeout = TimeSpan.FromSeconds(90); })
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddScoped<CustomerDocumentsPanelLoader>();
// Customer Details · Messages History tab (CRM message history, read live through the Api; nothing stored in Web).
builder.Services.AddHttpClient<CustomerMessagesApiClient>(client => { client.BaseAddress = new Uri(apiBaseUrl); client.Timeout = TimeSpan.FromSeconds(60); })
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddScoped<CustomerMessagesPanelLoader>();
builder.Services.AddHttpClient<DashboardApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<AdminApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<ManagementDashboardApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<ReportsApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<CampaignTrackingApiClient>(client => { client.BaseAddress = new Uri(apiBaseUrl); client.Timeout = TimeSpan.FromSeconds(180); })
    .AddHttpMessageHandler<BearerTokenHandler>();
builder.Services.AddHttpClient<RequestTypesApiClient>(client => client.BaseAddress = new Uri(apiBaseUrl))
    .AddHttpMessageHandler<BearerTokenHandler>();

// Genesys Cloud embeds this site cross-origin, so its cookies are SameSite=None and therefore must be Secure (HTTPS). Development (local HTTP, and the
// in-process test host, which runs as Development) keeps the request's own scheme; every other environment requires HTTPS.
var embeddedCookieSecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        // Standard ASP.NET Core cookie authentication: encrypted via Data
        // Protection and HttpOnly by default. No prior cookie-auth pattern
        // exists anywhere in this solution (confirmed before writing this),
        // so this is the platform's own mechanism, not a custom scheme.
        options.Cookie.Name = "TigerCS.Web.Auth";
        options.Cookie.HttpOnly = true;
        // Genesys Cloud embeds this site from a different origin.
        // Cross-site cookies require SameSite=None AND Secure (HTTPS).
        options.Cookie.SameSite = SameSiteMode.None;
        options.Cookie.SecurePolicy = embeddedCookieSecurePolicy;
        options.LoginPath = "/Login";
        options.AccessDeniedPath = "/AccessDenied";
        options.ExpireTimeSpan = TimeSpan.FromMinutes(60);
        // Sliding is off: TigerCS.Api's JWT has a fixed lifetime and no
        // refresh endpoint, so the cookie's own expiry (set per sign-in to
        // the token's exact ExpiresAtUtc) must not silently outlive it.
        options.SlidingExpiration = false;
    });

builder.Services.AddAuthorization(options =>
{
    // Page gates follow the same decision as the Api: the role rule or an explicit grant, and never a denial. Display-side only.
    options.AddPolicy(AdministrationPolicy.Name, policy => policy.RequireAuthenticatedUser().AddRequirements(
        new ViewerPermissionRequirement([AdministrationPolicy.RequiredRole], Permissions.AdminUsersView, Permissions.AdminConfigurationView)));
    options.AddPolicy(ReportsPolicy.Name, policy => policy.RequireAuthenticatedUser().AddRequirements(
        new ViewerPermissionRequirement(ReportsPolicy.AllowedRoles, Permissions.ReportsView)));
    options.AddPolicy(ManagementDashboardPolicy.Name, ManagementDashboardPolicy.Configure);
    options.AddPolicy(TicketCreationPolicy.NewTicketPagePolicy, policy => policy.RequireAuthenticatedUser()
        .RequireAssertion(context => !context.User.IsInRole(TigerCS.Domain.Modules.IdentityAndAccess.Roles.Management)));
    options.AddPolicy(CampaignTrackingPolicy.ViewName, policy => policy.RequireAuthenticatedUser().AddRequirements(
        new ViewerPermissionRequirement(CampaignTrackingPolicy.ViewRoles, Permissions.CampaignTrackingView)));
    options.AddPolicy(CampaignTrackingPolicy.ManageName, policy => policy.RequireAuthenticatedUser().AddRequirements(
        new ViewerPermissionRequirement(CampaignTrackingPolicy.ManageRoles, Permissions.CampaignTrackingManage)));
    options.AddPolicy(CollectionsAccessRequirement.PolicyName, policy => policy.RequireAuthenticatedUser().AddRequirements(new CollectionsAccessRequirement()));
    options.AddPolicy(TowerAssignmentsPolicy.Name, policy => policy.RequireAuthenticatedUser().AddRequirements(
        new ViewerPermissionRequirement(TowerAssignmentsPolicy.AllowedRoles, Permissions.CollectionsEdit)));
});

builder.Services.AddAntiforgery(options =>
{
    options.Cookie.Name = "TigerCS.Web.Antiforgery";
    options.Cookie.SameSite = SameSiteMode.None;
    options.Cookie.SecurePolicy = embeddedCookieSecurePolicy;
    options.Cookie.HttpOnly = true;
});



var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

// Permit embedding only from our own origin and the approved Genesys Cloud region.
// X-Frame-Options: SAMEORIGIN is incompatible with cross-origin embedding.
// This middleware controls app-generated headers; IIS or a proxy may still
// inject headers later and must be checked separately after deployment.
const string ticketingCsp =
    "default-src 'self'; " +
    "script-src 'self'; " +
    "style-src 'self'; " +
    "img-src 'self' data:; " +
    "font-src 'self'; " +
    "connect-src 'self'; " +
    "object-src 'none'; " +
    "base-uri 'none'; " +
    "form-action 'self'; " +
    "frame-ancestors 'self' https://apps.mypurecloud.de";

app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        context.Response.Headers.Remove("X-Frame-Options");
        context.Response.Headers["Content-Security-Policy"] = ticketingCsp;
        return Task.CompletedTask;
    });

    await next();
});

// An agent who clicks Customers twice, presses Enter twice on its filter, or
// navigates away mid-load makes the browser reset the first connection. That
// cancels this request's RequestAborted, which cancels the outbound call to
// TigerCS.Api (and, there, the Customers query itself). The resulting
// TaskCanceledException is expected: it is logged at Debug and answered 499
// rather than left unhandled to be logged as an application error and turned
// into a 500 for a browser that stopped listening. Anything that is not a
// client disconnect is untouched and still surfaces as the failure it is.
app.UseTigerCsClientDisconnectHandling();

app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();

// The former standalone Pending Customer Interactions page is now the
// Pending Interactions view of the Tickets workspace. Old links and
// bookmarks land there with their filters intact (the parameter names are
// unchanged); nothing is rendered at the old address.
app.MapGet("/PendingCustomerInteractions", (HttpRequest request) =>
{
    var query = QueryString.Create(TicketsViews.QueryKey, TicketsView.Pending.Key());
    foreach (var (key, values) in request.Query)
    {
        if (string.Equals(key, TicketsViews.QueryKey, StringComparison.OrdinalIgnoreCase)) continue;
        foreach (var value in values)
        {
            if (value is not null) query = query.Add(key, value);
        }
    }

    return Results.Redirect($"/Tickets{query}", permanent: true);
});

// The version carries the git commit when published with -p:SourceRevisionId (tools/build-release.sh, tools/deploy/Publish-TigerCS.ps1), so a deployed Web can be
// compared with the deployed Api (GET /health on each) and with tools/verify-deployed-fixes.sh. Anonymous and contains no secrets.
app.MapGet("/health", () => Results.Ok(new { status = "healthy", version = TigerCS.Web.BuildInfo.Version })).AllowAnonymous();

app.Run();

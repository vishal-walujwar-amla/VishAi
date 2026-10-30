using Hangfire.Dashboard;

namespace ReportScheduler.Services;

/// <summary>
/// Only signed-in administrators can open /hangfire (it can retry and delete jobs). The endpoint also calls RequireAuthorization(),
/// so anonymous users are redirected to /Login by the cookie handler before reaching this filter.
/// (Without a custom filter Hangfire would only allow local requests, which blocks Azure.)
/// </summary>
public sealed class HangfireDashboardAuthFilter : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context) =>
        context.GetHttpContext().User.IsInRole(ReportScheduler.Services.Users.Roles.Admin);
}

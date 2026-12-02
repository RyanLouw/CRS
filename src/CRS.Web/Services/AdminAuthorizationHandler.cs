using CRS.Core.DataAccess;
using CRS.Core.Helpers;
using Microsoft.AspNetCore.Authorization;

namespace CRS.Services;

public sealed class AdminRequirement : IAuthorizationRequirement
{
}

public sealed class AdminAuthorizationHandler(
    ADUsersDataAccess users,
    IConfiguration configuration,
    IHttpContextAccessor httpContextAccessor)
    : AuthorizationHandler<AdminRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        AdminRequirement requirement)
    {
        var userId = ClaimsHelpers.GetUserId(context.User);

        if (!userId.HasValue)
        {
            return;
        }

        var ct = httpContextAccessor.HttpContext?.RequestAborted
            ?? CancellationToken.None;

        var isAdmin = await users.IsAdminAsync(
            userId.Value,
            configuration["Authorization:AdminValue"],
            ct);

        if (isAdmin)
        {
            context.Succeed(requirement);
        }
    }
}
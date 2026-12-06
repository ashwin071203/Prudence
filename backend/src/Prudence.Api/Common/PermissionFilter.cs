using Prudence.Infrastructure.Security;

namespace Prudence.Api.Common;

public static class PermissionExtensions
{
    /// <summary>Requires an authenticated user acting in an organization and holding <paramref name="permission"/>.</summary>
    public static TBuilder RequirePermission<TBuilder>(this TBuilder builder, string permission) where TBuilder : IEndpointConventionBuilder =>
        builder.RequireAuthorization().AddEndpointFilter(async (ctx, next) =>
        {
            var actor = ctx.HttpContext.RequestServices.GetRequiredService<ICurrentActor>();
            if (actor.OrganizationId is null) return Problems.Forbidden("No active organization.");
            if (!actor.Has(permission)) return Problems.Forbidden($"Your role does not include the '{permission}' permission.");
            return await next(ctx);
        });
}

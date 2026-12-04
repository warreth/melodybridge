using MelodyBridge.Core;
using MelodyBridge.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace MelodyBridge.Server.Services;

/// <summary>
/// Requires a valid API key on every /api/v1 action, from X-Api-Key or a
/// bearer Authorization header. No key configured means every call is
/// refused: an open API is never the default.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ApiKeyAuthAttribute : Attribute, IAsyncAuthorizationFilter
{
    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var store = context.HttpContext.RequestServices.GetRequiredService<ApiKeyStore>();
        var expected = await store.GetKeyAsync(context.HttpContext.RequestAborted);
        var provided = ReadKey(context.HttpContext.Request);
        if (!ApiKeyStore.IsValid(expected, provided))
            context.Result = new UnauthorizedResult();
    }

    private static string? ReadKey(HttpRequest request)
    {
        if (request.Headers.TryGetValue("X-Api-Key", out var header)
            && !string.IsNullOrWhiteSpace(header))
        {
            return header.ToString().Trim();
        }
        var authorization = request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return authorization["Bearer ".Length..].Trim();
        return null;
    }
}

namespace Belot.WebApi;

using Microsoft.AspNetCore.Http;

internal sealed class TeamMatchV2IngressRateLimitMiddleware(
    RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        TeamMatchV2RateLimiter limiter)
    {
        using var attempt = limiter.AcquireIngress(
            context.Connection.RemoteIpAddress?.ToString());
        if (!attempt.IsAccepted)
        {
            await RateLimitDiagnostics.RejectAsync(
                context,
                attempt.Policy!,
                attempt.Partition!,
                attempt.RetryAfter);
            return;
        }

        await next(context);
    }
}

internal sealed class TeamMatchV2AuthenticatedRateLimitMiddleware(
    RequestDelegate next)
{
    public async Task InvokeAsync(
        HttpContext context,
        TeamMatchV2RateLimiter limiter)
    {
        var metadata = context.GetEndpoint()?.Metadata
            .GetMetadata<TeamMatchV2RateMetadata>();
        if (metadata is null)
        {
            await next(context);
            return;
        }

        var userId = context.User.FindFirst("sub")?.Value;
        if (context.User.Identity?.IsAuthenticated != true
            || string.IsNullOrWhiteSpace(userId))
        {
            await next(context);
            return;
        }

        using var attempt = limiter.AcquireAuthenticated(
            userId,
            metadata.Kind);
        if (!attempt.IsAccepted)
        {
            await RateLimitDiagnostics.RejectAsync(
                context,
                attempt.Policy!,
                attempt.Partition!,
                attempt.RetryAfter);
            return;
        }

        await next(context);
    }
}

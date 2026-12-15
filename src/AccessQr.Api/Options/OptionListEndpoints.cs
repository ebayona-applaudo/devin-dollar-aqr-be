using System.Globalization;
using AccessQr.Api.Errors;
using AccessQr.SharedKernel.Options;

namespace AccessQr.Api.Options;

public static class OptionListEndpoints
{
    public static IEndpointRouteBuilder MapOptionListEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/v1/options/{key}", async (string key, HttpContext context, IOptionListRegistry registry,
                CancellationToken cancellationToken) =>
            {
                var options = await registry.GetAsync(key, CultureInfo.CurrentUICulture.Name, cancellationToken);
                if (options is null)
                    await ApiErrorMiddleware.WriteErrorAsync(context, StatusCodes.Status404NotFound, "OPTION_LIST_NOT_FOUND");
                else
                    await TypedResults.Ok(options).ExecuteAsync(context);
            })
            .RequireAuthorization();
        return endpoints;
    }
}

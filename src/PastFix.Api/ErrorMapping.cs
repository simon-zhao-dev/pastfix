using PastFix.Assistant;
using PastFix.Core;

namespace PastFix.Api;

/// <summary>
/// Turns the core library's exceptions, and the assistant's "answers unavailable", into RFC 7807 problem responses.
/// Their messages are written to be safe to show, so they go straight into "detail".
/// </summary>
public sealed class ErrorMapping(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ItemNotFoundException ex)
        {
            await Problem(context, StatusCodes.Status404NotFound, ex.Message);
        }
        catch (ClientAccessException ex)
        {
            await Problem(context, StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (SearchUnavailableException ex)
        {
            await Problem(context, StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        catch (AnswersUnavailableException ex)
        {
            await Problem(context, StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
    }

    private static Task Problem(HttpContext context, int status, string detail) =>
        Results.Problem(detail: detail, statusCode: status).ExecuteAsync(context);
}

using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using SupermarketErp.Api.Features.Auth;
using SupermarketErp.Api.Features.Ecommerce;

namespace SupermarketErp.Api.Infrastructure;

public sealed class ApiExceptionMiddleware(
    RequestDelegate next,
    ILogger<ApiExceptionMiddleware> logger,
    IProblemDetailsService problemDetailsService)
{
    public async Task Invoke(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (InvalidCredentialsException ex)
        {
            await WriteError(context, StatusCodes.Status401Unauthorized, ex.Message);
        }
        catch (InvalidRefreshTokenException ex)
        {
            await WriteError(context, StatusCodes.Status401Unauthorized, ex.Message);
        }
        catch (LoginRateLimitExceededException ex)
        {
            context.Response.Headers.RetryAfter = ex.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await WriteError(context, StatusCodes.Status429TooManyRequests, ex.Message);
        }
        catch (RetryableWebhookException ex)
        {
            await WriteError(context, StatusCodes.Status503ServiceUnavailable, ex.Message);
        }
        catch (DomainValidationException ex)
        {
            await WriteError(context, StatusCodes.Status400BadRequest, ex.Message);
        }
        catch (ConflictException ex)
        {
            await WriteError(context, StatusCodes.Status409Conflict, ex.Message);
        }
        catch (BadHttpRequestException ex)
        {
            // Unreadable JSON or a missing body on a minimal-API endpoint: the client's mistake, not a server failure.
            await WriteError(context, ex.StatusCode is >= 400 and < 500 ? ex.StatusCode : StatusCodes.Status400BadRequest,
                "Malformed request body");
        }
        catch (Exception ex) when (IsConstraintViolation(ex))
        {
            await WriteError(context, StatusCodes.Status409Conflict, "The requested change conflicts with data that is already stored.");
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception while serving {Method} {Path}", context.Request.Method, context.Request.Path);
            await WriteError(context, StatusCodes.Status500InternalServerError, "Une erreur inattendue est survenue");
        }
    }

    /// <summary>
    /// A unique-key (2601, 2627) or foreign-key (547) violation. EF Core reports it wrapped in a
    /// <see cref="DbUpdateException"/>, so the SQL error is looked for in the exception and its inner exception.
    /// </summary>
    private static bool IsConstraintViolation(Exception exception) =>
        (exception as SqlException ?? (exception as DbUpdateException)?.InnerException as SqlException)
            is { Number: 2601 or 2627 or 547 };

    private async Task WriteError(HttpContext context, int status, string message)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        var reason = Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(status) is { Length: > 0 } phrase
            ? phrase
            : "Internal Server Error";
        context.Response.Clear();
        context.Response.StatusCode = status;
        await problemDetailsService.WriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails
            {
                Status = status,
                Title = reason,
                Detail = message,
                Instance = context.Request.Path,
                Extensions =
                {
                    ["timestamp"] = JavaInstantFormat.Format(DateTimeOffset.UtcNow),
                    ["message"] = message
                }
            }
        });
    }
}

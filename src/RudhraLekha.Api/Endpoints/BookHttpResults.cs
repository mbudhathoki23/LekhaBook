using Microsoft.AspNetCore.Http.HttpResults;

namespace RudhraLekha.Api.Endpoints;

/// <summary>Translate book errors to HTTP only for online saves. Sync reports errors per item.</summary>
internal static class BookHttpResults
{
    public static Results<Created<T>, Ok<T>, ValidationProblem, ProblemHttpResult> CreateFailure<T>(WriteResult result) =>
        result.Status switch
        {
            WriteStatus.Invalid => Invalid(result),
            WriteStatus.Forbidden => Forbidden(result.Error!),
            _ => Conflict(result.Error!),
        };

    public static Results<NoContent, NotFound, ProblemHttpResult> DeleteResult(WriteResult result) =>
        result.Status switch
        {
            WriteStatus.Saved or WriteStatus.Replayed => TypedResults.NoContent(),
            WriteStatus.NotFound => TypedResults.NotFound(),
            WriteStatus.Forbidden => Forbidden(result.Error!),
            _ => Conflict(result.Error!),
        };

    public static ValidationProblem Invalid(WriteResult result) =>
        TypedResults.ValidationProblem(result.Errors!.ToDictionary());

    public static ValidationProblem Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    public static ProblemHttpResult Forbidden(string detail) =>
        TypedResults.Problem(detail, statusCode: StatusCodes.Status403Forbidden);

    public static ProblemHttpResult Conflict(string detail) =>
        TypedResults.Problem(detail, statusCode: StatusCodes.Status409Conflict);
}

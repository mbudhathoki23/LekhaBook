using System.Net;
using System.Text.Json;
using RudhraLekha.Contracts;

namespace RudhraLekha.Web.Services;

/// <summary>Reads a shared statement or its files without putting the link token in an upstream URL.</summary>
internal sealed class PublicReportClient(IHttpClientFactory clients)
{
    private const string ReportPath = "/api/public/report";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    public Task<(PublicReportDto? Report, int Status)> ReadAsync(string token, CancellationToken ct) =>
        FetchAsync(token, ReportPath, ReadReportAsync, ct);

    private static async Task<PublicReportDto?> ReadReportAsync(HttpContent content, CancellationToken ct)
    {
        var report = await content.ReadFromJsonAsync<PublicReportDto>(Json, ct);
        // Nullable annotations on collection elements are not checked by the serializer.
        return report is null || report.Lines.Any(line => line is null || line.Files.Any(file => file is null))
            ? null
            : report;
    }

    public async Task<IResult> FileAsync(string token, Guid? attachmentId, CancellationToken ct)
    {
        var path = attachmentId is { } id ? $"{ReportPath}/files/{id}" : $"{ReportPath}/logo";
        var (file, status) = await FetchAsync<IResult>(token, path, ReadFileAsync, ct);
        return file ?? Results.StatusCode(status);

        async Task<IResult?> ReadFileAsync(HttpContent content, CancellationToken token)
        {
            var type = content.Headers.ContentType?.MediaType;
            if (type is null || !(attachmentId is null ? UploadRules.IsLogoType(type) : UploadRules.IsAttachmentType(type)))
            {
                return Results.NotFound();
            }

            // Images display inline. Preserve the original download name for a PDF.
            var name = UploadRules.IsLogoType(type) ? null
                : content.Headers.ContentDisposition?.FileNameStar ?? content.Headers.ContentDisposition?.FileName?.Trim('"');
            return Results.File(await content.ReadAsByteArrayAsync(token), type, name);
        }
    }

    private async Task<(T? Value, int Status)> FetchAsync<T>(
        string token, string path, Func<HttpContent, CancellationToken, Task<T?>> read, CancellationToken ct) where T : class
    {
        if (token.Length is 0 or > 100 || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return (null, StatusCodes.Status404NotFound);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add(ReportLinkHeaders.Token, token);
            using var client = clients.CreateClient("rudhralekha-api");
            using var response = await client.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (null, StatusCodes.Status404NotFound);
            }

            if (response.IsSuccessStatusCode && await read(response.Content, ct) is { } value)
            {
                return (value, StatusCodes.Status200OK);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            // A broken upstream response says nothing about whether the shared link has expired.
        }

        return (null, StatusCodes.Status503ServiceUnavailable);
    }
}

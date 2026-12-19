using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Localization;
using RudhraLekha.Application;
using RudhraLekha.Contracts;
using RudhraLekha.Domain;
using RudhraLekha.UI.Formatting;
using RudhraLekha.UI.Localization;
using RudhraLekha.Web.Components.PublicReport;

namespace RudhraLekha.Web.Services;

/// <summary>
/// The public side of a report link (decision D24): the page at /r/{token}, its logo and files, and the CSV export.
/// The browser only ever talks to this host, which reads the report from the API.
/// </summary>
public static class PublicReports
{
    internal const string Prefix = "/r";
    private const string RateLimitPolicy = "web-public-reports";

    public static IServiceCollection AddPublicReports(this IServiceCollection services) =>
        services.AddScoped<PublicReportClient>().AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Generous: one page with photos is many requests.
            o.AddPolicy(RateLimitPolicy, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1) }));
        });

    public static void MapPublicReports(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup(Prefix + "/{token}").RequireRateLimiting(RateLimitPolicy);

        // The address is the key, so keep it out of caches, search engines and the Referer header.
        group.AddEndpointFilter(async (context, next) =>
        {
            var headers = context.HttpContext.Response.Headers;
            headers.CacheControl = "no-store";
            headers["Referrer-Policy"] = "no-referrer";
            headers["X-Robots-Tag"] = "noindex, nofollow";
            headers.XContentTypeOptions = "nosniff";
            return await next(context);
        });

        group.MapGet("/", Page);
        group.MapGet("/csv", Csv);
        group.MapGet("/logo", (string token, PublicReportClient client, CancellationToken ct) =>
            client.FileAsync(token, null, ct));
        group.MapGet("/files/{attachmentId:guid}", (string token, Guid attachmentId, PublicReportClient client, CancellationToken ct) =>
            client.FileAsync(token, attachmentId, ct));
    }

    private static async Task<RazorComponentResult<PublicReportDocument>> Page(
        string token, HttpContext http, PublicReportClient client, CancellationToken ct)
    {
        var (report, status) = await client.ReadAsync(token, ct);
        return new RazorComponentResult<PublicReportDocument>(new Dictionary<string, object?>
        {
            [nameof(PublicReportDocument.Report)] = report,
            [nameof(PublicReportDocument.Unavailable)] = status == StatusCodes.Status503ServiceUnavailable,
            [nameof(PublicReportDocument.Token)] = token,
            [nameof(PublicReportDocument.SignedIn)] = http.User.Identity?.IsAuthenticated == true,
        })
        {
            StatusCode = status,
        };
    }

    private static async Task<IResult> Csv(
        string token, PublicReportClient client, IStringLocalizer<SharedResource> loc, CancellationToken ct)
    {
        var (report, status) = await client.ReadAsync(token, ct);
        if (report is null)
        {
            return Results.StatusCode(status);
        }

        // The byte-order mark makes Excel read Nepali and other scripts correctly.
        var csv = BuildCsv(report, loc);
        var preamble = Encoding.UTF8.Preamble;
        var bytes = new byte[preamble.Length + Encoding.UTF8.GetByteCount(csv)];
        preamble.CopyTo(bytes);
        Encoding.UTF8.GetBytes(csv, bytes.AsSpan(preamble.Length));
        return Results.File(bytes, "text/csv; charset=utf-8", $"statement-{report.GeneratedOn:yyyy-MM-dd}.csv");
    }

    /// <summary>The statement as comma-separated rows, with signed balances so a spreadsheet can use them.</summary>
    public static string BuildCsv(PublicReportDto report, IStringLocalizer<SharedResource> loc)
    {
        var calendar = report.Calendar == nameof(CalendarMode.AD) ? CalendarMode.AD : CalendarMode.BS;
        var isParty = report.PartyType is not null;
        var rows = new List<string?[]>();

        void Row(params string?[] cells) => rows.Add(cells);

        Row(report.CompanyName, report.Name);
        Row(
            loc["Common.Date"], loc["Ledger.Particulars"], loc["PublicReport.Details"], loc["Transactions.Form.ChequeNoLabel"],
            isParty ? loc["Ledger.GaveAdded"] : loc["Accounts.Detail.MoneyIn"],
            isParty ? loc["Ledger.GotReduced"] : loc["Accounts.Detail.MoneyOut"],
            loc["Common.Balance"]);
        Row(
            report.OpeningAsOf is { } asOf ? CalendarDates.Format(asOf, calendar) : null,
            loc["Ledger.OpeningBalance"], null, null, null, null, CsvText.Amount(report.OpeningBalance));
        foreach (var line in report.Lines)
        {
            var title = loc[MasterLabels.TransactionType(line.Type)].Value;
            Row(
                CalendarDates.Format(line.Date, calendar),
                line.VoucherNo.Length == 0 ? title : $"{title} #{line.VoucherNo}",
                string.Join(" · ", new[] { line.OtherAccount, line.Remarks }.Where(s => !string.IsNullOrWhiteSpace(s))),
                line.ChequeNo,
                line.Debit > 0 ? CsvText.Amount(line.Debit) : null,
                line.Credit > 0 ? CsvText.Amount(line.Credit) : null,
                CsvText.Amount(line.Balance));
        }

        return CsvText.Build(rows);
    }
}

using RudhraLekha.Contracts;
using RudhraLekha.UI.Services;

namespace RudhraLekha.Client;

/// <summary>Sends a file to the server to be read into tables (D26).</summary>
public sealed class ImportApi(RudhraLekhaApi api) : IImportService
{
    public Task<ApiResult<ImportFileDto>> ReadFileAsync(
        Guid companyId, Stream file, string fileName, CancellationToken cancellationToken = default) =>
        api.UploadAsync<ImportFileDto>(HttpMethod.Post, $"/api/companies/{companyId}/import/preview",
            file, fileName, "application/octet-stream", ImportLimits.MaxFileBytes, ct: cancellationToken);
}

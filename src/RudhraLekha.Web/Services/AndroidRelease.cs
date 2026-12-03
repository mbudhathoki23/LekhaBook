using System.Security.Cryptography;

namespace RudhraLekha.Web.Services;

internal sealed class AndroidRelease(IConfiguration configuration)
{
    public const string SignedFileName = "RudhraLekha-Signed.apk";

    private readonly string _path = Path.Combine(AppContext.BaseDirectory, "downloads", SignedFileName);
    private readonly Lazy<(long Bytes, string Sha256)?> _localMetadata = new(ReadLocalMetadata);

    public string? LocalPath => File.Exists(_path) ? _path : null;

    public Uri? ExternalUrl => configuration["AndroidDownload:ExternalSha256"] is { Length: 64 } checksum
        && checksum.All(Uri.IsHexDigit)
        && Uri.TryCreate(configuration["AndroidDownload:Url"], UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps ? url : null;

    public Uri? StoreUrl => Uri.TryCreate(configuration["AndroidDownload:PlayStoreUrl"], UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttps && url.Host == "play.google.com" ? url : null;

    public string? Version => LocalPath is not null ? _localVersion.Value : configuration["AndroidDownload:ExternalVersion"];

    private readonly Lazy<string?> _localVersion = new(() =>
    {
        var file = Path.Combine(AppContext.BaseDirectory, "downloads", "android-version.txt");
        return File.Exists(file) ? File.ReadAllText(file).Trim() : null;
    });

    public long? Bytes => LocalPath is not null
        ? _localMetadata.Value?.Bytes
        : configuration.GetValue<long?>("AndroidDownload:ExternalBytes");

    public string? Sha256 => LocalPath is not null
        ? _localMetadata.Value?.Sha256
        : configuration["AndroidDownload:ExternalSha256"];

    // Publish the checksum of the same file served by the download endpoint, once per process.
    private static (long, string)? ReadLocalMetadata()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "downloads", SignedFileName);
        if (!File.Exists(path)) return null;

        using var file = File.OpenRead(path);
        return (file.Length, Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant());
    }
}

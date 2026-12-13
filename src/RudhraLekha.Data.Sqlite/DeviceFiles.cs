using RudhraLekha.Contracts;

namespace RudhraLekha.Data.Sqlite;

/// <summary>File ownership follows the SQLite context, even if a different user signs in mid-operation.</summary>
internal sealed class DeviceFiles(string root)
{
    private string CompanyFolder(Guid companyId) => Path.Combine(root, companyId.ToString("N"));

    private string OwnedFolder(SqliteDbContext db, Guid companyId) =>
        Path.Combine(CompanyFolder(companyId), db.OwnerId?.ToString("N") ?? "local");

    public string NewReceiptPath(SqliteDbContext db, Guid companyId, string contentType) =>
        Path.Combine(OwnedFolder(db, companyId), $"{Guid.CreateVersion7():N}{UploadRules.Extension(contentType)}");

    public string NewLogoPath(SqliteDbContext db, Guid companyId, string contentType) =>
        Path.Combine(OwnedFolder(db, companyId), $"logo_{Guid.CreateVersion7():N}{UploadRules.Extension(contentType)}");

    public string? LogoPath(SqliteDbContext db, Guid companyId, string key)
    {
        if (!IsLogoKey(key)) return null;
        var owned = Path.Combine(OwnedFolder(db, companyId), key);
        // Earlier versions stored logos beside legacy receipts. Only delete files in the user's folder.
        return File.Exists(owned) ? owned : Path.Combine(CompanyFolder(companyId), key);
    }

    private static bool IsLogoKey(string key) => IsFileName(key) && key.StartsWith("logo_", StringComparison.Ordinal);

    private static bool IsFileName(string name) =>
        name.Length > 0 && name is not ("." or "..") && name == Path.GetFileName(name) && !Path.IsPathRooted(name);

    private bool OwnsReceipt(SqliteDbContext db, Guid companyId, string path)
    {
        var name = Path.GetFileName(path);
        return IsFileName(name) && Path.Combine(OwnedFolder(db, companyId), name) == path;
    }

    public bool CanReadReceipt(SqliteDbContext db, Guid companyId, string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;

        // Older versions put receipts directly in the company folder. Multiple users may still refer to one.
        var name = Path.GetFileName(path);
        var legacy = IsFileName(name) && Path.Combine(CompanyFolder(companyId), name) == path;
        return (legacy || OwnsReceipt(db, companyId, path)) && File.Exists(path);
    }

    /// <summary>Write to a fresh name. A failed database save must not replace or orphan a receipt.</summary>
    public static async Task SaveAsync(SqliteDbContext db, string path, byte[] bytes, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        try
        {
            await using (stream)
            {
                await stream.WriteAsync(bytes, ct);
            }

            // EF commits all tracked changes together, including both receipt metadata and its file index.
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    public void DeleteReceipt(SqliteDbContext db, Guid companyId, string path)
    {
        if (OwnsReceipt(db, companyId, path)) TryDelete(path);
    }

    public void DeleteLogo(SqliteDbContext db, Guid companyId, string? key)
    {
        if (key is not null && IsLogoKey(key)) TryDelete(Path.Combine(OwnedFolder(db, companyId), key));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

namespace RudhraLekha.Api.Endpoints;

/// <summary>
/// Storage and file naming shared by the attachment and logo endpoints (AGENT_PLAN § 7, D16).
/// </summary>
internal static class FileStore
{
    private static string _rootPath = Path.Combine(AppContext.BaseDirectory, "attachments");

    /// <summary>Sets the durable root directory for attachments and company logos (configured from Storage:RootPath in production).</summary>
    public static void ConfigureRootPath(string? rootPath)
    {
        if (!string.IsNullOrWhiteSpace(rootPath))
        {
            _rootPath = Path.GetFullPath(rootPath);
        }
    }

    /// <summary>Prefer the named part. Older clients send a single file under a different field name.</summary>
    public static IFormFile? UploadedFile(IFormCollection form) =>
        form.Files.GetFile("file") ?? (form.Files.Count > 0 ? form.Files[0] : null);

    public static string CompanyFolder(Guid companyId) =>
        Path.Combine(_rootPath, companyId.ToString());

    /// <summary>
    /// Where a stored file lives, or null if the key isn't a plain file name: a path (absolute or with "..") must
    /// never be able to reach another file on the server.
    /// </summary>
    public static string? StoragePath(Guid companyId, string key) =>
        key.Length > 0 && key is not ("." or "..") && key == Path.GetFileName(key)
            ? Path.Combine(CompanyFolder(companyId), key)
            : null;

    /// <summary>A new, unguessable file name that keeps the given extension.</summary>
    public static string NewKey(string extension) => $"{Guid.CreateVersion7()}{extension}";

    /// <summary>Leave a newly written file in place only if the database accepted it.</summary>
    public static async Task<TResult> SaveNewAsync<TResult>(
        Guid companyId, string key, IFormFile file, Func<Task<TResult>> commit, Func<TResult, bool> accepted)
    {
        var path = StoragePath(companyId, key)
            ?? throw new InvalidOperationException("A generated file name must be a plain file name.");
        Directory.CreateDirectory(CompanyFolder(companyId));
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var saved = false;
        try
        {
            await using (stream)
            {
                await file.CopyToAsync(stream);
            }

            var result = await commit();
            saved = accepted(result);
            return result;
        }
        finally
        {
            if (!saved) DeleteQuietly(companyId, key);
        }
    }

    /// <summary>
    /// Deletes a stored file on a best-effort basis. The database row is already changed, so a file that is missing
    /// or locked is not an error worth failing the request for.
    /// </summary>
    public static void DeleteQuietly(Guid companyId, string? key)
    {
        if (key is null || StoragePath(companyId, key) is not { } path)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

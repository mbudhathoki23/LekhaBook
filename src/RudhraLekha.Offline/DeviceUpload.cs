namespace RudhraLekha.Offline;

/// <summary>Read from the caller's current position, stopping at the first byte over the device limit.</summary>
internal static class DeviceUpload
{
    public static async Task<byte[]?> ReadAsync(Stream source, long limit, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (source.CanSeek)
        {
            var length = source.Length - source.Position;
            if (length > limit) return null;
            if (length <= 0) return [];
            var content = new byte[length];
            await source.ReadExactlyAsync(content, ct);
            return content;
        }

        using var copy = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var size = (int)Math.Min(buffer.Length, limit - copy.Length + 1);
            var read = await source.ReadAsync(buffer.AsMemory(0, size), ct);
            if (read == 0) return copy.ToArray();
            if (copy.Length + read > limit) return null;
            copy.Write(buffer, 0, read);
        }
    }
}

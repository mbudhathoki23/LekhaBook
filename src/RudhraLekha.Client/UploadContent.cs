using System.Net;

namespace RudhraLekha.Client;

/// <summary>
/// The caller owns the stream. Seekable uploads replay from their original offset after token refresh.
/// The HTTP client buffers a non-seekable source once within the limit for that endpoint.
/// </summary>
internal sealed class UploadContent(Stream source) : HttpContent
{
    private readonly long? _start = source.CanSeek ? source.Position : null;

    protected override bool TryComputeLength(out long length)
    {
        length = _start is { } start ? source.Length - start : 0;
        return _start.HasValue;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        if (_start is { } start && source.Position != start) source.Position = start;
        return source.CopyToAsync(stream, cancellationToken);
    }
}

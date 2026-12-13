using RudhraLekha.Contracts;

namespace RudhraLekha.UI.Services;

/// <summary>Shares in-flight downloads and the last 20 receipts within a circuit or app window.</summary>
public sealed class AttachmentContentCache(IAttachmentService attachments) : IDisposable
{
    private const int MaxEntries = 20;

    private readonly Lock _gate = new();
    private readonly OrderedDictionary<(Guid Company, Guid Id), Lazy<Task<ApiResult<AttachmentFile>>>> _entries = [];
    private readonly ISessionService? _session;
    private int _generation;

    public AttachmentContentCache(IAttachmentService attachments, ISessionService session) : this(attachments)
    {
        _session = session;
        session.Changed += OnSessionChanged;
    }

    internal event Action? Cleared;

    public async Task<ApiResult<AttachmentFile>> GetAsync(Guid companyId, Guid attachmentId)
    {
        var key = (companyId, attachmentId);
        Lazy<Task<ApiResult<AttachmentFile>>> download;
        int generation;
        lock (_gate)
        {
            generation = _generation;
            if (!_entries.TryGetValue(key, out download!))
            {
                // Publish the slot before any I/O. An offline read can finish synchronously.
                download = new(() => attachments.GetContentAsync(companyId, attachmentId));
                _entries.Add(key, download);
                if (_entries.Count > MaxEntries)
                {
                    _entries.RemoveAt(0);
                }
            }
        }

        var keep = false;
        try
        {
            var result = await download.Value;
            lock (_gate)
            {
                if (_generation != generation)
                {
                    return new(null, "The session changed while loading the attachment.", 403);
                }
            }

            keep = result.Ok && result.Value is not null;
            return result;
        }
        finally
        {
            if (!keep)
            {
                lock (_gate)
                {
                    // A later retry may already own this slot.
                    if (_entries.GetValueOrDefault(key) == download)
                    {
                        _entries.Remove(key);
                    }
                }
            }
        }
    }

    public void Invalidate(Guid companyId, Guid attachmentId)
    {
        lock (_gate)
        {
            _entries.Remove((companyId, attachmentId));
        }
    }

    private void OnSessionChanged(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            _generation++;
            _entries.Clear();
        }

        Cleared?.Invoke();
    }

    public void Dispose()
    {
        if (_session is not null)
        {
            _session.Changed -= OnSessionChanged;
        }
    }
}

using VardyParty.Kernel;
using StreamModel = VardyParty.Kernel.Stream;

namespace VardyParty.Streaming;

/// <summary>
/// Pages merged into another row's channel ("+N same stream"), one entry per page and chip however
/// often it is asked. The pool adds while progress reads and resets, so it takes its own lock.
/// </summary>
public sealed class SameStreamPages
{
    private readonly object _sync = new();
    private readonly List<StreamModel> _rows = [];

    public int Count
    {
        get
        {
            lock (_sync)
                return _rows.Count;
        }
    }

    public void Add(StreamModel row)
    {
        lock (_sync)
        {
            if (!_rows.Any(existing => CatalogRowIdentity.Same(existing, row)))
                _rows.Add(row);
        }
    }

    public void Clear()
    {
        lock (_sync)
            _rows.Clear();
    }
}

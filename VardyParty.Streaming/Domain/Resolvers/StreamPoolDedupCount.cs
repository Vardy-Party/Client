namespace VardyParty.Streaming;

/// <summary>
/// A healthy page that joined the pool without growing it was merged into an
/// existing entry (same resolved stream, or a proven mirror): it is the same
/// stream, so the overlay counts it as "+N same stream", not as another healthy row.
/// </summary>
public static class StreamPoolDedupCount
{
    public static bool WasMerged(int poolCountBefore, int poolCountAfter) =>
        poolCountAfter <= poolCountBefore;
}

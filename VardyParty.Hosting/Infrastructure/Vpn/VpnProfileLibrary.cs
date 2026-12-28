using System.Text.Json;
using VardyParty.Ports;

namespace VardyParty.Hosting;

/// <summary>
/// The list is one document in the vault. A vault that cannot be read is never written over,
/// so a passing storage fault loses nothing. Failures carry no profile content.
/// </summary>
public sealed class VpnProfileLibrary : IVpnProfileLibrary
{
    private readonly IVpnProfileVault _vault;
    private readonly IVpnProfileStore _active;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public VpnProfileLibrary(IVpnProfileVault vault, IVpnProfileStore active)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _active = active ?? throw new ArgumentNullException(nameof(active));
    }

    private sealed record Entry(string Id, string Name, string Conf)
    {
        /// <summary>This profile on other servers, newest last.</summary>
        public List<string>? Moved { get; init; }

        public bool Is(string conf) => Same(Conf, conf) || (Moved?.Exists(m => Same(m, conf)) ?? false);
    }

    /// <summary>The running form and the one being moved to, plus one to spare.</summary>
    private const int MovedForms = 3;

    public async Task<IReadOnlyList<SavedVpnProfile>> ListAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var active = await _active.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (CarryIn(entries, active))
            {
                await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
            }

            var inUse = string.IsNullOrWhiteSpace(active) ? null : Find(entries, active);
            return entries.ConvertAll(e => new SavedVpnProfile(e.Id, e.Name, e.Id == inUse?.Id)
            {
                OnRecommendedServer = e.Id == inUse?.Id && !Same(e.Conf, active!),
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddAsync(
        string conf,
        string? fileName = null,
        IVpnProfileNamePrompt? prompt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(conf);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
            // Before the new one replaces it: the profile already in use is kept too.
            var carried = CarryIn(entries, await _active.LoadAsync(cancellationToken).ConfigureAwait(false));
            if (Find(entries, conf) is not null)
            {
                if (carried)
                {
                    await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            var name = NameIn(conf) ?? Clean(Path.GetFileNameWithoutExtension(fileName));
            if (name is null)
            {
                var suggestion = "Profile " + (entries.Count + 1);
                var typed = prompt is null
                    ? null
                    : await prompt.AskAsync(suggestion, cancellationToken).ConfigureAwait(false);
                name = Clean(typed) ?? suggestion;
            }

            entries.Add(NewEntry(entries, conf, name));
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
            return entries.Find(e => e.Id == id)?.Conf;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var entry = entries.Find(e => e.Id == id);
            if (entry is null)
            {
                return;
            }

            entries.Remove(entry);
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);

            // Otherwise the next list would carry the removed profile straight back in.
            var active = await _active.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(active) && entry.Is(active))
            {
                await _active.ClearAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task KeepServerVariantAsync(string running, string moved, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var index = entries.FindIndex(e => e.Is(running));
            if (index < 0)
            {
                return;
            }

            var entry = entries[index];
            // The running form and the one being moved to go last, so repeated failed moves never evict them.
            var forms = (entry.Moved ?? []).Where(m => !Same(m, running) && !Same(m, moved))
                .Append(running)
                .Append(moved)
                .Where(m => !Same(m, entry.Conf))
                .TakeLast(MovedForms)
                .ToList();
            entries[index] = entry with { Moved = forms };
            await WriteAsync(entries, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<string>> GetAllFormsAsync(string id, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var entries = await ReadAsync(cancellationToken).ConfigureAwait(false);
            var entry = entries.Find(e => e.Id == id);
            return entry is null ? [] : [entry.Conf, .. entry.Moved ?? []];
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>A device upgraded with one saved profile keeps it in the list.</summary>
    private static bool CarryIn(List<Entry> entries, string? active)
    {
        if (string.IsNullOrWhiteSpace(active) || Find(entries, active) is not null)
        {
            return false;
        }

        entries.Add(NewEntry(entries, active, NameIn(active) ?? "Saved profile"));
        return true;
    }

    /// <summary>A name the profile carries in a comment: <c># Name:</c>, else <c># Device:</c>.</summary>
    internal static string? NameIn(string conf)
    {
        foreach (var rawLine in conf.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith('#'))
            {
                continue;
            }

            var body = line.TrimStart('#').Trim();
            if (body.StartsWith("Name:", StringComparison.OrdinalIgnoreCase)
                || body.StartsWith("Name =", StringComparison.OrdinalIgnoreCase))
            {
                if (Clean(body[(body.IndexOfAny([':', '=']) + 1)..]) is { } name)
                {
                    return name;
                }
            }
        }

        return Clean(WireGuardConfDiagnostics.DescribeDeviceName(conf));
    }

    /// <summary>Same settings, whatever the comments, spacing or line endings.</summary>
    internal static bool Same(string left, string right) =>
        string.Equals(Settings(left), Settings(right), StringComparison.Ordinal);

    private static string Settings(string conf) =>
        string.Join('\n', conf.Split('\n')
            .Select(line => line.Trim().Replace(" ", "", StringComparison.Ordinal))
            .Where(line => line.Length > 0 && !line.StartsWith('#')));

    private static string? Clean(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        return trimmed.Length > SavedVpnProfile.MaxNameLength ? trimmed[..SavedVpnProfile.MaxNameLength].TrimEnd() : trimmed;
    }

    private static Entry? Find(List<Entry> entries, string conf) => entries.Find(e => e.Is(conf));

    private static Entry NewEntry(List<Entry> entries, string conf, string name)
    {
        var unique = name;
        for (var n = 2; entries.Exists(e => string.Equals(e.Name, unique, StringComparison.OrdinalIgnoreCase)); n++)
        {
            unique = name + " (" + n + ")";
        }

        return new Entry(Guid.NewGuid().ToString("N"), unique, conf);
    }

    private async Task<List<Entry>> ReadAsync(CancellationToken cancellationToken)
    {
        var text = await _vault.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(text) ?? [];
        }
        catch (JsonException)
        {
            // A parser message can quote the stored text, so it is dropped here.
            throw new IOException("The saved profiles could not be read.");
        }
    }

    private Task WriteAsync(List<Entry> entries, CancellationToken cancellationToken) =>
        _vault.WriteAsync(JsonSerializer.Serialize(entries), cancellationToken);
}

using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class LlmRegionPreferences(TimeProvider clock)
{
    internal static LlmRegionPreferences Shared { get; } = new(TimeProvider.System);
    private readonly Dictionary<(LlmProvider, string), (string Location, DateTimeOffset Learned)> entries = [];
    private readonly object sync = new();

    internal string? Get(LlmRoute route, int minutes)
    {
        var key = (route.Provider, route.Model);
        lock (sync)
        {
            if (!entries.TryGetValue(key, out var entry)) return null;
            if (clock.GetUtcNow() - entry.Learned < TimeSpan.FromMinutes(minutes)) return entry.Location;
            entries.Remove(key);
            return null;
        }
    }

    internal void Remember(LlmRoute route, string location)
    {
        lock (sync) entries[(route.Provider, route.Model)] = (location, clock.GetUtcNow());
    }

    internal void Forget(LlmRoute route, string location)
    {
        var key = (route.Provider, route.Model);
        lock (sync)
            if (entries.TryGetValue(key, out var entry) && entry.Location == location) entries.Remove(key);
    }
}

using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal sealed class LlmRegionPreferences(TimeProvider clock)
{
    internal static LlmRegionPreferences Shared { get; } = new(TimeProvider.System);
    private readonly Dictionary<(LlmProvider, string), (string Location, DateTimeOffset Until)> entries = [];
    private readonly object sync = new();

    internal string? Get(LlmRoute route)
    {
        var key = (route.Provider, route.Model);
        lock (sync)
        {
            if (!entries.TryGetValue(key, out var entry)) return null;
            if (clock.GetUtcNow() < entry.Until) return entry.Location;
            entries.Remove(key);
            return null;
        }
    }

    internal void Remember(LlmRoute route, string location)
    {
        lock (sync) entries[(route.Provider, route.Model)] = (location, clock.GetUtcNow().AddMinutes(10));
    }

    internal void Forget(LlmRoute route, string location)
    {
        var key = (route.Provider, route.Model);
        lock (sync)
            if (entries.TryGetValue(key, out var entry) && entry.Location == location) entries.Remove(key);
    }
}

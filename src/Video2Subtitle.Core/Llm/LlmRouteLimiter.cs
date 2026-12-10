using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.Core.Llm;

internal static class LlmRouteLimiter
{
    private sealed record RouteKey(LlmProvider Provider, string Location, string Model);
    private sealed class Gate
    {
        public int Active;
        public readonly List<int> Limits = [];
        public TaskCompletionSource Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private static readonly Dictionary<RouteKey, Gate> Routes = [];

    internal static async Task<IDisposable> EnterAsync(LlmRoute route, string location, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        // 订阅 CLI 的额度和限流按账号算，不分模型
        var key = route.Provider.UsesSubscription() ? new RouteKey(route.Provider, "", "") :
            new RouteKey(route.Provider, location, route.Model);
        Gate gate;
        lock (Routes)
        {
            if (!Routes.TryGetValue(key, out gate!)) Routes.Add(key, gate = new());
            gate.Limits.Add(limit);
        }
        try
        {
            while (true)
            {
                Task changed;
                lock (Routes)
                {
                    ct.ThrowIfCancellationRequested();
                    // 多个设置快照共存时，按仍在排队或执行的调用中最小的上限放行。
                    if (gate.Active < gate.Limits.Min())
                    {
                        gate.Active++;
                        return new Lease(key, gate, limit);
                    }
                    changed = gate.Changed.Task;
                }
                await changed.WaitAsync(ct);
            }
        }
        catch { Leave(key, gate, limit, acquired: false); throw; }
    }

    private static void Leave(RouteKey key, Gate gate, int limit, bool acquired)
    {
        lock (Routes)
        {
            if (acquired) gate.Active--;
            gate.Limits.Remove(limit);
            if (gate.Limits.Count == 0) Routes.Remove(key);
            else
            {
                gate.Changed.TrySetResult();
                gate.Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private sealed class Lease(RouteKey key, Gate gate, int limit) : IDisposable
    {
        public void Dispose() => Leave(key, gate, limit, acquired: true);
    }
}

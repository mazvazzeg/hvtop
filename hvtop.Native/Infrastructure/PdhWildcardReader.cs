namespace hvtop.Native;

// Owned by one collector. Views can aggregate the same raw sample under different names.
internal sealed class PdhWildcardReader : IDisposable
{
    private readonly Dictionary<string, Dictionary<string, Reading>> paths = new(StringComparer.OrdinalIgnoreCase);
    private PdhQuery? query;
    private long? lastExpansion;

    public void Register((string Name, string Path)[] specs)
    {
        foreach (var (_, path) in specs)
            paths.TryAdd(path, new(StringComparer.OrdinalIgnoreCase));
    }

    public void Collect(bool refresh)
    {
        if (refresh || lastExpansion is null || Stopwatch.GetElapsedTime(lastExpansion.Value) >= TimeSpan.FromSeconds(10))
        {
            query ??= new PdhQuery();
            foreach (var (wildcard, counters) in paths)
                Reconcile(wildcard, counters, query);
            lastExpansion = Stopwatch.GetTimestamp();
        }

        if (query is null || !paths.Values.Any(counters => counters.Count > 0))
            return;

        try
        {
            query.Collect();
        }
        catch (InvalidOperationException)
        {
            // Do not publish stale rates. Reopen and prime the query next time.
            Dispose();
            return;
        }

        foreach (var counters in paths.Values)
            foreach (var reading in counters.Values)
                reading.Value = reading.Counter.Read();
    }

    private static void Reconcile(string wildcard, Dictionary<string, Reading> counters, PdhQuery query)
    {
        var current = new HashSet<string>(Native.ExpandWildcardPath(wildcard), StringComparer.OrdinalIgnoreCase);
        foreach (var path in counters.Keys)
        {
            if (current.Contains(path)) continue;
            Native.PdhRemoveCounter(counters[path].Counter.Handle);
            counters.Remove(path);
        }

        foreach (var path in current)
        {
            if (counters.ContainsKey(path)) continue;
            var open = path.IndexOf('(');
            var close = path.LastIndexOf(')');
            if (open < 0 || close <= open + 1) continue;
            if (query.TryAdd(path) is { } counter)
                counters.Add(path, new Reading(counter, path[(open + 1)..close]));
        }
    }

    public Dictionary<string, PdhWildcardGroupResult> ReadMany(
        (string Name, string Path)[] specs, Func<string, string> normalizeInstance)
    {
        var results = new Dictionary<string, PdhWildcardGroupResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, path) in specs)
        {
            if (!results.TryGetValue(name, out var group))
            {
                group = new(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
                results.Add(name, group);
            }

            foreach (var reading in paths[path].Values)
            {
                var instance = normalizeInstance(reading.Instance);
                if (string.IsNullOrWhiteSpace(instance)) continue;
                group.InstanceCounts[instance] = group.InstanceCounts.GetValueOrDefault(instance) + 1;
                if (!double.IsNaN(reading.Value))
                    group.Values[instance] = group.Values.GetValueOrDefault(instance) + reading.Value;
            }
        }
        return results;
    }

    public void Dispose()
    {
        query?.Dispose();
        query = null;
        lastExpansion = null;
        foreach (var counters in paths.Values)
            counters.Clear();
    }

    private sealed class Reading(Counter counter, string instance)
    {
        public Counter Counter { get; } = counter;
        public string Instance { get; } = instance;
        public double Value { get; set; } = double.NaN;
    }
}

internal sealed record PdhWildcardGroupResult(Dictionary<string, double> Values, Dictionary<string, int> InstanceCounts);

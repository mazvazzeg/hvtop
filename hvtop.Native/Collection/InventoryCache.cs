namespace hvtop.Native;

// Only the sampling thread publishes results. Workers build independent snapshots.
internal sealed class InventoryCache<T>(T initial, TimeSpan interval, TimeSpan retry, Func<CancellationToken, T> load)
    where T : class
{
    private Task<(T? Value, string? Error, long Finished)>? pending;
    private long? finished;
    private bool failed;

    public T Current { get; private set; } = initial;
    public bool Refreshing => pending is not null;

    public void Start(bool force, CancellationToken token)
    {
        if (pending is not null || token.IsCancellationRequested)
            return;
        if (!force && finished.HasValue && Stopwatch.GetElapsedTime(finished.Value) < (failed ? retry : interval))
            return;

        pending = Task.Run(() => Refresh(token));
    }

    private (T?, string?, long) Refresh(CancellationToken token)
    {
        try
        {
            return (load(token), null, Stopwatch.GetTimestamp());
        }
        catch (Exception ex)
        {
            return (null, ex.Message, Stopwatch.GetTimestamp());
        }
    }

    public void Poll(bool wait, Action<string> warn)
    {
        if (pending is null || (!wait && !pending.IsCompleted))
            return;

        var result = pending.GetAwaiter().GetResult();
        pending = null;
        finished = result.Finished;
        if (result.Value is not null)
            Current = result.Value;
        else if (!failed)
            warn(result.Error ?? "Inventory unavailable");
        failed = result.Value is null;
    }
}

using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Meridian.Tests")]

// One instance per API process. Only authenticated site identifiers enter the queue.
internal sealed class FairSlots(TimeSpan maxWait)
{
    private const int Capacity = 3;
    private const int QueuePerSite = 3;
    private readonly Lock gate = new();
    private readonly Dictionary<string, int> active = new();
    private readonly List<Waiter> queue = [];

    private sealed class Waiter(string site)
    {
        public string Site { get; } = site;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<bool> EnterAsync(string site, CancellationToken ct)
    {
        Waiter waiter;
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            if (active.Values.Sum() < Capacity)
            {
                active[site] = active.GetValueOrDefault(site) + 1;
                return true;
            }
            if (queue.Count(w => w.Site == site) >= QueuePerSite) return false;
            waiter = new(site);
            queue.Add(waiter);
        }

        try
        {
            await waiter.Ready.Task.WaitAsync(maxWait, ct);
            return true;
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
            lock (gate)
            {
                // Release may already have reserved a slot while cancellation was in flight.
                if (!queue.Remove(waiter)) HandOff(site);
            }
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    public void Release(string site)
    {
        lock (gate) HandOff(site);
    }

    private void HandOff(string site)
    {
        active[site]--;
        // MinBy keeps the earliest arrival among sites with equal occupancy.
        var next = queue.MinBy(w => active.GetValueOrDefault(w.Site));
        if (next is null) return;
        queue.Remove(next);
        active[next.Site] = active.GetValueOrDefault(next.Site) + 1;
        next.Ready.SetResult();
    }
}

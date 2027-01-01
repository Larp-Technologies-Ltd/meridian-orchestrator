using Xunit;

namespace Meridian.Tests;

public sealed class FairSlotsTests
{
    [Fact]
    public async Task PrefersSiteWithFewerActiveRequests()
    {
        var slots = new FairSlots(TimeSpan.FromSeconds(5));
        Assert.True(await slots.EnterAsync("law", default));
        Assert.True(await slots.EnterAsync("law", default));
        Assert.True(await slots.EnterAsync("law", default));

        var lawWaiter = slots.EnterAsync("law", default);
        var techWaiter = slots.EnterAsync("tech", default);
        slots.Release("law");

        Assert.True(await techWaiter.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(lawWaiter.IsCompleted);
        slots.Release("law");
        Assert.True(await lawWaiter);
    }

    [Fact]
    public async Task EqualPriorityWaitersAreServedFifo()
    {
        var slots = new FairSlots(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 3; i++)
            Assert.True(await slots.EnterAsync("law", default));

        var first = slots.EnterAsync("tech", default);
        var second = slots.EnterAsync("tech", default);
        slots.Release("law");
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(second.IsCompleted);
        slots.Release("tech");
        Assert.True(await second);
    }

    [Fact]
    public async Task FullQueueDoesNotBlockOtherSites()
    {
        var slots = new FairSlots(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 3; i++)
            Assert.True(await slots.EnterAsync("law", default));

        var lawWaiters = Enumerable.Range(0, 3)
            .Select(_ => slots.EnterAsync("law", default)).ToArray();
        Assert.False(await slots.EnterAsync("law", default).WaitAsync(TimeSpan.FromSeconds(1)));
        var hygiene = slots.EnterAsync("hygiene", default);
        var tech = slots.EnterAsync("tech", default);
        Assert.False(hygiene.IsCompleted);
        slots.Release("law");
        Assert.True(await hygiene);
        Assert.False(tech.IsCompleted);
        slots.Release("law");
        Assert.True(await tech);
        Assert.All(lawWaiters, waiter => Assert.False(waiter.IsCompleted));
        foreach (var waiter in lawWaiters)
        {
            slots.Release("law");
            Assert.True(await waiter);
        }
    }

    [Fact]
    public async Task CancellationThrowsOperationCanceledException()
    {
        var slots = new FairSlots(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 3; i++)
            Assert.True(await slots.EnterAsync("law", default));
        using var cts = new CancellationTokenSource();
        var waiting = slots.EnterAsync("law", cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        slots.Release("law");
        Assert.True(await slots.EnterAsync("tech", default).WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task CancellationRacingWithHandOffPreservesCapacity()
    {
        var slots = new FairSlots(TimeSpan.FromSeconds(5));
        var timeout = TimeSpan.FromSeconds(1);
        for (var round = 0; round < 100; round++)
        {
            for (var i = 0; i < 3; i++)
                Assert.True(await slots.EnterAsync("law", default).WaitAsync(timeout));

            using var cts = new CancellationTokenSource();
            var contender = slots.EnterAsync("tech", cts.Token);
            var next = slots.EnterAsync("hygiene", default);
            var release = Task.Run(() => slots.Release("law"));
            cts.Cancel();
            await release;

            try
            {
                Assert.True(await contender.WaitAsync(timeout));
                Assert.False(next.IsCompleted);
                slots.Release("tech");
            }
            catch (OperationCanceledException) when (contender.IsCanceled)
            {
                // Cancellation won; the successor must get the slot without another release.
            }

            Assert.True(await next.WaitAsync(timeout));
            var fourth = slots.EnterAsync("tech", default);
            Assert.False(fourth.IsCompleted);
            slots.Release("hygiene");
            Assert.True(await fourth.WaitAsync(timeout));
            slots.Release("tech");
            slots.Release("law");
            slots.Release("law");
        }
    }

    [Fact]
    public async Task TimeoutReturnsFalseAndReleaseRestoresCapacity()
    {
        var slots = new FairSlots(TimeSpan.FromMilliseconds(50));
        for (var i = 0; i < 3; i++)
            Assert.True(await slots.EnterAsync("law", default));

        Assert.False(await slots.EnterAsync("tech", default));
        slots.Release("law");
        Assert.True(await slots.EnterAsync("hygiene", default).WaitAsync(TimeSpan.FromSeconds(1)));
    }
}

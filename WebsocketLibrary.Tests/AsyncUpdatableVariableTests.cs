using System.Collections.Concurrent;
using LucHeart.WebsocketLibrary.Updatables;

namespace LucHeart.WebsocketLibrary.Tests;

public class AsyncUpdatableVariableTests
{
    /// <summary>
    /// The first notification is slow. Fired one task per change, the later ones would overtake it
    /// and a subscriber would end on a stale state.
    /// </summary>
    [Test]
    public async Task Notifications_ArriveInTheOrderTheValuesWereSet()
    {
        var variable = new AsyncUpdatableVariable<int>(0);
        var seen = new ConcurrentQueue<int>();

        await variable.Updated.SubscribeAsync(async value =>
        {
            if (value == 1) await Task.Delay(100);
            seen.Enqueue(value);
        });

        for (var i = 1; i <= 50; i++) variable.Value = i;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (seen.Count < 50 && DateTime.UtcNow < deadline) await Task.Delay(10);

        await Assert.That(seen.ToArray()).IsEquivalentTo(Enumerable.Range(1, 50),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ThrowingSubscriber_DoesNotStopLaterNotifications()
    {
        var variable = new AsyncUpdatableVariable<int>(0);
        var seen = new ConcurrentQueue<int>();

        await variable.Updated.SubscribeAsync(value =>
        {
            seen.Enqueue(value);
            if (value == 1) throw new InvalidOperationException("subscriber failure");
            return Task.CompletedTask;
        });

        variable.Value = 1;
        variable.Value = 2;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (seen.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(10);

        await Assert.That(seen.ToArray()).IsEquivalentTo(new[] { 1, 2 },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task SettingTheSameValue_DoesNotNotify()
    {
        var variable = new AsyncUpdatableVariable<string?>(null);
        var notifications = 0;

        await variable.Updated.SubscribeAsync(_ =>
        {
            Interlocked.Increment(ref notifications);
            return Task.CompletedTask;
        });

        variable.Value = null; // used to throw a NullReferenceException
        variable.Value = "a";
        variable.Value = "a";

        await Task.Delay(200);
        await Assert.That(notifications).IsEqualTo(1);
    }
}

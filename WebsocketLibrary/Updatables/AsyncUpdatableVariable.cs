using OpenShock.MinimalEvents;

namespace LucHeart.WebsocketLibrary.Updatables;

public sealed class AsyncUpdatableVariable<T>(T internalValue) : IAsyncUpdatable<T>
{
    private readonly object _lock = new();
    private T _internalValue = internalValue;

    /// <summary>
    /// Tail of the notification chain. Every change is notified after the previous notification
    /// has completed, so subscribers see changes in the order they were made, never a stale value
    /// after a newer one.
    /// </summary>
    private Task _notifyTail = Task.CompletedTask;

    public T Value
    {
        get
        {
            lock (_lock) return _internalValue;
        }
        set
        {
            lock (_lock)
            {
                if (EqualityComparer<T>.Default.Equals(_internalValue, value)) return;
                _internalValue = value;

                // Runs on the thread pool, the setter never waits on the subscribers. ContinueWith
                // fires whatever the previous notification's outcome, so a throwing subscriber does
                // not stall the chain.
                _notifyTail = _notifyTail
                    .ContinueWith(previous =>
                        {
                            // A throwing subscriber faults its link of the chain. Observe it, or it
                            // surfaces as an UnobservedTaskException.
                            _ = previous.Exception;
                            return _updated.InvokeAsyncParallel(value);
                        }, CancellationToken.None,
                        TaskContinuationOptions.None, TaskScheduler.Default)
                    .Unwrap();
            }
        }
    }

    public IAsyncMinimalEventObservable<T> Updated => _updated;
    private readonly AsyncMinimalEvent<T> _updated = new();

    public void UpdateWithoutNotify(T newValue)
    {
        lock (_lock) _internalValue = newValue;
    }
}

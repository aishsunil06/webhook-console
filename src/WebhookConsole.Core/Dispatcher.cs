using System.Collections.Concurrent;
using System.Threading.Channels;

namespace WebhookConsole.Core;

/// <summary>
/// Accepts deliveries and drives them to a terminal state. The two
/// implementations differ only in how work is scheduled across subscribers,
/// which is the variable the benchmark isolates.
/// </summary>
public interface IDispatcher : IAsyncDisposable
{
    ValueTask EnqueueAsync(Delivery delivery, CancellationToken ct = default);

    /// <summary>Stop accepting work and wait for what is in flight to finish.</summary>
    Task DrainAsync(CancellationToken ct = default);

    /// <summary>Every delivery that reached a terminal state, in completion order.</summary>
    IReadOnlyCollection<Delivery> Completed { get; }
}

/// <summary>
/// Shared logic for one delivery's attempt ladder, so the two dispatchers
/// differ in scheduling alone and the comparison stays honest.
/// </summary>
internal sealed class AttemptRunner(IWebhookClient client, RetryPolicy policy, TimeProvider clock)
{
    public async Task RunAsync(Delivery d, ConcurrentQueue<Delivery> completed, CancellationToken ct)
    {
        while (true)
        {
            var delay = policy.DelayBefore(d.Attempts + 1);
            if (delay > TimeSpan.Zero)
            {
                try { await Task.Delay(delay, clock, ct); }
                catch (OperationCanceledException) { break; }
            }

            d.Attempts++;
            var result = await client.PostAsync(d, ct);

            if (result.Success)
            {
                d.Status = DeliveryStatus.Delivered;
                d.LastError = null;
                break;
            }

            d.LastError = result.Error;
            if (result.IsPermanent() || !policy.ShouldRetry(d.Attempts))
            {
                d.Status = result.IsPermanent() ? DeliveryStatus.Failed : DeliveryStatus.DeadLettered;
                break;
            }
            if (ct.IsCancellationRequested) { d.Status = DeliveryStatus.Failed; break; }
        }

        d.CompletedAt = clock.GetUtcNow();
        completed.Enqueue(d);
    }
}

/// <summary>
/// One queue, a fixed pool of workers. The arrangement almost every webhook
/// service starts with, and the one the benchmark expects to suffer
/// head-of-line blocking: a worker that picks up a delivery for a dead
/// endpoint is unavailable for the full timeout-and-retry ladder, however
/// healthy the next delivery in line is.
/// </summary>
public sealed class SharedPoolDispatcher : IDispatcher
{
    private readonly Channel<Delivery> _queue;
    private readonly Task[] _workers;
    private readonly ConcurrentQueue<Delivery> _completed = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly AttemptRunner _runner;

    public SharedPoolDispatcher(IWebhookClient client, RetryPolicy policy, int workers,
                                TimeProvider? clock = null, int capacity = 100_000)
    {
        _runner = new AttemptRunner(client, policy, clock ?? TimeProvider.System);
        _queue = Channel.CreateBounded<Delivery>(new BoundedChannelOptions(capacity)
        {
            SingleReader = false,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        _workers = Enumerable.Range(0, workers).Select(_ => Task.Run(WorkerAsync)).ToArray();
    }

    public IReadOnlyCollection<Delivery> Completed => _completed;

    public ValueTask EnqueueAsync(Delivery d, CancellationToken ct = default) =>
        _queue.Writer.WriteAsync(d, ct);

    private async Task WorkerAsync()
    {
        await foreach (var d in _queue.Reader.ReadAllAsync(_cts.Token))
        {
            await _runner.RunAsync(d, _completed, _cts.Token);
        }
    }

    public async Task DrainAsync(CancellationToken ct = default)
    {
        _queue.Writer.TryComplete();
        await Task.WhenAll(_workers).WaitAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _cts.CancelAsync();
        try { await Task.WhenAll(_workers); } catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}

/// <summary>
/// One queue and one bounded worker set per subscriber. A dead endpoint can
/// only stall its own queue, so a healthy subscriber's latency should not
/// depend on another subscriber's health.
///
/// The cost is that concurrency is no longer pooled: idle capacity reserved
/// for a quiet subscriber cannot be lent to a busy one. The benchmark measures
/// that side too, because an isolation mechanism that only ever helps would
/// not be a trade-off worth writing down.
/// </summary>
public sealed class PerSubscriptionDispatcher : IDispatcher
{
    private readonly ConcurrentDictionary<string, Channel<Delivery>> _queues = new();
    private readonly ConcurrentDictionary<string, Task[]> _workers = new();
    private readonly ConcurrentQueue<Delivery> _completed = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly AttemptRunner _runner;
    private readonly int _workersPerSubscription;
    private readonly int _capacity;
    private readonly object _gate = new();

    public PerSubscriptionDispatcher(IWebhookClient client, RetryPolicy policy,
                                     int workersPerSubscription, TimeProvider? clock = null,
                                     int capacityPerSubscription = 100_000)
    {
        _runner = new AttemptRunner(client, policy, clock ?? TimeProvider.System);
        _workersPerSubscription = workersPerSubscription;
        _capacity = capacityPerSubscription;
    }

    public IReadOnlyCollection<Delivery> Completed => _completed;

    public ValueTask EnqueueAsync(Delivery d, CancellationToken ct = default)
    {
        var channel = QueueFor(d.SubscriptionId);
        return channel.Writer.WriteAsync(d, ct);
    }

    private Channel<Delivery> QueueFor(string subscriptionId)
    {
        if (_queues.TryGetValue(subscriptionId, out var existing)) return existing;
        // Workers are started exactly once per subscriber; the lock covers the
        // create-then-spawn pair, which GetOrAdd alone would not make atomic.
        lock (_gate)
        {
            if (_queues.TryGetValue(subscriptionId, out existing)) return existing;
            var channel = Channel.CreateBounded<Delivery>(new BoundedChannelOptions(_capacity)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            });
            _queues[subscriptionId] = channel;
            _workers[subscriptionId] = Enumerable.Range(0, _workersPerSubscription)
                .Select(_ => Task.Run(() => WorkerAsync(channel)))
                .ToArray();
            return channel;
        }
    }

    private async Task WorkerAsync(Channel<Delivery> channel)
    {
        await foreach (var d in channel.Reader.ReadAllAsync(_cts.Token))
        {
            await _runner.RunAsync(d, _completed, _cts.Token);
        }
    }

    public async Task DrainAsync(CancellationToken ct = default)
    {
        foreach (var q in _queues.Values) q.Writer.TryComplete();
        await Task.WhenAll(_workers.Values.SelectMany(t => t)).WaitAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var q in _queues.Values) q.Writer.TryComplete();
        await _cts.CancelAsync();
        try { await Task.WhenAll(_workers.Values.SelectMany(t => t)); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}

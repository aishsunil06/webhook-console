# What the benchmark measured

All figures are from `out/bench.json`: 4 subscribers, 150 events each (600
deliveries per cell), 8 worker slots total, a 800 ms request timeout, 20 ms
service time on a healthy endpoint, and a 3-attempt retry ladder. Each cell is
the median of 3 repeats. Latency is end to end — measured from the moment the
delivery was accepted, so queue wait counts against it, which is the whole
point.

The two dispatchers get the same deliveries, the same endpoint behaviour, the
same retry policy, and the same total concurrency: either 8 workers pooled
across all subscribers, or 2 workers each. Scheduling is the only variable.

## 1. One dead subscriber slows down everybody else, by a lot

Latency for the three **healthy** subscribers, as the fourth subscriber's
timeout rate rises:

| Dead subscriber's timeout rate | Shared pool p50 | Shared pool p99 | Per-subscription p50 | Per-subscription p99 |
|---|---|---|---|---|
| 0% (nothing wrong) | 807 ms | 1,613 ms | 803 ms | 1,564 ms |
| 25% | 2,313 ms | 5,270 ms | 790 ms | 1,560 ms |
| 50% | 6,866 ms | 14,222 ms | 789 ms | 1,570 ms |
| 100% (fully dark) | **22,757 ms** | **45,620 ms** | **796 ms** | 1,567 ms |

With one subscriber of four fully dark, healthy deliveries on a shared pool
took **28x** longer at the median and **28x** longer at the 99th percentile.
Nothing was wrong with those subscribers, nothing was wrong with the network
to them, and no delivery to them failed. They were simply behind.

The mechanism is not subtle. A worker that picks up a delivery for the dark
endpoint is occupied for 800 ms, three times over as the retry ladder runs.
With 150 such deliveries interleaved into the queue, the pool spends most of
its capacity waiting on an endpoint that is never going to answer.

Per-subscription queues held the healthy subscribers flat — 789 to 803 ms
across every column, which is the same latency they saw when nothing was wrong
at all. Isolation here is not a partial improvement; the dependency simply is
not there.

## 2. The isolation is not free

Partitioning workers means they cannot be lent. With all traffic going to a
single subscriber and the other three idle:

| | p50 | p95 | p99 |
|---|---|---|---|
| Shared pool | **792 ms** | 1,504 ms | 1,565 ms |
| Per-subscription | **3,143 ms** | 5,977 ms | 6,231 ms |

**4.0x worse.** The shared pool put all 8 workers on the busy subscriber. The
partitioned one used 2 and left 6 idle, because those 6 belong to subscribers
with nothing to do.

This is the trade in one line: pooling optimises for throughput under skew,
partitioning optimises for isolation under failure. Which one is right depends
on which of those two is more common in your traffic, and that is a question
about your subscribers, not about queueing.

A middle option exists and is not measured here: a shared pool with a
per-subscriber concurrency cap, which lends workers but refuses to let one
subscriber hold more than N of them. It should get most of the isolation at
most of the throughput. Saying so without measuring it would be a guess.

## 3. Dead-lettering is not what protected the healthy subscribers

At a 100% timeout rate, both dispatchers dead-lettered all 150 deliveries to
the dark subscriber. Identical failure accounting, 28x different impact on
everyone else. The retry policy decided *how much* work the dark endpoint
generated; the dispatcher decided *who paid for it*.

This is worth separating because shortening the retry ladder is the usual
first reaction to this problem. It would have helped — less work to block on —
but it also throws away deliveries that a brief outage would have let through
on attempt three. Isolation fixes the blocking without touching the
reliability budget.

## What this does not measure

- **Simulated endpoints.** Service time is injected with `Task.Delay`, not a
  real socket. That is deliberate — the question is scheduling, and real HTTP
  would add variance that hides the effect — but it means TLS handshakes,
  connection pool limits and DNS are all absent.
- **One machine, one process.** Nothing here says how either dispatcher
  behaves across several delivery nodes, where the shared queue becomes a
  shared *external* queue and the comparison changes.
- **Memory is not measured.** Per-subscription queues mean a queue and worker
  set per subscriber; at ten subscribers that is free, and at a hundred
  thousand it is not. The crossover was not tested.
- **3 repeats.** Enough to see a 28x effect, not enough to put an interval on
  an 8% one. The 807 vs 803 ms baseline difference is noise.

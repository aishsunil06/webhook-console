# Webhook Console

A webhook delivery service in C#, built to answer one question with a number:
**when one subscriber's endpoint goes dark, how much does that cost everybody
else?**

Most webhook services start the same way — one queue, a pool of workers, a
retry ladder. That arrangement has a property nobody chooses deliberately: a
worker that picks up a delivery for a dead endpoint is gone for the whole
timeout, and the healthy deliveries behind it wait. This repository measures
how much they wait, then measures what the obvious fix costs.

**The finding:** with one subscriber out of four timing out, median delivery
latency for the *healthy* subscribers rose from 807 ms to 22,757 ms — **28x**
— on a shared pool. Partitioning the workers per subscriber held them flat at
789 ms. But the same partitioning is **4.0x slower** (3,143 ms against 792 ms) when
traffic concentrates on one subscriber, because idle workers reserved for quiet subscribers cannot
be lent to the busy one.

Full numbers and method: [`docs/findings.md`](docs/findings.md).

## What is here

```
src/WebhookConsole.Core/   delivery, signing, retry policy, both dispatchers
src/WebhookConsole.Api/    ASP.NET Core service, SQLite delivery log, dashboard
tests/WebhookConsole.Tests/ 25 xUnit tests
bench/WebhookConsole.Bench/ the experiment
docs/findings.md           the numbers
```

## The service

- **Signed delivery.** HMAC-SHA256 over `"<timestamp>.<body>"`, so a captured
  body cannot be replayed under a fresh timestamp, with fixed-time comparison
  and a freshness window.
- **Retry with full jitter**, capped, and a dead-letter state. A 4xx that is
  not 408 or 429 is treated as permanent and skips the ladder: a 410 from a
  deleted endpoint will be a 410 on every attempt, and spending five attempts
  on it only delays everything else.
- **A SQLite delivery log**, indexed for the two questions an on-call engineer
  actually asks: what is failing now, and what has this subscriber been doing.
- **A server-rendered dashboard** at `/`. No framework and no build step: the
  page is read during an incident, so it loads in one request with nothing
  client-side to fail, and it is legible in both colour schemes.

## Running it

Needs the .NET 9 SDK.

```bash
dotnet test                                   # 25 tests
./scripts/demo.sh                             # service + two subscribers + events
```

The demo registers one healthy subscriber pointed at the service's own
verifying sink and one pointed at a port nothing is listening on, then
publishes five events. After the retry ladder finishes you can see both halves:

```
sub-good   5 delivered,    1.0 attempts avg,  47.3 ms avg latency
sub-dead   5 dead-lettered, 5.0 attempts avg, 461.1 ms avg latency
```

The healthy subscriber was not slowed down by the dead one. That is the
per-subscription dispatcher doing the thing the benchmark was built to measure.

## Reproducing the benchmark

```bash
dotnet run --project bench/WebhookConsole.Bench -c Release -- --events 150 --repeats 3
```

About 40 minutes. Results land in `out/bench.json`. A shorter run
(`--events 40 --repeats 1`) is what CI executes on every push, with an
assertion that the head-of-line effect is still there — a scheduling change
that quietly reintroduces it should fail the build rather than wait to be
noticed.

Subscriber endpoints are simulated rather than real HTTP. Service time is the
independent variable, and a loopback socket would add variance that hides the
effect being measured.

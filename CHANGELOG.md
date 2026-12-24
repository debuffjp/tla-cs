# Changelog

## 0.3.0

- `List`, `Queue`, `HashSet`, `Dictionary` and `ConcurrentDictionary` fields and locals, each with a size
  limit (`[MaxCount(n)]`, 3 by default). Growing past it is reported, so a limit that is too small shows.
- A missing key, a duplicate `Add`, an index out of range, an empty `Dequeue` and a collection changed during
  `foreach` throw the .NET exception. `foreach` over a copy (`ToArray()`, `ToList()`) is never checked.
- Strings as labels: compare them, use them as keys and pass them with `[Values]`. `null` is a value of its own.
- `Task.WhenAny` of model methods, `Task.Delay` and task locals started just before it. The other tasks keep
  running after it returns, even after the call ends; awaiting a task rethrows its exception.
- `Task.WhenAll` takes an inline array of calls.
- `SemaphoreSlim.WaitAsync` with a timeout (returns false when it gives up) or a `CancellationToken`. As
  measured on .NET 10, a cancel while waiting throws `OperationCanceledException` and a token that was already
  cancelled throws `TaskCanceledException`, so `catch (TaskCanceledException)` misses the first. A `SemaphoreSlim(initial, max)` gets a check that no `Release` goes past `max`.
- When a search passes a million states and an int field with no `[Range]` is being added to, cstla names it.
- `foreach` follows .NET 10: removing from a `HashSet` or `Dictionary`, or overwriting a value, does not
  throw, and a `ConcurrentDictionary` never does.
- Seven new samples, each with a fixed version.

## 0.2.0

- try/catch/finally, `[Throws]` on stubs, awaiting other model methods, `Task.WhenAll`, bounded channels and a
  check that callers never get stuck.

## 0.1.0

- First version: async methods split at each await, `[Values]`, `[Range]`, stubs, enums, arrays,
  `Debug.Assert`, shared-access interleaving, `lock`, `Interlocked`, `SemaphoreSlim`, fairness and liveness.

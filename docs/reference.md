# cstla reference

The [README](../README.md) shows what cstla does and how to install it. This page lists the details.

## Attributes

| Attribute | Meaning |
| --- | --- |
| `[TlaModel(Callers = n, Interleave = ...)]` | The class whose fields are the state; how many calls run at once; how finely they interleave |
| `[Invariant]`, `[Always]` | A pure bool method that must hold in every reachable state |
| `[Eventually]` | A pure bool method that must become true in every behaviour |
| `[LeadsTo(nameof(Q))]` | Whenever this method is true, `Q` must become true later |
| `[Fair]` | The method keeps getting called while it can run |
| `[Stub]` | An outside call; awaiting it lets other callers run; its result comes from `[Values]`, `[Range]` or its type |
| `[Throws(typeof(E), ...)]` | On a stub: awaiting it can throw one of these exceptions as well as complete |
| `[Values(...)]`, `[Range(min, max)]` | The values a parameter or stub result takes; `[Range]` on a field bounds the search |
| `[MaxCount(n)]` | On a collection field: the most items it may hold (3 without it); growing past it is reported |
| `Tla.Assume(cond)` | Paths where `cond` is false are not explored |

## How calls interleave

- `Interleave.AtAwait` (default): other callers run only at an `await`. This matches a single-threaded
  context such as Unity's main thread or code that touches shared state only between awaits.
  Public synchronous methods are single atomic steps that can run between any two steps of a call.
- `Interleave.AtSharedAccess`: every statement that reads or writes a model field is its own step, and a
  write such as `count++` is a read and a write in two steps. Use it for thread-pool code; `lock`,
  `Interlocked` and `SemaphoreSlim` then matter. No memory reordering is modelled.

## Fairness

A call that has started keeps going: the steps after its first await are weakly fair, because awaited work
completes. Starting a new call is not fair unless the method has `[Fair]`. Liveness properties
(`[Eventually]`, `[LeadsTo]`) depend on this.

## Supported C#

| Construct | Status |
| --- | --- |
| `int`, `bool`, enums, fixed-size arrays of those | Yes |
| `string` as a label: `==`, `!=`, `null`, `string.IsNullOrEmpty`, dictionary keys, `[Values("a", "b")]` | Yes; joining, slicing and formatting are not |
| `List`, `Queue`, `HashSet`, `Dictionary`, `ConcurrentDictionary` of the types above, as fields or locals | Yes, with `[MaxCount]`; see Collections below |
| `foreach` over a collection, its `Keys` or `Values`, an array field, or a copy (`ToArray()`, `ToList()`) | Yes |
| `await Task.WhenAny(...)` of model methods, `Task.Delay(n)` and task locals started just before it | Yes; see Task.WhenAny below |
| `SemaphoreSlim.WaitAsync(timeout)` and `WaitAsync(token)`, `new SemaphoreSlim(initial, max)` | Yes: it can time out or be cancelled; `Release` past `max` is reported |
| A cancelled `WaitAsync(token)` | `OperationCanceledException` if the cancel lands while it waits, `TaskCanceledException` if the token was already cancelled, as .NET 10 does |
| Parameters with `[Values]` or `[Range]`; `bool` and enum parameters take every value | Yes |
| `if`/`else`, `return`, `while` and `for` with a small bound | Yes |
| `try`/`catch`/`finally`, `throw`, `throw;`, catch by type or base type | Yes |
| `await` on `[Stub]` methods (with `[Throws]` for failures), `Task.Yield`, `Task.Delay` | Yes |
| `await` on another model method, with its return value and its exceptions | Yes: its body runs inside the caller's call |
| Calling a private sync helper as a statement or `var x = Helper(...)` | Yes, with returns |
| `await Task.WhenAll(A(), B())` on model methods | Yes: branches interleave; the first exception in argument order is rethrown |
| `Channel.CreateBounded<T>(n)`: `ReadAsync`, `WriteAsync`, `TryRead`, `TryWrite`, `Reader.Count` | Yes |
| `lock`, `Interlocked`, `SemaphoreSlim` (`WaitAsync`, `Wait`, `Release`, `CurrentCount`) | Yes |
| `Debug.Assert`, and exceptions nothing catches (reported as failures) | Yes |
| Catch filters (`when`), using the exception object, recursion | No: stops with the line and a reason |
| Unbounded channels, `Complete`, `ReadAllAsync`, `await foreach` | No: stops with the line and a reason |
| Results of `Task.WhenAll`, lists of tasks built at run time, `Task.Run`, `TaskCompletionSource`, a WhenAll or WhenAny inside a task of another | No: stops with the line and a reason |
| `return await` inside a called method, `break` and `continue`, collections of collections, floats, memory reordering | No: stops with the line and a reason |

## Collections

A `List` or `Queue` is a TLA+ sequence, a `HashSet` a set and a `Dictionary` a function from its keys, so the
generated spec stays readable. Each holds at most `[MaxCount(n)]` items (3 by default); an `Add` that would go
past that ends the run with a message naming the field, so a limit that is too small shows instead of hiding
states. These throw as they do in .NET: `KeyNotFoundException` for a missing key, `ArgumentException` for a
duplicate `Dictionary.Add`, `ArgumentOutOfRangeException` for a bad index, `InvalidOperationException` for an
empty `Dequeue` or `Peek`, and `InvalidOperationException` at the next step of a `foreach` whose collection
changed. As in .NET 10, any change to a `List` or `Queue` counts (compared by value, so writing back the same
value is missed), while a `HashSet` or `Dictionary` throws only when an item or key is added: removing one or
overwriting a value is allowed, and the loop skips removed items and sees new values. A `ConcurrentDictionary`
never throws, and a `foreach` over a copy is never checked. `ConcurrentDictionary` methods are
single steps; `GetOrAdd` takes a value, and `AddOrUpdate` takes lambdas with one expression. A plain
`Dictionary` written from two threads at once can corrupt itself in .NET; cstla does not model that.

## Task.WhenAny

`await Task.WhenAny(a, b)` resumes once any of its tasks has finished, and its result is that task. The other
tasks keep running, even after the call that started them ends, so their later writes show up in the search.
A task can be a call to an async model method, `Task.Delay(n)` (which may finish at any point), or a local
declared just before the `WhenAny`, such as `var save = SaveAsync();`, which lets you write
`if (first == timeout)`. A task's exception stays in it: `WhenAny` itself never throws, `await save` or
`await first` rethrows, and a task nobody awaits drops it, as .NET does. If the same caller reaches the same
`WhenAny` again while a task from its last visit is still running, it waits for that task first.

## Waits that complete at once

`await sem.WaitAsync()` takes a free slot without pausing, and a channel `ReadAsync` or `WriteAsync` that can
go ahead does so in the same step, as in .NET. Only a real wait (no slot, empty or full channel) or an await on a
stub lets other callers run. A `Task.WhenAll` whose branches all finish without pausing also completes at once.

## Stuck callers

When a model uses locks, semaphores, channels or `Task.WhenAll`, cstla adds one more check: a caller in the middle
of a call must always be able to continue. If every such caller is waiting and nothing can run, the report says
which callers are stuck and where. Keep in mind that `Callers` is the number of calls in flight: if all of them
can block, the model may report a hang that more callers would avoid.

## Commands

```
dotnet tla check <Model.cs>      translate, run TLC, print failures as C# calls
dotnet tla translate <Model.cs>  write Module.tla, Module.cfg and Module.map.json only
dotnet tla run <Module.tla>      run TLC on an already translated module
```

Options: `--out <dir>` (default `.tla/` next to the model), `--workers <n|auto>`, `--continue` (report every
broken check), `--jar <path>`, `--verbose`. Without `--jar`, cstla looks for `tla2tools.jar` in
`$CSTLA_TLC_JAR`, next to the tool, in `~/.cstla/`, then in a `tools/` folder above the current folder.

Exit codes: 0 passed; 12 an invariant broke, including stuck callers, a failed `Debug.Assert` and an
exception nothing caught; 13 a liveness property broke; 11 deadlock; 150 the model could not be translated;
75 TLC failed; 3 Java or TLC missing; 2 usage.

## Samples

| Sample | Shows | Result |
| --- | --- | --- |
| AsyncCache / AsyncCacheFixed | Cache stampede and stale write across an await | Broken / passes |
| GameShop / GameShopFixed / GameShopSemaphore | Double-spend; fixed by a re-check or a `SemaphoreSlim` | Broken / passes / passes |
| SeatBooking / SeatBookingFixed | Double sale caught by `Debug.Assert`, enums and arrays; fixed by a re-check | Broken / passes |
| Counter / CounterInterlocked / CounterLock | Lost `count++` in thread-pool code | Broken / passes / passes |
| Lobby / LobbyFair | A full lobby that never empties unless the matcher is `[Fair]` | Broken (liveness) / passes |
| Checkout / CheckoutFixed | A declined card loses the item: try/catch, `[Throws]`; fixed with catch and finally | Broken / passes |
| Wallet / WalletFixed | Overdraft across two awaited helper methods; fixed by a re-check that throws to the caller | Broken / passes |
| Rewards / RewardsFixed | Coins lost between two `Task.WhenAll` branches, with one caller | Broken / passes |
| Matchmaker / MatchmakerFixed | Two matchers each take one player and wait forever on a channel; fixed with `TryRead` | Stuck / passes |
| AgentRegistry / AgentRegistryFixed | A duplicate `Dictionary.Add` after an await; fixed with `TryAdd` | Broken / passes |
| JobQueue / JobQueueFixed | An empty `Queue.Dequeue` after an await; fixed with `TryDequeue` | Broken / passes |
| Notifier / NotifierFixed | A list changed during an await inside `foreach`; fixed by looping over a copy | Broken / passes |
| Lease / LeaseFixed | Two workers claim a job with a string; fixed by claiming before the await | Broken / passes |
| PaymentTimeout / PaymentTimeoutFixed | `Task.WhenAny` timeout while the charge keeps running; fixed by awaiting it and refunding | Broken / passes |
| ReportCache / ReportCacheFixed | A timed-out `WaitAsync` whose `finally` still releases; fixed by checking the result | Broken / passes |
| Downloads / DownloadsFixed | `catch (TaskCanceledException)` misses a cancel while `WaitAsync` waits; fixed by catching `OperationCanceledException` | Broken / passes |
| Unsupported, UnsupportedCatchFilter, UnsupportedRecursion, UnsupportedUnboundedChannel, UnsupportedWhenAllResult, UnsupportedStringJoin, UnsupportedTaskRun | The error message for unsupported code | Translation error |

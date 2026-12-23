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
| Results of `Task.WhenAll`, lists of tasks, `Task.WhenAny`, `Task.Run`, a WhenAll inside a WhenAll branch | No: stops with the line and a reason |
| `return await` inside a called method, collections, strings, floats, memory reordering | No: stops with the line and a reason |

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
| Unsupported, UnsupportedCatchFilter, UnsupportedRecursion, UnsupportedUnboundedChannel, UnsupportedWhenAllResult | The error message for unsupported code | Translation error |

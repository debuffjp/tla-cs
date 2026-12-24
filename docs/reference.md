# tla-cs reference

The [README](../README.md) shows what tla-cs does and how to install it. This page lists the details.

## Attributes

| Attribute | Meaning |
| --- | --- |
| `[TlaModel(Callers = n, Interleave = ..., SymmetricCallers = true)]` | The class whose fields are the state; how many calls run at once; how finely they interleave; whether callers are interchangeable (from 0.5, see [Symmetric callers](#symmetric-callers)) |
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
`Dictionary` written from two threads at once can corrupt itself in .NET; tla-cs does not model that.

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

When a model uses locks, semaphores, channels or `Task.WhenAll`, tla-cs adds one more check: a caller in the middle
of a call must always be able to continue. If every such caller is waiting and nothing can run, the report says
which callers are stuck and where. Keep in mind that `Callers` is the number of calls in flight: if all of them
can block, the model may report a hang that more callers would avoid.

## Symmetric callers

From 0.5. Callers all run the same code, so two states that differ only in which caller is which lead to the
same results. `[TlaModel(Callers = 3, SymmetricCallers = true)]` checks each such group of states once. The
invariants, `Debug.Assert`s, uncaught exceptions and the stuck-caller check are checked as before, with fewer
states. It is off by default.

In the emitted TLA+ the callers become the model values `caller1` to `callerN`, and the `.cfg` gets a
`SYMMETRY` line. A trace still says `caller 1`, `caller 2`; which caller gets which number is arbitrary, as
it already was.

It cannot be combined with `[Eventually]` or `[LeadsTo]`: with symmetry TLC can miss a broken liveness
property, so tla-cs stops with exit 150 instead. Check those in a second model without `SymmetricCallers`. It
is not available for `--class`.

Distinct states on the samples that pass and have no liveness property, each run at 2, 3 and 4 callers
without and with `SymmetricCallers` (TLC 1.8.0). The verdict was the same in all 96 pairs of runs, the 48 on
the samples that fail included.

| Sample | 2 callers | 3 callers | 4 callers |
| --- | --- | --- | --- |
| AgentRegistryFixed | 30 to 19 | 98 to 34 | 306 to 53 |
| AsyncCacheFixed | 21 to 14 | 28 to 14 | 35 to 14 |
| CheckoutFixed | 4 to 3 | 5 to 3 | 6 to 3 |
| CounterInterlocked | 20 to 13 | 46 to 16 | 76 to 16 |
| CounterLock | 27 to 16 | 61 to 19 | 100 to 19 |
| DownloadsFixed | 7 to 4 | 19 to 6 | 47 to 8 |
| GameShopFixed | 36 to 23 | 118 to 41 | 372 to 64 |
| GameShopSemaphore | 55 to 30 | 230 to 60 | 865 to 100 |
| JobQueueFixed | 7 to 5 | 15 to 7 | 31 to 9 |
| LeaseFixed | 11 to 7 | 15 to 7 | 19 to 7 |
| MatchmakerFixed | 8 to 6 | 10 to 6 | 12 to 6 |
| NotifierFixed | 41 to 27 | 145 to 49 | 545 to 81 |
| PaymentTimeoutFixed | 563 to 299 | 9,269 to 1,838 | 155,855 to 9,078 |
| ReportCacheFixed | 7 to 4 | 19 to 6 | 47 to 8 |
| RewardsFixed | 10 to 6 | 14 to 6 | 18 to 6 |
| SeatBookingFixed | 30 to 19 | 98 to 34 | 306 to 53 |
| WalletFixed | 33 to 21 | 105 to 37 | 321 to 57 |

The saving grows with the number of callers: at most 2 times with two, 6 times with three and 24 times with
four. Several of these invariants are written for two callers, so the larger runs measure the search, not the
samples.

## Checking a class as it is (preview)

`dotnet tla check <files|folder|.csproj> --class Name` reads a class from your own code and checks it with no
model file. tla-cs parses the source with Roslyn only: it does not restore packages, build the project or run
anything in it. Compile errors from types in other projects are tolerated.

What is checked:

- Every public or internal instance method with a body (in a static class, its static methods), with two
  callers at a time (`--callers n`), or only the methods named in `--methods a,b`.
- With no rules from you: an exception nothing catches when .NET itself throws it (a missing key, a duplicate
  `Add`, an index out of range, an empty `Dequeue`, a collection changed during `foreach`), a `SemaphoreSlim`
  released past its maximum, and callers that can never continue. `Debug.Assert` in the class is a rule too.
- Exceptions the class throws itself (`throw new ...`) are taken as intended, and so is a cancelled wait that
  reaches the caller. How the class catches a cancel is still checked.

What tla-cs makes up, and lists in the report:

- Types it cannot see take one of two values each (`AgentId1`, `AgentId2`), or `null`. `bool` values from
  outside are both, `int` values 0 or 1, strings `"a"` or `"b"`. A property of an outside object (`agent.Id`)
  is made up once per object and stays the same.
- A call outside the class returns one of those values and has no other effect; awaiting it lets other
  callers run. Calls whose results feed only logging or messages are passed over.
- Constructor arguments take one value each (listed); a `foreach` over an outside sequence takes 0 to 2
  items; recursion is followed 2 levels deep; a loop whose condition is made up runs at most twice in a step.
- Lambdas passed to calls (other than a collection's own) and local functions are not run; those that use
  the class are listed under "Not checked".
- Int fields and int locals kept across an await are explored between -3 and 6; a semaphore with no maximum
  up to 6 free slots; collections up to 3 items. A call that would go past a bound is not followed further.

A failure that depends on a made-up value ends with a note saying so: check that the value can happen in your
program before treating it as a bug. A pass lists what it does not cover: failures of outside calls, races
between threads (unless `--threads`), exceptions the class throws on purpose and the methods it skipped.

`--threads` makes callers interleave after every statement that touches a field, as `Interleave.AtSharedAccess`
does in a model. Use it for server code that runs on the thread pool. It is slower.

A method tla-cs cannot read is skipped and listed with the reason; if none can be read, it stops with exit
150. Not read yet, among others: `TaskCompletionSource`, a `Task` stored and awaited later, `GetOrAdd` with a
value factory inside an expression, `List.Sort`, semaphores created at run time, and returning a task from a
method without awaiting it.

## Commands

```
dotnet tla check <Model.cs>      translate, run TLC, print failures as C# calls
dotnet tla translate <Model.cs>  write Module.tla, Module.cfg and Module.map.json only
dotnet tla run <Module.tla>      run TLC on an already translated module
dotnet tla check <File.cs|folder|.csproj> --class <Name> [--threads] [--callers n] [--methods a,b]
                                 check a class from your own code as it is (see above)
```

Options: `--out <dir>` (default `.tla/` next to the model), `--workers <n|auto>`, `--continue` (report every
broken check), `--jar <path>`, `--verbose`. Without `--jar`, tla-cs looks for `tla2tools.jar` in
`$TLA_CS_TLC_JAR`, next to the tool, in `~/.tla-cs/`, then in a `tools/` folder above the current folder.
From 0.5, when none of those has a jar, tla-cs downloads TLC 1.8.0 from the TLA+ project's GitHub releases to
`~/.tla-cs/tla2tools.jar` and uses it. The download is kept only if its SHA-256 matches the one built into
tla-cs; if it does not match, or the download fails, tla-cs stops with exit 3 and says why. Before 0.5 a
missing jar was always exit 3.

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
| RealAgentCache / RealAgentCacheFixed | An ordinary class with no model attributes: two callers create the same agent across an await; fixed by a re-check | Broken / passes |
| RealRateGate / RealRateGateFixed | An ordinary class with no model attributes, checked with `--threads`: a cancel while `WaitAsync` waits slips past `catch (TaskCanceledException)` | Broken / passes |
| AgentRegistry / AgentRegistryFixed | A duplicate `Dictionary.Add` after an await; fixed with `TryAdd` | Broken / passes |
| JobQueue / JobQueueFixed | An empty `Queue.Dequeue` after an await; fixed with `TryDequeue` | Broken / passes |
| Notifier / NotifierFixed | A list changed during an await inside `foreach`; fixed by looping over a copy | Broken / passes |
| Lease / LeaseFixed | Two workers claim a job with a string; fixed by claiming before the await | Broken / passes |
| PaymentTimeout / PaymentTimeoutFixed | `Task.WhenAny` timeout while the charge keeps running; fixed by awaiting it and refunding | Broken / passes |
| ReportCache / ReportCacheFixed | A timed-out `WaitAsync` whose `finally` still releases; fixed by checking the result | Broken / passes |
| Downloads / DownloadsFixed | `catch (TaskCanceledException)` misses a cancel while `WaitAsync` waits; fixed by catching `OperationCanceledException` | Broken / passes |
| Unsupported, UnsupportedCatchFilter, UnsupportedRecursion, UnsupportedUnboundedChannel, UnsupportedWhenAllResult, UnsupportedStringJoin, UnsupportedTaskRun | The error message for unsupported code | Translation error |

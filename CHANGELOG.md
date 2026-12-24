# Changelog

## 0.5.0

- `dotnet tla check` and `run` download TLC 1.8.0 (`tla2tools.jar`) to `~/.tla-cs/` when no jar is found, and
  keep it only if its SHA-256 matches the one built into tla-cs. A jar from `--jar`, `TLA_CS_TLC_JAR`, next to
  the tool, `~/.tla-cs/` or a `tools/` folder is still used first. Before 0.5 a missing jar was exit 3.
- `[TlaModel(SymmetricCallers = true)]` checks states that differ only in which caller is which once, through
  a TLC `SYMMETRY` set. On the samples at four callers it explores 2 to 17 times fewer states with the same
  verdicts; the table is in `docs/reference.md`. It is refused with `[Eventually]` or `[LeadsTo]`, where
  symmetry can hide a failure. Off by default.
- The emitted `.tla`, `.cfg` and `.map.json` files have `\n` line endings on every platform, and `check.sh`
  runs on Windows (Git Bash), whichever line endings the checkout has. Before 0.5 it failed there.
- Three new samples: `SymmetricShop`, `SymmetricCounterLock` and `UnsupportedSymmetricLiveness`.

## 0.4.0

- Renamed from cstla to tla-cs, after tla-ts. The packages are `TlaCs.Tool` and `TlaCs.Annotations`, the
  namespace is `TlaCs`, the jar folder is `~/.tla-cs/` and the variable is `TLA_CS_TLC_JAR`. The command is
  still `dotnet tla`.
- Preview: `dotnet tla check <files|folder|.csproj> --class Name` checks a class from your own code as it
  is, with no model file. The source is parsed only. Code outside the class is made up within small bounds,
  and the report lists every made-up value, bound and skipped method. A failure that rests on a made-up value
  says so, and a pass says what it does not cover. `--threads` interleaves at field access for server code.
  Tried on 22 classes from open-source projects; the numbers are in the README.
- In a model, `return await X;` now works inside an awaited helper method.
- A fault in the generated TLA+ that TLC hits while running is reported as a tla-cs bug with TLC's reason,
  instead of a trace that says nothing.
- `check.sh` always does a full build, and deletes the old build first, so a stale build is never tested.
- Four new samples: two ordinary classes with no model attributes, each with a fixed version.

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
- When a search passes a million states and an int field with no `[Range]` is being added to, tla-cs names it.
- `foreach` follows .NET 10: removing from a `HashSet` or `Dictionary`, or overwriting a value, does not
  throw, and a `ConcurrentDictionary` never does.
- Seven new samples, each with a fixed version.

## 0.2.0

- try/catch/finally, `[Throws]` on stubs, awaiting other model methods, `Task.WhenAll`, bounded channels and a
  check that callers never get stuck.

## 0.1.0

- First version: async methods split at each await, `[Values]`, `[Range]`, stubs, enums, arrays,
  `Debug.Assert`, shared-access interleaving, `lock`, `Interlocked`, `SemaphoreSlim`, fairness and liveness.

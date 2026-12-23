# cstla

cstla finds race conditions in async C#. You describe your shared state in a small C# class. cstla tries
every way that concurrent calls can interleave at their `await`s, and if one of them breaks a rule you
wrote, it prints it as a list of C# calls.

You don't need to know TLA+. cstla uses the TLA+ model checker (TLC) to do the search and keeps the
generated spec next to your file in case you want to read it.

Status: early (0.2). It handles a deliberately small part of C#, listed below.

## The kind of bug it finds

```csharp
using System.Threading.Tasks;
using CsTla;

[TlaModel(Callers = 2)]                        // two purchases can be in flight at once
public class Shop
{
    int gold = 10;
    int itemsOwned;

    public async Task BuyAsync([Values(4, 6)] int price)
    {
        if (gold < price) return;
        bool reserved = await ReserveItemAsync();   // another purchase can run here
        if (!reserved) return;
        gold -= price;
        itemsOwned++;
    }

    [Invariant] bool NeverNegative() => gold >= 0;

    [Stub] Task<bool> ReserveItemAsync() => Task.FromResult(true);   // stands in for the inventory service
}
```

```
$ dotnet tla check Shop.Model.cs
Shop.Model.cs: 4 variables, 2 actions, 1 invariant, 0 properties -> .tla/Shop.tla

Invariant NeverNegative is broken (Shop.Model.cs:21) after 4 steps:

     start      gold = 10, itemsOwned = 0
   1  caller 1   BuyAsync(6) starts                                             Shop.Model.cs:12
                 waits at `await ReserveItemAsync()` (line 15)
   2  caller 2   BuyAsync(6) starts                                             Shop.Model.cs:12
                 waits at `await ReserveItemAsync()` (line 15)
   3  caller 1   BuyAsync resumes after `await ReserveItemAsync()`, gets true   Shop.Model.cs:15
                 returns
                 gold 10 -> 4, itemsOwned 0 -> 1
   4  caller 2   BuyAsync resumes after `await ReserveItemAsync()`, gets true   Shop.Model.cs:15
                 returns
                 gold 4 -> -2, itemsOwned 1 -> 2
     end        gold = -2, itemsOwned = 2

(28 distinct states explored in 0.9s; TLA+ in .tla/Shop.tla)
```

Each numbered step runs without interruption; other calls can only run between steps. Here both purchases
pass the gold check before either takes the gold. No threads are involved: an `await` is enough. Checking
`gold` again after the await, in the same step that takes it, fixes it, and cstla then reports
`All checks passed` (`samples/GameShopFixed`).

## Try it

You need the .NET 10 SDK and Java 11 or newer. The tool is not on NuGet yet, so from a clone of this
repository, install it from a local package feed:

```
./pack.sh                                                    # builds the packages into ./local-feed
dotnet tool install -g CsTla.Tool --add-source ./local-feed
mkdir -p ~/.cstla
curl -L -o ~/.cstla/tla2tools.jar https://github.com/tlaplus/tlaplus/releases/download/v1.8.0/tla2tools.jar
dotnet tla check samples/GameShop/Shop.Model.cs
```

If `dotnet tla` is not found, add `~/.dotnet/tools` to your `PATH`.

`dotnet tla check` exits with 0 when every check passes, 12 when an invariant breaks and 13 when a liveness
property breaks, so it can run in CI.

## Writing a model

A model is a C# file with one class marked `[TlaModel]`. Copy in only the state and logic that matter, and
keep it small: the checker explores every reachable state.

- **Fields** are the state: `int`, `bool`, enums, fixed-size arrays, `SemaphoreSlim`, bounded channels.
- **Public methods** are what callers do. Give parameters `[Values(...)]` or `[Range(min, max)]`.
- **Outside calls** (database, network) are `[Stub]` methods. Awaiting one lets other callers run. Add
  `[Throws(typeof(E))]` if the call can fail.
- **Rules** are `[Invariant] bool X() => ...;` methods, plus `Debug.Assert`. `[Eventually]` and
  `[LeadsTo]` check that something good happens in the end.
- **Your own async helpers** can stay: awaiting another method of the model runs its body as part of the call.

It also handles try/catch/finally, `Task.WhenAll` of model methods, `lock`, `Interlocked`, `SemaphoreSlim`
and `System.Threading.Channels`. For thread-pool code, `[TlaModel(Interleave = Interleave.AtSharedAccess)]`
makes every field read or write its own step, so `count++` can lose an update.

When a construct is not supported, cstla stops with the file, line and reason rather than guessing. Not
supported yet: catch filters, recursion, unbounded channels, the results of `Task.WhenAll`, `Task.WhenAny`,
`Task.Run`, collections, strings and floats.

A pass means no order of calls breaks your rules within the bounds you set (the number of callers and the
values you listed). It says nothing about code you left out of the model.

[docs/reference.md](docs/reference.md) has every attribute, the exact interleaving and fairness rules, the
full list of supported C#, the commands and exit codes.

## Samples

Each bug in `samples/` has a fixed version next to it that passes:

| Sample | Bug |
| --- | --- |
| GameShop | Two purchases both pass the gold check |
| AsyncCache | Two loads at once, and a stale value cached after an invalidation |
| Checkout | A declined card loses the item |
| Wallet | An overdraft across two awaited helper methods |
| Rewards | Coins lost between two `Task.WhenAll` branches, with a single caller |
| Matchmaker | Two matchers each take one player from a channel and wait forever |
| Counter | A lost `count++` in thread-pool code |
| Lobby | A full lobby never empties because nothing keeps the matcher running (liveness) |
| SeatBooking | A seat sold twice, caught by `Debug.Assert` |

## How it relates to tla-ts

cstla is modelled on [tla-ts](https://github.com/aidenybai/tla-ts), which model-checks TypeScript with TLA+,
and uses the same exit codes for a pass, a broken invariant and a broken liveness property (0, 12 and 13).
The main difference is in async code. tla-ts runs an exported async function as one step, through all its
awaits, so to find a race across an `await` its docs suggest splitting the function by hand into one action
per part ([Separate models](https://www.tla-ts.com/docs/separate-models)). cstla does that split for you.

## Development

`./check.sh` is the only test entry point, and it skips work whose inputs have not changed. It rebuilds when
`src/` changes, re-translates a sample when `src/` or the sample changes (diffing against the golden `.tla`
in `samples/<name>/expected/`), and re-runs TLC only when the emitted TLA+, the expectation or the TLC jar
changes. `--all` ignores the stamps; `--accept <sample>` takes new golden TLA+.

## Licence

MIT. TLC is part of the TLA+ tools by Leslie Lamport and contributors. cstla is not affiliated with the
TLA+ Foundation.

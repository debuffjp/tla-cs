# tla-cs

tla-cs finds race conditions in async C#. You describe your shared state in a small C# class. tla-cs tries
every way that concurrent calls can interleave at their `await`s, and if one of them breaks a rule you
wrote, it prints it as a list of C# calls.

You don't need to know TLA+. tla-cs uses the TLA+ model checker (TLC) to do the search and keeps the
generated spec next to your file in case you want to read it.

Status: early (0.5). It handles a deliberately small part of C#, listed below.

## The kind of bug it finds

```csharp
using System.Collections.Generic;
using System.Threading.Tasks;
using TlaCs;

[TlaModel(Callers = 2)]                        // two messages can be in flight at once
public class AgentRegistry
{
    readonly Dictionary<string, int> agents = new();

    public async Task SendAsync([Values("writer", "editor")] string agentId)
    {
        if (!agents.ContainsKey(agentId))
        {
            var agent = await CreateAgentAsync(agentId);   // another message can run here
            agents.Add(agentId, agent);
        }
    }

    [Stub, Values(1)] Task<int> CreateAgentAsync(string agentId) => Task.FromResult(1);   // stands in for the real call
}
```

```
$ dotnet tla check AgentRegistry.Model.cs
AgentRegistry.Model.cs: 4 variables, 2 actions, 1 invariant, 0 properties -> .tla/AgentRegistry.tla

Exception: ArgumentException from `agents.Add(agentId, agent)` at AgentRegistry.Model.cs:15 was not caught after 4 steps:

     start      agents = {}, failure = none
   1  caller 1   SendAsync(writer) starts                                       AgentRegistry.Model.cs:10
                 waits at `await CreateAgentAsync(agentId)` (line 14)
   2  caller 2   SendAsync(writer) starts                                       AgentRegistry.Model.cs:10
                 waits at `await CreateAgentAsync(agentId)` (line 14)
   3  caller 1   SendAsync resumes after `await CreateAgentAsync(agentId)`, gets 1  AgentRegistry.Model.cs:14
                 returns
                 agents {} -> { ["writer"] = 1 }
   4  caller 2   SendAsync resumes after `await CreateAgentAsync(agentId)`, gets 1  AgentRegistry.Model.cs:14
                 returns
                 failure none -> ArgumentException from `agents.Add(agentId, agent)` at AgentRegistry.Model.cs:15 was not caught
     end        agents = { ["writer"] = 1 }, failure = ArgumentException from `agents.Add(agentId, agent)` at AgentRegistry.Model.cs:15 was not caught

(23 distinct states explored in 1.9s; TLA+ in .tla/AgentRegistry.tla)
```

Each numbered step runs without interruption; other calls can only run between steps. Here both messages
find the agent missing before either adds it, so the second `Add` throws. No threads are involved: an `await`
is enough. Changing `Add` to `TryAdd` fixes it, and tla-cs then reports `All checks passed`
(`samples/AgentRegistryFixed`).

## Try it

You need the .NET 10 SDK and Java 11 or newer. Install the tool:

```
dotnet tool install -g TlaCs.Tool
```

Save the class above as `AgentRegistry.Model.cs` and run `dotnet tla check AgentRegistry.Model.cs`. The first run downloads the
TLA+ checker (`tla2tools.jar`, TLC 1.8.0, 4.5 MB) from the TLA+ project's GitHub releases into `~/.tla-cs/`
and checks its SHA-256 before using it. Before 0.5 you had to download the jar yourself; a jar you put there,
pass with `--jar` or name in `TLA_CS_TLC_JAR` is still used first, and then nothing is downloaded. If `dotnet tla` is not
found, add `~/.dotnet/tools` to your `PATH`. A model compiles on its own; for attributes in your editor, add
the `TlaCs.Annotations` package to a project.

To build from source instead:

```
git clone https://github.com/debuffjp/tla-cs && cd tla-cs
./pack.sh                                                    # builds the packages into ./local-feed
dotnet tool install -g TlaCs.Tool --add-source ./local-feed
dotnet tla check samples/AgentRegistry/AgentRegistry.Model.cs
```

`dotnet tla check` exits with 0 when every check passes, 12 when an invariant breaks and 13 when a liveness
property breaks, so it can run in CI.

## With a coding agent

Paste this into your agent:

```
Read https://raw.githubusercontent.com/debuffjp/tla-cs/main/docs/llms.txt, then use tla-cs to check this project's async C# for race conditions. Show me the steps behind each failure, and ask before changing any code.
```

It can check a class directly or write the model for you. A pass only covers what is in the model, so ask what it
left out. [docs/agent-skill](https://github.com/debuffjp/tla-cs/tree/main/docs/agent-skill) has a skill file you
can add to your project.

## Checking a class as it is (preview)

New in 0.4: point tla-cs at a class in your own code, with no model file.

```
dotnet tla check src/AgentCache.cs --class AgentCache
dotnet tla check MyServer.csproj --class RateGate --threads
```

tla-cs only parses the source. It does not restore packages, build your project or run anything in it. With
no rules from you, it checks for an exception that .NET throws and nothing catches (a missing key, a
duplicate `Add`, a collection changed during `foreach`), a `SemaphoreSlim` released past its maximum, and
callers that can never continue. A `Debug.Assert` in the class counts as a rule too.

Code outside the class, such as services, loggers, HTTP and databases, is made up. An outside call returns
one of a few values of its type, and awaiting it lets other callers run. The report lists every made-up
value, every bound, every method it skipped, and any lambda or local function of the class that it doesn't run. A failure that rests on a made-up value says so, because that
value might never happen in your program. A pass lists what it does not cover. `--threads` is for server
code: callers can also switch after any statement that touches a field, not only at an `await`.

We tried it on 22 async classes from open-source projects, 8 from our own bug hunt and 14 from a GitHub
search. Here is how far it gets today:

- **Reads:** 16 of the 22 classes, and 50 of the 85 public methods in those 16. The rest are skipped and
  named in the report, mostly for `TaskCompletionSource`, tasks stored and awaited later, and
  semaphores created at run time.
- **Finds:** both known crash bugs in the set, straight from the real files. One is a duplicate
  `Dictionary.Add` across an await in an agent runtime (14 seconds). The other is a semaphore released past
  its maximum in a rate limiter (about 4 minutes, with `--threads`).
- **Also reports:** with `--threads`, a check-then-`Add` on a plain `Dictionary` in the same agent runtime.
  That is a real race, but only if two threads add subscriptions at once.
- **False alarms:** none in either mode.
- **Misses:** four smaller known issues. Two are wrong values rather than crashes, which need a rule you
  write. Two sit in code it doesn't run: a local function and a skipped method.

So a pass from this mode means "nothing found in the methods it read". For the parts it skips, or for a rule
of your own, write a model as below.

## Writing a model

A model is a C# file with one class marked `[TlaModel]`. Copy in only the state and logic that matter, and
keep it small: the checker explores every reachable state.

- **Fields** are the state: `int`, `bool`, strings, enums, fixed-size arrays, `List`, `Queue`, `HashSet`,
  `Dictionary`, `ConcurrentDictionary`, `SemaphoreSlim` and bounded channels. A collection holds at most 3
  items unless you give it `[MaxCount(n)]`.
- **Public methods** are what callers do. Give parameters `[Values(...)]` or `[Range(min, max)]`.
- **Outside calls** (database, network) are `[Stub]` methods. Awaiting one lets other callers run. Add
  `[Throws(typeof(E))]` if the call can fail.
- **Rules** are `[Invariant] bool X() => ...;` methods, plus `Debug.Assert`. `[Eventually]` and
  `[LeadsTo]` check that something good happens in the end.
- **Your own async helpers** can stay: awaiting another method of the model runs its body as part of the call.

It also handles try/catch/finally, `Task.WhenAll` and `Task.WhenAny` of model methods and `Task.Delay`,
`lock`, `Interlocked`, `SemaphoreSlim` (with timeouts and cancellation) and `System.Threading.Channels`. As in
.NET, a missing key, a duplicate `Add`, an empty `Dequeue` and a collection changed during `foreach` throw.
For thread-pool code, `[TlaModel(Interleave = Interleave.AtSharedAccess)]`
makes every field read or write its own step, so `count++` can lose an update. With three or more callers,
`SymmetricCallers = true` checks states that differ only in which caller is which once
([how much it saves](https://github.com/debuffjp/tla-cs/blob/main/docs/reference.md#symmetric-callers)).

When a construct is not supported, tla-cs stops with the file, line and reason rather than guessing. Not
supported yet: catch filters, recursion, unbounded channels, the results of `Task.WhenAll`, `Task.Run`, lists
of tasks built at run time, `TaskCompletionSource`, collections of collections, joining or formatting
strings, and floats.

A pass means no order of calls breaks your rules within the bounds you set (the number of callers and the
values you listed). It says nothing about code you left out of the model.

[docs/reference.md](https://github.com/debuffjp/tla-cs/blob/main/docs/reference.md) has every attribute, the exact interleaving and fairness rules, the
full list of supported C#, the commands and exit codes.

## Samples

Each bug in `samples/` has a fixed version next to it that passes, except `SymmetricShop`:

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
| AgentRegistry | Two messages create the same agent, and the second `Dictionary.Add` throws |
| JobQueue | Two workers see one job, and the second `Dequeue` finds the queue empty |
| Notifier | A subscriber added during an await in `foreach` makes the loop throw |
| Lease | Two workers both claim a job by writing their name |
| PaymentTimeout | `Task.WhenAny` times out, but the charge still goes through afterwards |
| ReportCache | A timed-out `WaitAsync` releases a slot it never took |
| Downloads | `catch (TaskCanceledException)` misses a cancel that lands while `WaitAsync` waits |
| RealAgentCache | An ordinary class with no model attributes: two callers create the same agent across an await |
| RealRateGate | An ordinary class with no model attributes, checked with `--threads`: a cancel while waiting releases the gate twice |
| SymmetricShop | The GameShop bug with three callers and `SymmetricCallers` |

`SymmetricCounterLock` is a passing model with `SymmetricCallers`. The `Unsupported...` samples check the errors
tla-cs gives for C# it cannot read, and for `SymmetricCallers` with a liveness property.

## How it relates to tla-ts

tla-cs is modelled on [tla-ts](https://github.com/aidenybai/tla-ts), which model-checks TypeScript with TLA+,
and uses the same exit codes for a pass, a broken invariant and a broken liveness property (0, 12 and 13).
The main difference is in async code. tla-ts runs an exported async function as one step, through all its
awaits, so to find a race across an `await` its docs suggest splitting the function by hand into one action
per part ([Separate models](https://www.tla-ts.com/docs/separate-models)). tla-cs does that split for you.

## Development

`./check.sh` is the only test entry point, and it skips work whose inputs have not changed. It rebuilds when
`src/` changes, re-translates a sample when `src/` or the sample changes (diffing against the golden `.tla`
in `samples/<name>/expected/`), and re-runs TLC only when the emitted TLA+, the expectation or the TLC jar
changes. `--all` ignores the stamps; `--accept <sample>` takes new golden TLA+. It needs Bash, so on Windows
run it from Git Bash (from 0.5). CI runs the same script and
keeps its stamps between runs; [CHANGELOG.md](https://github.com/debuffjp/tla-cs/blob/main/CHANGELOG.md) lists what changed in each version.

## Licence

MIT. TLC is part of the TLA+ tools by Leslie Lamport and contributors. tla-cs is not affiliated with the
TLA+ Foundation.

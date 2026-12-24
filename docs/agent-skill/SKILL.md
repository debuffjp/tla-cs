---
name: tla-cs-model-check
description: Use when asked to check async or concurrent C# for races, double-spends, lost updates, stale caches or liveness, with the tla-cs tool (dotnet tla).
---

# Checking C# concurrency with tla-cs

0. Try the class as it is first: `dotnet tla check <File.cs|.csproj> --class Name` (add `--threads` for
   server or thread-pool code). Read the report: it lists made-up values, bounds and skipped methods. If a
   failure rests on a made-up value, check in the real code that the value can happen before calling it a bug.
   If the methods that matter were skipped, or you need a rule of your own, write a model as below.
1. Find the shared state and the operations that touch it. Write a separate `Name.Model.cs`
   with a `[TlaModel(Callers = 2)]` class: copy only the fields and the logic that matter.
2. Replace outside calls (database, HTTP, file) with private `[Stub]` methods. Give a stub that returns a
   value `[Values(...)]` or `[Range(min, max)]` unless it returns bool or an enum, and `[Throws(typeof(E))]`
   if the call can fail. Keep the real helper methods: awaiting a model method runs its body in the caller.
3. Give every public method parameter `[Values(...)]` or `[Range(min, max)]` unless it is bool or an enum.
4. Write what must stay true as `[Invariant] bool X() => ...;`, and what must eventually happen as
   `[Eventually]` or `[LeadsTo(nameof(Y))]`.
5. Bound anything that can grow forever: a guard such as `if (version >= 2) return;`, or `[Range]` on the field.
   Collections (`List`, `Queue`, `HashSet`, `Dictionary`, `ConcurrentDictionary`) hold at most 3 items unless
   the field has `[MaxCount(n)]`; strings are labels only (compare, use as keys, `[Values("a", "b")]`).
6. Choose the interleaving: leave the default for async code on one context; use
   `Interleave = Interleave.AtSharedAccess` for thread-pool code. If the search is slow with three or more
   callers and the model has no `[Eventually]` or `[LeadsTo]`, add `SymmetricCallers = true`.
7. Run `dotnet tla check Name.Model.cs`. On exit 150, fix the construct the message names, then rerun.
8. On exit 12 or 13, read the trace bottom-up: the last step breaks the check, earlier steps show the
   interleaving that set it up. Propose a fix in the real code, mirror it in the model, and rerun until it passes.
9. Report the trace and the fix. Say what the model leaves out (memory reordering, unmodelled callers),
   because a pass covers only what the model describes.

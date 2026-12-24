// Attributes and helpers that tla-cs model files use. This file has no dependencies,
// so a model file compiles on its own and the tool can embed it when it translates.
using System;

namespace TlaCs
{
    /// <summary>How finely calls interleave.</summary>
    public enum Interleave
    {
        /// <summary>Other callers run only at an await (single-threaded context, such as Unity's main thread).</summary>
        AtAwait,
        /// <summary>Every statement that reads or writes a model field is its own step (thread-pool code).</summary>
        AtSharedAccess,
    }

    /// <summary>Marks the class whose fields are the model's state.</summary>
    [AttributeUsage(AttributeTargets.Class)]
    public sealed class TlaModelAttribute : Attribute
    {
        /// <summary>How many calls can be in flight at once.</summary>
        public int Callers { get; set; } = 2;
        public Interleave Interleave { get; set; } = Interleave.AtAwait;
        /// <summary>
        /// Check each set of states that differ only in which caller is which once, instead of once per
        /// renaming of the callers. Fewer states, same invariants. Not allowed with [Eventually] or [LeadsTo].
        /// </summary>
        public bool SymmetricCallers { get; set; }
    }

    /// <summary>A pure bool method that must hold in every reachable state.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class InvariantAttribute : Attribute { }

    /// <summary>Same as [Invariant]; reads better next to [Eventually].</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class AlwaysAttribute : Attribute { }

    /// <summary>A pure bool method that must become true at some point in every behaviour.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class EventuallyAttribute : Attribute { }

    /// <summary>Whenever this pure bool method is true, the named one must become true later.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class LeadsToAttribute : Attribute
    {
        public LeadsToAttribute(string target) { Target = target; }
        public string Target { get; }
    }

    /// <summary>The method keeps getting called while it can run (weak fairness).</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class FairAttribute : Attribute { }

    /// <summary>An outside call (database, network). Awaiting it lets other callers run; its result is any value in [Values].</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class StubAttribute : Attribute { }

    /// <summary>On a [Stub]: awaiting it can throw one of these exceptions as well as complete.</summary>
    [AttributeUsage(AttributeTargets.Method)]
    public sealed class ThrowsAttribute : Attribute
    {
        public ThrowsAttribute(params Type[] exceptions) { Exceptions = exceptions; }
        public Type[] Exceptions { get; }
    }

    /// <summary>The values a parameter, or a stub's result, can take.</summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Parameter)]
    public sealed class ValuesAttribute : Attribute
    {
        public ValuesAttribute(params object[] values) { Values = values; }
        public object[] Values { get; }
    }

    /// <summary>Bounds an int parameter, a stub's result or a field. On a field, states outside the range are not explored.</summary>
    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Parameter | AttributeTargets.Field)]
    public sealed class RangeAttribute : Attribute
    {
        public RangeAttribute(int min, int max) { Min = min; Max = max; }
        public int Min { get; }
        public int Max { get; }
    }

    /// <summary>On a List, Queue, HashSet or Dictionary field: the most items it may hold. Without it, the limit is 3.</summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class MaxCountAttribute : Attribute
    {
        public MaxCountAttribute(int max) { Max = max; }
        public int Max { get; }
    }

    public static class Tla
    {
        /// <summary>Paths where the condition is false are not explored.</summary>
        public static void Assume(bool condition) { }
    }
}

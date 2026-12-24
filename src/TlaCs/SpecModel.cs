using Microsoft.CodeAnalysis;

namespace TlaCs.Tool;

public enum TypeKind { Int, Bool, Enum, Array, Str, Seq, List, Queue, Set, Dict, Label }

/// <summary>
/// A model type. For a collection, Elem is the element (or value) type, Key the dictionary key type and Length the
/// most items it may hold.
/// </summary>
public sealed record TlaType(TypeKind Kind, string? EnumName = null, IReadOnlyList<string>? Members = null, TlaType? Elem = null, int Length = 0, TlaType? Key = null)
{
    /// <summary>How a C# null string is written in TLA+.</summary>
    public const string Null = "\"<null>\"";

    public static readonly TlaType Int = new(TypeKind.Int);
    public static readonly TlaType Bool = new(TypeKind.Bool);
    public static readonly TlaType Str = new(TypeKind.Str);

    public string Default => Kind switch
    {
        TypeKind.Int => "0",
        TypeKind.Bool => "FALSE",
        TypeKind.Str or TypeKind.Label => Null,
        TypeKind.Enum => Tla.Str(Members![0]),
        TypeKind.Array => $"[i \\in 1..{Length} |-> {Elem!.Default}]",
        TypeKind.Seq or TypeKind.List or TypeKind.Queue => "<<>>",
        TypeKind.Set => "{}",
        TypeKind.Dict => "<<>>",
        _ => throw new InvalidOperationException(),
    };
}

public enum VarKind { Field, Local, Pc, Lock, Semaphore, Failure, Temp, Channel, BranchPc }

public sealed class StateVar
{
    public required string Name { get; init; }
    public required string CsName { get; init; }
    public required TlaType Type { get; init; }
    public required VarKind Kind { get; init; }
    public bool PerCaller { get; init; }
    public string? Method { get; init; }
    public required string Init { get; init; }
    public string Comment { get; init; } = "";
}

/// <summary>One way through a segment: its conditions and the new value of every variable it changes.</summary>
public sealed class Disjunct
{
    public List<string> Conds { get; } = new();
    /// <summary>Variable name to its full new value (for per-caller variables, already wrapped in EXCEPT).</summary>
    public Dictionary<string, string> Updates { get; } = new();
}

public sealed record ActionParam(string Name, string Domain);

public enum ActionKind { Start, Resume, Step, Sync }

public sealed class TlaAction
{
    public required string Name { get; init; }
    public required string Method { get; init; }
    public required ActionKind Kind { get; init; }
    public bool PerCaller { get; init; }
    public string? PcGuard { get; init; }
    public List<ActionParam> Params { get; } = new();
    public List<Disjunct> Disjuncts { get; } = new();
    public required int Line { get; init; }
    public required string Description { get; init; }
    public bool Fair { get; init; }
    /// <summary>The variable that holds this action's position (pc, or a WhenAll branch's variable).</summary>
    public string PcVar { get; init; } = "pc";
    public List<string> ExtraGuards { get; init; } = new();
    /// <summary>For a real class: parameters whose values were made up, with the C# they stand for.</summary>
    public Dictionary<string, string> Invented { get; } = new();
    /// <summary>For a real class: actions split from one step share a group, and are fair together.</summary>
    public string? FairGroup { get; init; }
}

public sealed record NamedExpr(string Name, string Expr, string CsName, int Line);

public sealed class LabelInfo
{
    public required string Name { get; init; }
    public required string Method { get; init; }
    public required int Line { get; init; }
    /// <summary>What the caller is waiting at, as C# source.</summary>
    public required string Text { get; init; }
    /// <summary>For the second half of a split write: the C# field it writes.</summary>
    public string? Writes { get; init; }
}

public sealed class SpecModel
{
    public required string ModuleName { get; init; }
    public required string SourceFile { get; init; }
    public required int Callers { get; init; }
    public required bool SharedAccess { get; init; }
    /// <summary>Callers are model values under a TLC SYMMETRY set, not the numbers 1..n.</summary>
    public bool SymmetricCallers { get; init; }
    public List<StateVar> Vars { get; } = new();
    public List<TlaAction> Actions { get; } = new();
    public List<NamedExpr> Invariants { get; } = new();
    public List<NamedExpr> Properties { get; } = new();
    public List<string> Constraints { get; } = new();
    public List<LabelInfo> Labels { get; } = new();
    public bool HasCallers => Vars.Any(v => v.Kind == VarKind.Pc);
    public bool UsesSequences { get; set; }
    public bool UsesFiniteSets { get; set; }
    /// <summary>C# names of int fields with no [Range] that the model adds to; one of them may grow without end.</summary>
    public List<string> Growing { get; } = new();
    /// <summary>For a real class: what was read, skipped and made up, printed with the result.</summary>
    public List<string> Report { get; } = new();
    /// <summary>For a real class: what a pass does not cover, printed after it.</summary>
    public List<string> NotCovered { get; } = new();
    /// <summary>Helper operators the actions use, by name, in the order they were first needed.</summary>
    public List<string> Helpers { get; } = new();
}

public sealed class TranslationException : Exception
{
    public Location? Location { get; }
    public TranslationException(string message, SyntaxNode? node = null) : base(message) => Location = node?.GetLocation();
    public TranslationException(string message, Location? location) : base(message) => Location = location;

    public string Format()
    {
        if (Location is null || !Location.IsInSource) return "error: " + Message;
        var span = Location.GetLineSpan();
        return $"{Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}: error: {Message}";
    }
}

public static class Tla
{
    public static string Str(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "ASSUME","ASSUMPTION","AXIOM","CASE","CHOOSE","CONSTANT","CONSTANTS","DOMAIN","ELSE","ENABLED","EXCEPT","EXTENDS",
        "IF","IN","INSTANCE","LET","LOCAL","MODULE","OTHER","SF_","SUBSET","THEN","THEOREM","UNCHANGED","UNION","VARIABLE",
        "VARIABLES","WF_","WITH","Init","Next","Spec","vars","pc","Callers","Fairness","Bounds","BOOLEAN","TRUE","FALSE","Nat","Int",
        "c","failedAt","NoFailures","NoStuckCallers","thrown","Len","Head","Tail","Append","Cardinality",
        "Put","Drop","Pick","SeqHas","SeqIndexOf","SeqRemoveAt","SeqRemove","SeqInsert",
        // Symmetric callers add these and everything the TLC module defines.
        "Symmetry","caller1","caller2","caller3","caller4","caller5","caller6","caller7","caller8",
        "Print","PrintT","Assert","JavaTime","TLCGet","TLCSet","Permutations","SortSeq","RandomElement","Any","ToString","TLCEval",
    };

    public static string Ident(string name) => Reserved.Contains(name) ? name + "_" : name;

    /// <summary>Wraps an expression in parentheses unless it is clearly one token.</summary>
    public static string Paren(string e)
    {
        if (IsAtomic(e)) return e;
        return "(" + e + ")";
    }

    static bool IsAtomic(string e)
    {
        if (e.Length == 0) return true;
        if (e[0] == '~') return IsAtomic(e[1..]);
        if (e.StartsWith('"') && e.EndsWith('"') && e.IndexOf('"', 1) == e.Length - 1) return true;
        bool simple = true;
        foreach (var ch in e) if (!(char.IsLetterOrDigit(ch) || ch == '_' || ch == '[' || ch == ']' || ch == '.')) { simple = false; break; }
        if (simple) return true;
        if ((e[0] == '(' || e[0] == '[' || e[0] == '<') && Closes(e)) return true;
        return false;
    }

    /// <summary>True when the bracket opened at position 0 closes at the last character.</summary>
    static bool Closes(string e)
    {
        int depth = 0; bool inStr = false;
        for (int i = 0; i < e.Length; i++)
        {
            char ch = e[i];
            if (ch == '"') inStr = !inStr;
            if (inStr) continue;
            if (ch == '(' || ch == '[' || (ch == '<' && i + 1 < e.Length && e[i + 1] == '<')) { depth++; if (ch == '<') i++; }
            else if (ch == ')' || ch == ']' || (ch == '>' && i + 1 < e.Length && e[i + 1] == '>')) { depth--; if (ch == '>') i++; if (depth == 0 && i < e.Length - 1) return false; }
        }
        return depth == 0;
    }
}

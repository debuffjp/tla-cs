using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TlaCs.Tool;

/// <summary>
/// List, Queue, HashSet, Dictionary and ConcurrentDictionary. A list or queue is a TLA+ sequence, a set is a set and a
/// dictionary is a function from its keys. Each collection has a size limit; growing past it is reported as a failure,
/// so a limit that is too small shows up instead of hiding states. Operations that throw in .NET throw here too.
/// </summary>
public sealed partial class Translator
{
    const int DefaultMaxCount = 3;
    int _localMaxCount = DefaultMaxCount;
    bool _usesFiniteSets;

    enum Coll { List, Queue, Set, Dict, ConcurrentDict }

    static Coll? CollOf(ITypeSymbol? t)
    {
        if (t is not INamedTypeSymbol { IsGenericType: true } nt) return null;
        var ns = nt.ContainingNamespace?.ToDisplayString();
        if (ns == "System.Collections.Generic")
            return nt.Name switch { "List" => Coll.List, "Queue" => Coll.Queue, "HashSet" => Coll.Set, "Dictionary" => Coll.Dict, _ => null };
        if (ns == "System.Collections.Concurrent" && nt.Name == "ConcurrentDictionary") return Coll.ConcurrentDict;
        return null;
    }

    Coll? CollOf(ExpressionSyntax e) => CollOf(Sem.GetTypeInfo(e).Type);

    TlaType CollectionType(INamedTypeSymbol nt, Coll kind, SyntaxNode where, int max)
    {
        TlaType Elem(ITypeSymbol t)
        {
            if (CollOf(t) is not null || t is IArrayTypeSymbol) throw new TranslationException("collections of collections or arrays are not supported; use a dictionary of ints, bools, enums or strings", where);
            return TypeOf(t, where);
        }
        if (kind is Coll.List or Coll.Queue) _usesSequences = true;
        return kind switch
        {
            Coll.List => new TlaType(TypeKind.List, Elem: Elem(nt.TypeArguments[0]), Length: max),
            Coll.Queue => new TlaType(TypeKind.Queue, Elem: Elem(nt.TypeArguments[0]), Length: max),
            Coll.Set => new TlaType(TypeKind.Set, Elem: Elem(nt.TypeArguments[0]), Length: max),
            _ => new TlaType(TypeKind.Dict, Key: Elem(nt.TypeArguments[0]), Elem: Elem(nt.TypeArguments[1]), Length: max),
        };
    }

    void Use(string helper)
    {
        switch (helper)
        {
            case "SeqIndexOf": Use("SeqHas"); break;
            case "SeqRemove": Use("SeqHas"); Use("SeqIndexOf"); Use("SeqRemoveAt"); break;
        }
        if (!_spec.Helpers.Contains(helper)) _spec.Helpers.Add(helper);
    }

    string Card(string set) { _usesFiniteSets = true; return $"Cardinality({set})"; }

    string CountOf(TypeKind k, string v) => k switch
    {
        TypeKind.List or TypeKind.Queue or TypeKind.Seq => $"Len({v})",
        TypeKind.Set => Card(v),
        _ => Card($"DOMAIN {Tla.Paren(v)}"),
    };

    static TypeKind KindOf(Coll c) => c switch { Coll.List => TypeKind.List, Coll.Queue => TypeKind.Queue, Coll.Set => TypeKind.Set, _ => TypeKind.Dict };

    /// <summary>The field or local a collection expression names, with its type (and so its size limit).</summary>
    (string Var, TlaType Type, bool IsField) CollVar(MethodCtx ctx, Path p, ExpressionSyntax e)
    {
        while (e is ParenthesizedExpressionSyntax pe) e = pe.Expression;
        var sym = Sem.GetSymbolInfo(e).Symbol;
        if (sym is IFieldSymbol f && _fieldVars.TryGetValue(f, out var fv)) return (fv.Name, fv.Type, true);
        if (sym is ILocalSymbol or IParameterSymbol)
        {
            var t = sym is ILocalSymbol l ? l.Type : ((IParameterSymbol)sym).Type;
            return (LocalName(ctx, p, sym, e), TypeOf(t, e), false);
        }
        throw new TranslationException("use a collection held in a model field or a local", e);
    }

    int MaxOf(ExpressionSyntax receiver)
    {
        while (receiver is ParenthesizedExpressionSyntax pe) receiver = pe.Expression;
        if (receiver is MemberAccessExpressionSyntax { Name.Identifier.Text: "Keys" or "Values" } kv) receiver = kv.Expression;
        return Sem.GetSymbolInfo(receiver).Symbol is IFieldSymbol f && _fieldVars.TryGetValue(f, out var fv) ? fv.Type.Length : _localMaxCount;
    }

    string CsName(ExpressionSyntax receiver) => receiver.ToString();

    /// <summary>A collection value written in C#: new(), new List&lt;T&gt;(), [] or an initializer, or a copy of another collection.</summary>
    string? CollectionValue(Path p, ExpressionSyntax e, MethodCtx ctx)
    {
        var t = Sem.GetTypeInfo(e).ConvertedType ?? Sem.GetTypeInfo(e).Type;
        var kind = CollOf(t);
        if (kind is null) return null;
        IReadOnlyList<ExpressionSyntax>? items = null;
        ArgumentListSyntax? args = null;
        switch (e)
        {
            case BaseObjectCreationExpressionSyntax oc:
                args = oc.ArgumentList;
                items = oc.Initializer?.Expressions;
                break;
            case CollectionExpressionSyntax ce:
                items = ce.Elements.Select(el => el is ExpressionElementSyntax ee ? ee.Expression : throw new TranslationException("spread elements are not supported", el)).ToList();
                break;
            default:
                return null;
        }
        string value = KindOf(kind.Value) == TypeKind.Set ? "{}" : "<<>>";
        if (args is { Arguments.Count: > 0 })
        {
            var a = args.Arguments[0].Expression;
            if (args.Arguments.Count == 1 && ArrayItems(a) is { } given && items is null) items = given;
            else if (CollOf(a) is not null || Sem.GetTypeInfo(a).Type is IArrayTypeSymbol)
            {
                if (args.Arguments.Count > 1) throw new TranslationException("comparers are not supported", args);
                var src = Expr(p, a, ctx);
                var from = CollOf(a);
                value = (KindOf(kind.Value), from is null ? TypeKind.List : KindOf(from.Value)) switch
                {
                    (var x, var y) when x == y => src,
                    (TypeKind.List or TypeKind.Queue, TypeKind.List or TypeKind.Queue) => src,
                    _ => throw new TranslationException("copy a collection into one of the same kind, such as new List<int>(otherList)", a),
                };
            }
            else if (Sem.GetTypeInfo(a).Type?.SpecialType != SpecialType.System_Int32 || args.Arguments.Count > 1)
                throw new TranslationException("only new(), a capacity or a copy of another collection are supported here", args);
        }
        if (items is null || items.Count == 0) return value;
        if (KindOf(kind.Value) == TypeKind.Dict)
        {
            Use("Put");
            foreach (var it in items)
            {
                var (k, v) = it switch
                {
                    InitializerExpressionSyntax { Expressions.Count: 2 } ie => (ie.Expressions[0], ie.Expressions[1]),
                    AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax iea } asg when iea.ArgumentList.Arguments.Count == 1 => (iea.ArgumentList.Arguments[0].Expression, asg.Right),
                    _ => throw new TranslationException("write dictionary items as { key, value } or [key] = value", it),
                };
                value = $"Put({value}, {Expr(p, k, ctx)}, {Expr(p, v, ctx)})";
            }
            return value;
        }
        var parts = items.Select(x => Expr(p, x, ctx)).ToList();
        return KindOf(kind.Value) == TypeKind.Set ? "{" + string.Join(", ", parts) + "}" : "<<" + string.Join(", ", parts) + ">>";
    }

    /// <summary>The out target of a TryGetValue, TryDequeue and the like: out var x, out _, a local or a model field.</summary>
    string? OutTarget(MethodCtx ctx, Path p, ArgumentSyntax arg)
    {
        var e = arg.Expression;
        return e switch
        {
            DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax sv } => LocalName(ctx, p, Sem.GetDeclaredSymbol(sv)!, sv),
            DeclarationExpressionSyntax { Designation: DiscardDesignationSyntax } => null,
            IdentifierNameSyntax { Identifier.Text: "_" } => null,
            _ => Sem.GetSymbolInfo(e).Symbol is ILocalSymbol l ? LocalName(ctx, p, l, e)
                : FieldVarOf(e) is { Kind: VarKind.Field } fv ? fv.Name
                : throw new TranslationException("use out var x, out _, a local or a model field", e),
        };
    }

    /// <summary>
    /// A method call on a collection. Changes go into the path; the result is the call's value in TLA+ ("" for void).
    /// Whether it throws (a missing key, an empty queue, a full collection) is decided before the statement runs.
    /// </summary>
    string? CollectionCall(MethodCtx ctx, Path p, InvocationExpressionSyntax inv)
    {
        if (inv.Expression is not MemberAccessExpressionSyntax ma) return null;
        var receiver = ma.Expression;
        var name = ma.Name.Identifier.Text;
        var args = inv.ArgumentList.Arguments;
        string Arg(int i) => Expr(p, args[i].Expression, ctx);

        if (receiver is MemberAccessExpressionSyntax { Name.Identifier.Text: "Keys" or "Values" } kv && CollOf(kv.Expression) is Coll.Dict or Coll.ConcurrentDict)
        {
            var d = Expr(p, kv.Expression, ctx);
            if (name != "Contains") throw new TranslationException($"{kv.Name}.{name} is not supported; Contains, Count and foreach are", inv);
            var x = Arg(0);
            return kv.Name.Identifier.Text == "Keys" ? $"{Tla.Paren(x)} \\in DOMAIN {Tla.Paren(d)}" : $"\\E k \\in DOMAIN {Tla.Paren(d)} : {Tla.Paren(d)}[k] = {Tla.Paren(x)}";
        }

        var kind = CollOf(receiver);
        if (kind is null) return null;
        bool reads = name is "Contains" or "ContainsKey" or "ContainsValue" or "IndexOf" or "Peek" or "GetValueOrDefault" or "ToList";
        if (ctx == MethodCtx.Constant && !reads) throw new TranslationException("invariants must not change state", inv);
        var (v, type, isField) = ctx == MethodCtx.Constant ? ("", TlaType.Int, true) : CollVar(ctx, p, receiver);
        var cur = Expr(p, receiver, ctx);
        if (isField) p.Touched = true;
        void Set(string value) => p.Env[v] = value;
        string Out(int i, string value)
        {
            var target = OutTarget(ctx, p, args[i]);
            if (target is not null) p.Env[target] = value;
            return value;
        }
        var c = Tla.Paren(cur);

        switch (kind.Value, name)
        {
            case (Coll.List or Coll.Queue, "Contains"): Use("SeqHas"); return $"SeqHas({cur}, {Arg(0)})";
            case (Coll.List or Coll.Queue, "Clear"): Set("<<>>"); return "";
            case (Coll.List or Coll.Queue, "ToList"): return cur;
            case (Coll.List, "Add"): Set($"Append({cur}, {Arg(0)})"); return "";
            case (Coll.List, "IndexOf"): Use("SeqIndexOf"); return $"SeqIndexOf({cur}, {Arg(0)})";
            case (Coll.List, "Insert"): Use("SeqInsert"); Set($"SeqInsert({cur}, {PlusOne(Arg(0))}, {Arg(1)})"); return "";
            case (Coll.List, "RemoveAt"): Use("SeqRemoveAt"); Set($"SeqRemoveAt({cur}, {PlusOne(Arg(0))})"); return "";
            case (Coll.List, "Remove"):
            {
                var x = Arg(0);
                Use("SeqRemove");
                Set($"SeqRemove({cur}, {x})");
                return $"SeqHas({cur}, {x})";
            }
            case (Coll.Queue, "Enqueue"): Set($"Append({cur}, {Arg(0)})"); return "";
            case (Coll.Queue, "Peek"): return $"Head({cur})";
            case (Coll.Queue, "Dequeue"): Set($"Tail({cur})"); return $"Head({cur})";
            case (Coll.Queue, "TryDequeue" or "TryPeek"):
            {
                var elem = type.Elem?.Default ?? "0";
                var has = $"{c} # <<>>";
                Out(0, $"IF {has} THEN Head({cur}) ELSE {elem}");
                if (name == "TryDequeue") Set($"IF {has} THEN Tail({cur}) ELSE {cur}");
                return has;
            }
            case (Coll.Set, "Contains"): return $"{Tla.Paren(Arg(0))} \\in {c}";
            case (Coll.Set, "Add"):
            {
                var x = Arg(0);
                Set($"{c} \\cup {{{x}}}");
                return $"{Tla.Paren(x)} \\notin {c}";
            }
            case (Coll.Set, "Remove"):
            {
                var x = Arg(0);
                Set($"{c} \\ {{{x}}}");
                return $"{Tla.Paren(x)} \\in {c}";
            }
            case (Coll.Set, "Clear"): Set("{}"); return "";
            case (Coll.Dict or Coll.ConcurrentDict, "ContainsKey"): return $"{Tla.Paren(Arg(0))} \\in DOMAIN {c}";
            case (Coll.Dict or Coll.ConcurrentDict, "ContainsValue"): return $"\\E k \\in DOMAIN {c} : {c}[k] = {Tla.Paren(Arg(0))}";
            case (Coll.Dict or Coll.ConcurrentDict, "GetValueOrDefault"):
            {
                var k = Arg(0);
                var def = args.Count > 1 ? Arg(1) : type.Elem?.Default ?? "0";
                return $"IF {Tla.Paren(k)} \\in DOMAIN {c} THEN {c}[{k}] ELSE {def}";
            }
            case (Coll.Dict or Coll.ConcurrentDict, "TryGetValue"):
            {
                var k = Arg(0);
                var has = $"{Tla.Paren(k)} \\in DOMAIN {c}";
                Out(1, $"IF {has} THEN {c}[{k}] ELSE {type.Elem!.Default}");
                return has;
            }
            case (Coll.Dict, "Add"): { var k = Arg(0); var x = Arg(1); Use("Put"); Set($"Put({cur}, {k}, {x})"); return ""; }
            case (Coll.Dict or Coll.ConcurrentDict, "TryAdd"):
            {
                var k = Arg(0); var x = Arg(1);
                var has = $"{Tla.Paren(k)} \\in DOMAIN {c}";
                Use("Put");
                Set($"IF {has} THEN {cur} ELSE Put({cur}, {k}, {x})");
                return Negate(has);
            }
            case (Coll.Dict or Coll.ConcurrentDict, "Remove" or "TryRemove"):
            {
                if (kind == Coll.ConcurrentDict && name == "Remove") break;
                var k = Arg(0);
                var has = $"{Tla.Paren(k)} \\in DOMAIN {c}";
                if (args.Count > 1) Out(1, $"IF {has} THEN {c}[{k}] ELSE {type.Elem!.Default}");
                else if (name == "TryRemove") throw new TranslationException("use TryRemove(key, out var value)", inv);
                Use("Drop");
                Set($"Drop({cur}, {k})");
                return has;
            }
            case (Coll.Dict or Coll.ConcurrentDict, "Clear"): Set("<<>>"); return "";
            case (Coll.ConcurrentDict, "GetOrAdd"):
            {
                var k = Arg(0);
                if (args[1].Expression is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)
                    throw new TranslationException("GetOrAdd with a value factory is supported as a statement on its own, such as var x = cache.GetOrAdd(key, k => Create(k));", inv);
                var x = Arg(1);
                var has = $"{Tla.Paren(k)} \\in DOMAIN {c}";
                Use("Put");
                Set($"IF {has} THEN {cur} ELSE Put({cur}, {k}, {x})");
                return $"IF {has} THEN {c}[{k}] ELSE {x}";
            }
            case (Coll.ConcurrentDict, "AddOrUpdate"):
            {
                var k = Arg(0);
                var add = args[1].Expression is LambdaExpressionSyntax al ? LambdaValue(p, al, ctx, k) : Arg(1);
                if (args[2].Expression is not LambdaExpressionSyntax ul) throw new TranslationException("pass the update as a lambda, such as (k, old) => old + 1", args[2]);
                var has = $"{Tla.Paren(k)} \\in DOMAIN {c}";
                var upd = LambdaValue(p, ul, ctx, k, $"{c}[{k}]");
                var nv = $"IF {has} THEN {upd} ELSE {add}";
                Use("Put");
                Set($"Put({cur}, {k}, {nv})");
                return nv;
            }
            case (Coll.ConcurrentDict, "TryUpdate"):
            {
                var k = Arg(0); var x = Arg(1); var cmp = Arg(2);
                var ok = $"{Tla.Paren(k)} \\in DOMAIN {c} /\\ {c}[{k}] = {Tla.Paren(cmp)}";
                Use("Put");
                Set($"IF {ok} THEN Put({cur}, {k}, {x}) ELSE {cur}");
                return ok;
            }
        }
        var typeName = kind.Value switch { Coll.ConcurrentDict => "ConcurrentDictionary", Coll.Set => "HashSet", Coll.Dict => "Dictionary", _ => kind.Value.ToString() };
        throw new TranslationException($"{typeName}.{name} is not supported in a model yet", inv);
    }

    /// <summary>A lambda used as a value: its single expression, with its parameters bound to the given values.</summary>
    string LambdaValue(Path p, LambdaExpressionSyntax lam, MethodCtx ctx, params string[] values)
    {
        if (lam.ExpressionBody is null) throw new TranslationException("use a lambda with a single expression here", lam);
        var prms = lam switch
        {
            SimpleLambdaExpressionSyntax s => new[] { s.Parameter },
            ParenthesizedLambdaExpressionSyntax pl => pl.ParameterList.Parameters.ToArray(),
            _ => Array.Empty<ParameterSyntax>(),
        };
        var sub = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        for (int i = 0; i < prms.Length && i < values.Length; i++) sub[Sem.GetDeclaredSymbol(prms[i])!] = Tla.Paren(values[i]);
        ctx.Substitutions.Push(sub);
        try { return Expr(p, lam.ExpressionBody, ctx); }
        finally { ctx.Substitutions.Pop(); }
    }

    /// <summary>dict[key] on a Dictionary, or list[i] on a List: the TLA+ element.</summary>
    string? CollectionElement(Path p, ElementAccessExpressionSyntax ea, MethodCtx ctx)
    {
        var kind = CollOf(ea.Expression);
        if (kind is null) return null;
        var whole = Expr(p, ea.Expression, ctx);
        var idx = Expr(p, ea.ArgumentList.Arguments[0].Expression, ctx);
        return kind switch
        {
            Coll.List => $"{Tla.Paren(whole)}[{PlusOne(idx)}]",
            Coll.Dict or Coll.ConcurrentDict => $"{Tla.Paren(whole)}[{idx}]",
            _ => throw new TranslationException("only lists and dictionaries can be indexed", ea),
        };
    }


    sealed record Check(string Fails, ITypeSymbol? Exception, string Message);

    static readonly HashSet<string> ThrowingOrGrowing = new()
    {
        "Add", "Insert", "RemoveAt", "Enqueue", "Dequeue", "Peek", "TryAdd", "GetOrAdd", "AddOrUpdate",
    };

    bool HasCollectionChecks(SyntaxNode n) =>
        n.DescendantNodesAndSelf(x => x is not (LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)).Any(x => x switch
        {
            ElementAccessExpressionSyntax ea => CollOf(ea.Expression) is Coll.List or Coll.Dict or Coll.ConcurrentDict,
            InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } => ThrowingOrGrowing.Contains(ma.Name.Identifier.Text) && CollOf(ma.Expression) is not null,
            _ => false,
        });

    /// <summary>
    /// Before a statement runs: for each collection operation in it that can throw (a missing key, an index out of
    /// range, an empty queue, a duplicate Add) or grow past its limit, a path where it does. The path that goes on
    /// is the one where none of them do.
    /// </summary>
    void ApplyChecks(MethodCtx ctx, Path p, SyntaxNode? node, List<Path> outs, List<Ending> done)
    {
        if (node is null || ctx == MethodCtx.Constant || !HasCollectionChecks(node)) return;
        var checks = new List<Check>();
        Scan(ctx, p.Clone(), node, null, checks);
        foreach (var ch in checks)
        {
            var bad = p.Clone();
            bad.AtStart = false;
            AddCond(bad, ch.Fails);
            if (ch.Exception is null && _real)
            {
                // A real class: the size limit is tla-cs's bound, not a bug, so that call is simply not followed further.
                Note("bounds", "collections hold at most 3 items ([MaxCount] on a field changes it); a call that would add more is not followed past that point");
                bad.Frames = ImmutableStack<Frame>.Empty;
                done.Add(new Ending(bad, "idle"));
            }
            else if (ch.Exception is null)
            {
                Fail(bad, node, Tla.Str(ch.Message));
                bad.Frames = ImmutableStack<Frame>.Empty;
                done.Add(new Ending(bad, "idle"));
            }
            else
            {
                Throw(bad, ch.Exception, node, ch.Message);
                outs.Add(bad);
            }
            AddCond(p, Negate(ch.Fails));
        }
    }

    ITypeSymbol ExceptionType(string metadataName)
    {
        var t = Sem.Compilation.GetTypeByMetadataName(metadataName) ?? throw new TranslationException($"internal: cannot find {metadataName}");
        return t;
    }

    /// <summary>Walks an expression in evaluation order on a scratch path, collecting checks; guard holds what must be true for a part to run.</summary>
    void Scan(MethodCtx ctx, Path sp, SyntaxNode n, string? guard, List<Check> checks)
    {
        string When(string fails) => guard is null ? fails : $"{Tla.Paren(guard)} /\\ {Tla.Paren(fails)}";
        string And(string cond) => guard is null ? cond : $"{Tla.Paren(guard)} /\\ {Tla.Paren(cond)}";
        string At(SyntaxNode x) => $"`{Short(x)}` at {_spec.SourceFile}:{Line(x)}";
        void Thrown(string fails, string type, SyntaxNode at)
        {
            var t = ExceptionType(type);
            checks.Add(new Check(When(fails), t, $"{t.Name} from {At(at)} was not caught"));
        }
        void Full(string fails, ExpressionSyntax receiver, SyntaxNode at)
        {
            var max = MaxOf(receiver);
            checks.Add(new Check(When(fails), null, $"{CsName(receiver)} grew past its limit of {max} items at {_spec.SourceFile}:{Line(at)}; raise [MaxCount] if the code allows more"));
        }

        switch (n)
        {
            case LambdaExpressionSyntax or AnonymousMethodExpressionSyntax:
                return;
            case BinaryExpressionSyntax be when be.IsKind(SyntaxKind.LogicalAndExpression) || be.IsKind(SyntaxKind.LogicalOrExpression):
            {
                Scan(ctx, sp, be.Left, guard, checks);
                var l = Expr(sp, be.Left, ctx);
                Scan(ctx, sp, be.Right, And(be.IsKind(SyntaxKind.LogicalAndExpression) ? l : Negate(l)), checks);
                return;
            }
            case ConditionalExpressionSyntax ce:
            {
                Scan(ctx, sp, ce.Condition, guard, checks);
                var cond = Expr(sp, ce.Condition, ctx);
                Scan(ctx, sp, ce.WhenTrue, And(cond), checks);
                Scan(ctx, sp, ce.WhenFalse, And(Negate(cond)), checks);
                return;
            }
            case AssignmentExpressionSyntax asg when asg.Left is ElementAccessExpressionSyntax lea && CollOf(lea.Expression) is { } lk:
            {
                Scan(ctx, sp, lea.Expression, guard, checks);
                Scan(ctx, sp, lea.ArgumentList, guard, checks);
                var whole = Expr(sp, lea.Expression, ctx);
                var key = Expr(sp, lea.ArgumentList.Arguments[0].Expression, ctx);
                bool simple = asg.IsKind(SyntaxKind.SimpleAssignmentExpression);
                if (lk is Coll.List) Thrown(OutOfRange(key, whole, false), "System.ArgumentOutOfRangeException", lea);
                else if (!simple) Thrown($"{Tla.Paren(key)} \\notin DOMAIN {Tla.Paren(whole)}", "System.Collections.Generic.KeyNotFoundException", lea);
                Scan(ctx, sp, asg.Right, guard, checks);
                if (lk is not Coll.List && simple)
                    Full($"{Tla.Paren(key)} \\notin DOMAIN {Tla.Paren(whole)} /\\ {CountOf(TypeKind.Dict, whole)} >= {MaxOf(lea.Expression)}", lea.Expression, lea);
                return;
            }
            case ElementAccessExpressionSyntax ea when CollOf(ea.Expression) is { } ek:
            {
                Scan(ctx, sp, ea.Expression, guard, checks);
                Scan(ctx, sp, ea.ArgumentList, guard, checks);
                var whole = Expr(sp, ea.Expression, ctx);
                var key = Expr(sp, ea.ArgumentList.Arguments[0].Expression, ctx);
                if (ek is Coll.List) Thrown(OutOfRange(key, whole, false), "System.ArgumentOutOfRangeException", ea);
                else if (ek is Coll.Dict or Coll.ConcurrentDict) Thrown($"{Tla.Paren(key)} \\notin DOMAIN {Tla.Paren(whole)}", "System.Collections.Generic.KeyNotFoundException", ea);
                return;
            }
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma } inv when CollOf(ma.Expression) is { } k:
            {
                Scan(ctx, sp, ma.Expression, guard, checks);
                Scan(ctx, sp, inv.ArgumentList, guard, checks);
                var name = ma.Name.Identifier.Text;
                if (!ThrowingOrGrowing.Contains(name)) { CollectionCall(ctx, sp, inv); return; }
                var whole = Expr(sp, ma.Expression, ctx);
                var args = inv.ArgumentList.Arguments;
                string Arg(int i) => Expr(sp, args[i].Expression, ctx);
                var max = MaxOf(ma.Expression);
                switch (k, name)
                {
                    case (Coll.List, "Add"): case (Coll.Queue, "Enqueue"):
                        Full($"Len({whole}) >= {max}", ma.Expression, inv);
                        break;
                    case (Coll.List, "Insert"):
                        Thrown(OutOfRange(Arg(0), whole, true), "System.ArgumentOutOfRangeException", inv);
                        Full($"Len({whole}) >= {max}", ma.Expression, inv);
                        break;
                    case (Coll.List, "RemoveAt"):
                        Thrown(OutOfRange(Arg(0), whole, false), "System.ArgumentOutOfRangeException", inv);
                        break;
                    case (Coll.Queue, "Dequeue" or "Peek"):
                        Thrown($"{Tla.Paren(whole)} = <<>>", "System.InvalidOperationException", inv);
                        break;
                    case (Coll.Set, "Add"):
                        Full($"{Tla.Paren(Arg(0))} \\notin {Tla.Paren(whole)} /\\ {Card(whole)} >= {max}", ma.Expression, inv);
                        break;
                    case (Coll.Dict, "Add"):
                    {
                        var key = Arg(0);
                        Thrown($"{Tla.Paren(key)} \\in DOMAIN {Tla.Paren(whole)}", "System.ArgumentException", inv);
                        Full($"{CountOf(TypeKind.Dict, whole)} >= {max}", ma.Expression, inv);
                        break;
                    }
                    case (Coll.Dict or Coll.ConcurrentDict, "TryAdd" or "GetOrAdd" or "AddOrUpdate"):
                        Full($"{Tla.Paren(Arg(0))} \\notin DOMAIN {Tla.Paren(whole)} /\\ {CountOf(TypeKind.Dict, whole)} >= {max}", ma.Expression, inv);
                        break;
                }
                // Run the call on the scratch path too, so later checks in the statement see its changes.
                if (!(name == "GetOrAdd" && args[1].Expression is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)) CollectionCall(ctx, sp, inv);
                return;
            }
        }
        foreach (var child in n.ChildNodes()) Scan(ctx, sp, child, guard, checks);
    }

    /// <summary>One MoveNext of a foreach: checks the collection was not changed, then takes the next item or ends the loop.</summary>
    /// <summary>One MoveNext of a foreach. Live is the collection as it is now (null for a copy); Watch is set when
    /// changing it makes MoveNext throw (never for ConcurrentDictionary).</summary>
    sealed record ForEachItem(SyntaxNode Node, string Snap, string Pos, string? Watch, string? Live, string Mode, string? ElemVar, string? KeyVar, StatementSyntax Body, int Max, string Text) : Item(Node);

    /// <summary>A variable of the translator's own, kept per caller only when a later step reads it (like a local).</summary>
    string Hidden(MethodCtx ctx, Path p, SyntaxNode node, string what, TlaType t, string csName)
    {
        var scope = p.CurScope;
        var key = $"#{what}{node.SpanStart}@{scope}";
        if (ctx.LocalNames.TryGetValue(key, out var n)) return n;
        var label = ctx.Scopes.TryGetValue(scope, out var si) ? si.Label : "";
        n = Tla.Ident($"{ctx.Name}_{(label.Length > 0 ? label + "_" : "")}{what}{ctx.Next(what)}");
        ctx.LocalNames[key] = n;
        if (ctx.PerCaller && (_storeAll || _storedSet.Contains(n)))
            StoreVar(ctx, new StateVar { Name = n, CsName = csName, Type = t, Kind = VarKind.Temp, PerCaller = true, Method = ctx.Sym!.Name, Init = $"[c \\in Callers |-> {t.Default}]", Comment = $"{csName}, per caller" });
        return n;
    }

    TlaType TypeOfExpr(ExpressionSyntax e) =>
        Sem.GetSymbolInfo(e).Symbol is IFieldSymbol f && _fieldVars.TryGetValue(f, out var fv) ? fv.Type : TypeOf(Sem.GetTypeInfo(e).Type!, e);

    /// <summary>
    /// foreach over a List, Queue, HashSet, array, Dictionary (pairs, Keys or Values), or a copy made with ToList(),
    /// ToArray() or new List&lt;T&gt;(x). As in .NET, changing the collection while the loop runs (say, during an await in
    /// its body) throws InvalidOperationException at the next MoveNext; a copy is never checked.
    /// </summary>
    void ForEach(MethodCtx ctx, Path p, StatementSyntax node, ExpressionSyntax source, StatementSyntax body, List<Path> outs, List<Ending> done)
    {
        var src = source;
        while (src is ParenthesizedExpressionSyntax pe) src = pe.Expression;
        bool copy = false;
        if (src is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "ToList" or "ToArray" } tm, ArgumentList.Arguments.Count: 0 })
        {
            src = tm.Expression; copy = true;
        }
        else if (src is BaseObjectCreationExpressionSyntax { ArgumentList.Arguments.Count: 1 } oc && CollOf(oc) is not null)
        {
            src = oc.ArgumentList!.Arguments[0].Expression; copy = true;
        }
        string mode;
        ExpressionSyntax coll = src;
        if (src is MemberAccessExpressionSyntax { Name.Identifier.Text: "Keys" or "Values" } kv && CollOf(kv.Expression) is Coll.Dict or Coll.ConcurrentDict)
        {
            coll = kv.Expression;
            mode = kv.Name.Identifier.Text == "Keys" ? "keys" : "values";
        }
        else
        {
            var k = CollOf(src);
            bool array = Sem.GetTypeInfo(src).Type is IArrayTypeSymbol;
            if (k is null && !array && _real) { OutsideForEach(ctx, p, node, source, outs); return; }
            if (k is null && !array) throw new TranslationException("foreach is supported over a List, Queue, HashSet, Dictionary (or its Keys or Values) and arrays held in fields or locals", source);
            mode = array || k is Coll.List or Coll.Queue ? "seq" : k is Coll.Set ? "set" : "pairs";
            if (array) copy = true;
        }
        var type = TypeOfExpr(coll);
        if (type.Kind == TypeKind.Array && FieldVarOf(coll) is null) throw new TranslationException("foreach over an array local is not supported; use a field", source);
        var value = Expr(p, coll, ctx);
        string? live = copy ? null : CollVar(ctx, p, coll).Var;
        string? watch = CollOf(coll) is Coll.ConcurrentDict ? null : live;
        var snap = Hidden(ctx, p, node, "each", type, $"the items of `{coll}` when the foreach began");
        var posType = mode == "seq" ? TlaType.Int : new TlaType(TypeKind.Set, Elem: mode == "set" ? type.Elem : type.Key, Length: type.Length);
        var pos = Hidden(ctx, p, node, mode == "seq" ? "at" : "rest", posType, $"where the foreach over `{coll}` is");
        p.Env[snap] = value;
        p.Env[pos] = mode == "seq" ? "0" : mode == "set" ? value : $"DOMAIN {Tla.Paren(value)}";
        if (mode != "seq") Use("Pick");

        string? elemVar = null, keyVar = null;
        if (node is ForEachStatementSyntax fe)
        {
            var sym = Sem.GetDeclaredSymbol(fe)!;
            if (mode == "pairs")
            {
                keyVar = Hidden(ctx, p, node, "key", type.Key!, $"the key `{fe.Identifier.Text}.Key` of the foreach over `{coll}`");
                ctx.KvLocals[sym] = (keyVar, live ?? snap);
            }
            else elemVar = LocalName(ctx, p, sym, fe);
        }
        else if (node is ForEachVariableStatementSyntax { Variable: DeclarationExpressionSyntax { Designation: ParenthesizedVariableDesignationSyntax pd } } && mode == "pairs" && pd.Variables.Count == 2)
        {
            if (pd.Variables[0] is SingleVariableDesignationSyntax kd) keyVar = LocalName(ctx, p, Sem.GetDeclaredSymbol(kd)!, kd);
            else keyVar = Hidden(ctx, p, node, "key", type.Key!, $"the key of the foreach over `{coll}`");
            if (pd.Variables[1] is SingleVariableDesignationSyntax vd) elemVar = LocalName(ctx, p, Sem.GetDeclaredSymbol(vd)!, vd);
        }
        else throw new TranslationException("write foreach (var x in items), or foreach (var (key, value) in dictionary)", node);

        var text = $"foreach (... in {source})";
        p.AtStart = false;
        p.Push(new ForEachItem(node, snap, pos, watch, live, mode, elemVar, keyVar, body, type.Length, text));
        outs.Add(p);
    }

    void MoveNext(MethodCtx ctx, Path p, ForEachItem it, List<Path> outs, List<Ending> done)
    {
        if (it.Mode == "outside") { MoveNextOutside(ctx, p, it, outs, done); return; }
        p.Loops.TryGetValue(it.Node, out var count);
        p.Loops[it.Node] = ++count;
        p.Touched = false;
        var s = Read(ctx, p, it.Snap);
        if (it.Watch is not null)
        {
            var w = Read(ctx, p, it.Watch);
            if (_globals.Contains(it.Watch)) p.Touched = true;
            if (w != s)
            {
                // As measured on .NET 10: any change to a List or Queue throws; a HashSet or Dictionary throws only
                // when an item or key is added (removing one, or overwriting a value, does not).
                var changed = it.Mode switch
                {
                    "seq" => $"{Tla.Paren(w)} # {Tla.Paren(s)}",
                    "set" => $"~({Tla.Paren(w)} \\subseteq {Tla.Paren(s)})",
                    _ => $"~(DOMAIN {Tla.Paren(w)} \\subseteq DOMAIN {Tla.Paren(s)})",
                };
                var bad = p.Clone();
                AddCond(bad, changed);
                bad.AtStart = false;
                var ex = ExceptionType("System.InvalidOperationException");
                Throw(bad, ex, it.Node, $"InvalidOperationException from `{it.Text}` at {_spec.SourceFile}:{Line(it.Node)} (the collection changed during the loop) was not caught");
                outs.Add(bad);
                AddCond(p, Negate(changed));
            }
        }
        bool touched = p.Touched;
        p.AtStart = false;
        var pos = Read(ctx, p, it.Pos);
        // A set or dictionary enumerator skips items removed since the loop began and sees overwritten values.
        var now = it.Live is not null && it.Mode != "seq" ? Read(ctx, p, it.Live) : s;
        var left = it.Mode == "seq" || it.Live is null ? pos
            : it.Mode == "set" ? $"{Tla.Paren(pos)} \\cap {Tla.Paren(now)}" : $"{Tla.Paren(pos)} \\cap DOMAIN {Tla.Paren(now)}";
        var more = it.Mode == "seq" ? $"{pos} < Len({s})" : $"{Tla.Paren(left)} # {{}}";
        if (it.Mode == "seq") _usesSequences = true;
        // A collection never holds more than its limit, so the loop takes at most that many items.
        if (count <= it.Max)
        {
            var m = p.Clone();
            AddCond(m, more);
            switch (it.Mode)
            {
                case "seq":
                    m.Env[it.ElemVar!] = $"{Tla.Paren(s)}[{PlusOne(pos)}]";
                    m.Env[it.Pos] = int.TryParse(pos, out var at) ? (at + 1).ToString() : $"{pos} + 1";
                    break;
                default:
                {
                    var pick = $"Pick({left})";
                    if (it.Mode is "set" or "keys") m.Env[it.ElemVar!] = pick;
                    else if (it.Mode == "values") m.Env[it.ElemVar!] = $"{Tla.Paren(now)}[{pick}]";
                    else
                    {
                        m.Env[it.KeyVar!] = pick;
                        if (it.ElemVar is not null) m.Env[it.ElemVar] = $"{Tla.Paren(now)}[{pick}]";
                    }
                    m.Env[it.Pos] = $"{Tla.Paren(pos)} \\ {{{pick}}}";
                    break;
                }
            }
            m.Push(new Item[] { new StmtItem(it.Body), it });
            Branch(ctx, m, it.Node, "then", touched, outs, done);
            AddCond(p, Negate(more));
        }
        p.Env[it.Snap] = TypeOfVar(ctx, it.Snap).Default;
        p.Env[it.Pos] = it.Mode == "seq" ? "0" : "{}";
        Branch(ctx, p, it.Node, "else", touched, outs, done);
    }

    TlaType TypeOfVar(MethodCtx ctx, string name) =>
        ctx.StoredVars.FirstOrDefault(v => v.Name == name)?.Type ?? _spec.Vars.FirstOrDefault(v => v.Name == name)?.Type ?? TlaType.Int;

    static string OutOfRange(string i, string list, bool insert) =>
        $"{Tla.Paren(i)} < 0 \\/ {Tla.Paren(i)} {(insert ? ">" : ">=")} Len({list})";

    static string Short(SyntaxNode n)
    {
        var s = n.ToString().Split('\n')[0].Trim().Replace(".ConfigureAwait(false)", "").Replace("this.", "");
        return s.Length > 48 ? s[..45] + "..." : s;
    }
}

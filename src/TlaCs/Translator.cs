using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TlaCs.Tool;

/// <summary>
/// Turns a [TlaModel] class into a <see cref="SpecModel"/>. Each public method becomes one or more actions:
/// async methods are cut at every await, and each segment is executed symbolically so that every path through it
/// becomes one disjunct with its conditions and the new value of each variable it changes.
/// </summary>
public sealed partial class Translator
{
    readonly ModelLoader.Loaded _l;
    readonly INamedTypeSymbol _type;
    readonly bool _storeAll;
    readonly HashSet<string> _storedSet;
    SemanticModel Sem => _l.Semantic;

    readonly SpecModel _spec;
    /// <summary>Locals whose value was read from a previous segment (pass 1 fills it; pass 2 stores only these).</summary>
    public HashSet<string> ReadFromStorage { get; } = new();

    readonly Dictionary<ISymbol, StateVar> _fieldVars = new(SymbolEqualityComparer.Default);
    readonly HashSet<string> _globals = new();
    bool _usesFailure;
    readonly bool _real;
    /// <summary>The maximum count of a SemaphoreSlim created with one; releasing past it throws SemaphoreFullException.</summary>
    readonly Dictionary<string, int> _semMax = new();
    bool _blocking;
    bool _usesSequences;
    readonly Dictionary<string, ITypeSymbol> _exceptionTypes = new();
    const string FailVar = "failedAt";
    const int MaxUnroll = 16;
    const int MaxRealLoop = 2;

    Translator(ModelLoader.Loaded l, bool storeAll, HashSet<string> storedSet)
    {
        _l = l;
        _type = l.Semantic.GetDeclaredSymbol(l.ModelClass)!;
        _storeAll = storeAll;
        _storedSet = storedSet;
        _real = l.Real;
        int callers = l.Callers; bool shared = l.Threads, symmetric = false;
        if (!_real)
        {
            var attr = _type.GetAttributes().First(a => a.AttributeClass?.Name == "TlaModelAttribute");
            callers = 2;
            foreach (var (k, v) in attr.NamedArguments)
            {
                if (k == "Callers") callers = (int)v.Value!;
                if (k == "Interleave") shared = (int)v.Value! == 1;
                if (k == "SymmetricCallers") symmetric = (bool)v.Value!;
            }
        }
        if (callers < 1 || callers > 8) throw new TranslationException("Callers must be between 1 and 8", l.ModelClass.Identifier.GetLocation());
        _spec = new SpecModel
        {
            ModuleName = l.ModelClass.Identifier.Text,
            SourceFile = System.IO.Path.GetFileName(l.File),
            Callers = callers,
            SharedAccess = shared,
            SymmetricCallers = symmetric,
        };
    }

    public static SpecModel Translate(ModelLoader.Loaded l)
    {
        // Pass 1 stores every local of a multi-step method and records which ones are really read in a later step;
        // pass 2 stores only those, which keeps the TLA+ readable and the state space small.
        var pass1 = new Translator(l, storeAll: true, storedSet: new());
        pass1.Build();
        var pass2 = new Translator(l, storeAll: false, storedSet: pass1.ReadFromStorage);
        return pass2.Build();
    }


    SpecModel Build()
    {
        CollectFields();
        CollectExceptionTypes();
        var methods = _l.ModelClass.Members.OfType<MethodDeclarationSyntax>().ToList();
        var actionMethods = methods.Where(IsAction).ToList();
        bool anyPerCaller = actionMethods.Any(m => IsPerCaller(Sym(m)));

        var methodResults = new List<(MethodCtx Ctx, List<SegmentResult> Segs)>();
        foreach (var m in actionMethods)
        {
            // Overloads of one name get their own actions: Send, Send_2, ...
            int overload = actionMethods.TakeWhile(x => x != m).Count(x => x.Identifier.Text == m.Identifier.Text) + 1;
            var ctx = new MethodCtx(Sym(m), m, IsPerCaller(Sym(m)), overload);
            if (!_real) { methodResults.Add((ctx, TranslateMethod(ctx))); continue; }
            // A real class: a method that cannot be read is skipped and listed, and the rest are still checked.
            try { methodResults.Add((ctx, TranslateMethod(ctx))); }
            catch (TranslationException e) { Skip(m, e.Message, e.Location); }
            catch (Exception e) when (e is InvalidOperationException or NullReferenceException or InvalidCastException or KeyNotFoundException or ArgumentException)
            { Skip(m, "tla-cs could not read it (" + e.GetType().Name + ")", m.Identifier.GetLocation()); }
        }
        if (_real) FinishReal(methodResults.Count, actionMethods.Count);
        anyPerCaller = methodResults.Any(r => r.Ctx.PerCaller);

        foreach (var (ctx, _) in methodResults) _spec.Vars.AddRange(ctx.StoredVars);
        if (_real)
            foreach (var sv in methodResults.SelectMany(r => r.Ctx.StoredVars).Where(v => v.Type.Kind == TypeKind.Int))
            {
                // Same small range for an int local kept across an await, such as a loop counter.
                _spec.Constraints.Add(sv.PerCaller ? $"\\A c \\in Callers : {sv.Name}[c] \\in {RealIntMin}..{RealIntMax}" : $"{sv.Name} \\in {RealIntMin}..{RealIntMax}");
                Note("bounds", $"int locals kept across an await are explored while they stay between {RealIntMin} and {RealIntMax}");
            }
        if (_usesFailure)
        {
            _spec.Vars.Add(new StateVar { Name = FailVar, CsName = "failure", Type = TlaType.Str, Kind = VarKind.Failure, Init = Tla.Str("none"), Comment = "where a Debug.Assert or throw fired, or \"none\"" });
            _spec.Invariants.Insert(0, new NamedExpr("NoFailures", $"{FailVar} = {Tla.Str("none")}", "no Debug.Assert fails and nothing is thrown", 0));
        }
        if (anyPerCaller && _blocking)
            _spec.Invariants.Insert(_usesFailure ? 1 : 0, new NamedExpr("NoStuckCallers", "(\\E c \\in Callers : pc[c] # \"idle\") => ENABLED Next", "a caller in the middle of a call can always continue", 0));
        if (anyPerCaller)
            _spec.Vars.Add(new StateVar { Name = "pc", CsName = "pc", Type = TlaType.Str, Kind = VarKind.Pc, PerCaller = true, Init = "[c \\in Callers |-> \"idle\"]", Comment = "where each caller is: \"idle\" or the step it waits at" });

        foreach (var (ctx, segs) in methodResults)
            foreach (var seg in segs)
                _spec.Actions.Add(BuildAction(ctx, seg));
        if (_real) SplitWide();

        CollectInvariants(methods);
        // TLC's symmetry reduction can miss a broken liveness property, so the two are never combined.
        if (_spec.SymmetricCallers && _spec.Properties.Count > 0)
            throw new TranslationException("SymmetricCallers cannot be used with [Eventually] or [LeadsTo]: with symmetry TLC can miss a broken liveness property. Remove SymmetricCallers = true, or check the liveness properties in a second model without it", _l.ModelClass.Identifier.GetLocation());
        // SemaphoreSlim(initial, max): a Release past max throws SemaphoreFullException, which is always a bug, so it is a check.
        foreach (var (sem, max) in _semMax)
        {
            var cs = _spec.Vars.First(v => v.Name == sem).CsName;
            if (_spec.Invariants.Any(i => i.Expr == $"{sem} <= {max}")) continue;
            _spec.Invariants.Add(new NamedExpr($"{sem}_WithinMax", $"{sem} <= {max}", $"SemaphoreFullException: {cs}.Release() went past the maximum count of {max}", 0));
        }
        _spec.UsesSequences = _usesSequences;
        _spec.UsesFiniteSets = _usesFiniteSets;
        return _spec;
    }

    IMethodSymbol Sym(MethodDeclarationSyntax m) => Sem.GetDeclaredSymbol(m)!;

    /// <summary>Every exception type the model can throw, so a WhenAll join can pass any of them on.</summary>
    void CollectExceptionTypes()
    {
        foreach (var n in _l.ModelClass.DescendantNodes())
        {
            ExpressionSyntax? thrown = n switch { ThrowStatementSyntax ts => ts.Expression, ThrowExpressionSyntax te => te.Expression, _ => null };
            if (thrown is not null && Sem.GetTypeInfo(thrown).Type is { } tt) RegisterException(tt, thrown);
        }
        foreach (var m in _l.ModelClass.Members.OfType<MethodDeclarationSyntax>())
            foreach (var t in ThrowsTypes(Sym(m))) RegisterException(t, m);
        foreach (var w in _l.ModelClass.DescendantNodes().OfType<InvocationExpressionSyntax>())
            if (w.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "WaitAsync" or "Delay" } && w.ArgumentList.Arguments.Any(a => Sem.GetTypeInfo(a.Expression).Type?.Name == "CancellationToken"))
            {
                RegisterException(ExceptionType("System.OperationCanceledException"), w);
                RegisterException(ExceptionType("System.Threading.Tasks.TaskCanceledException"), w);
            }
        // Collection operations can throw these; a WhenAll join must be able to pass them on.
        if (_l.ModelClass.DescendantNodes().OfType<VariableDeclarationSyntax>().Any(d => CollOf(Sem.GetTypeInfo(d.Type).Type) is not null))
            foreach (var n in new[] { "System.Collections.Generic.KeyNotFoundException", "System.ArgumentException", "System.ArgumentOutOfRangeException", "System.InvalidOperationException" })
                RegisterException(ExceptionType(n), _l.ModelClass);
    }

    void RegisterException(ITypeSymbol t, SyntaxNode where)
    {
        if (_exceptionTypes.TryGetValue(t.Name, out var existing) && !SymbolEqualityComparer.Default.Equals(existing, t))
            throw new TranslationException($"two exception types are both named {t.Name}; rename one", where);
        _exceptionTypes[t.Name] = t;
    }

    static List<ITypeSymbol> ThrowsTypes(IMethodSymbol m)
    {
        var a = Attr(m, "ThrowsAttribute");
        if (a is null) return new();
        var vals = a.ConstructorArguments.Length == 1 && a.ConstructorArguments[0].Kind == TypedConstantKind.Array ? a.ConstructorArguments[0].Values : a.ConstructorArguments;
        return vals.Select(v => v.Value).OfType<ITypeSymbol>().ToList();
    }

    static bool IsException(ITypeSymbol t)
    {
        for (var b = t; b is not null; b = b.BaseType) if (b.ToDisplayString() == "System.Exception") return true;
        return false;
    }

    static bool DerivesFrom(ITypeSymbol t, ITypeSymbol baseType)
    {
        for (var b = t; b is not null; b = b.BaseType) if (SymbolEqualityComparer.Default.Equals(b, baseType)) return true;
        return false;
    }

    static string DefaultOf(StateVar v) => v.Kind == VarKind.BranchPc ? "\"idle\"" : v.Type.Default;

    bool IsAction(MethodDeclarationSyntax m)
    {
        var s = Sym(m);
        if (_real) return IsRealEntry(m, s);
        return s.DeclaredAccessibility == Accessibility.Public && !s.IsStatic && !HasAttr(s, "StubAttribute") && !IsPropertyMethod(s);
    }

    bool IsPropertyMethod(IMethodSymbol s) => new[] { "InvariantAttribute", "AlwaysAttribute", "EventuallyAttribute", "LeadsToAttribute" }.Any(a => HasAttr(s, a));

    bool IsPerCaller(IMethodSymbol s) => s.IsAsync || _spec.SharedAccess;

    static bool HasAttr(ISymbol s, string name) => s.GetAttributes().Any(a => a.AttributeClass?.Name == name);
    static AttributeData? Attr(ISymbol s, string name) => s.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == name);

    int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;


    void CollectFields()
    {
        foreach (var fd in _l.ModelClass.Members.OfType<FieldDeclarationSyntax>())
            foreach (var v in fd.Declaration.Variables)
                if (Sem.GetDeclaredSymbol(v) is IFieldSymbol cf && Attr(cf, "MaxCountAttribute") is { } mca)
                    _localMaxCount = Math.Max(_localMaxCount, (int)mca.ConstructorArguments[0].Value!);
        foreach (var fd in _l.ModelClass.Members.OfType<FieldDeclarationSyntax>())
        {
            foreach (var v in fd.Declaration.Variables)
            {
                var f = (IFieldSymbol)Sem.GetDeclaredSymbol(v)!;
                if (f.IsConst) continue;
                if (_real && RealField(f, v)) continue;
                if (!_real) { CollectField(f, v); continue; }
                // A real class: a field tla-cs cannot set up is outside the class rather than an error.
                try { CollectField(f, v); }
                catch (TranslationException e) { OutsideField(f, e.Message); }
            }
        }
    }

    void CollectField(IFieldSymbol f, VariableDeclaratorSyntax v)
    {
        {
            {
                var name = Tla.Ident(f.Name);
                var t = f.Type;
                var initExpr = v.Initializer?.Value ?? CtorInit(f);
                using var args = CtorScope(initExpr);
                if (t.Name == "SemaphoreSlim")
                {
                    int initial = 1;
                    if (initExpr is BaseObjectCreationExpressionSyntax oc && oc.ArgumentList?.Arguments.Count > 0)
                    {
                        initial = ConstInt(oc.ArgumentList.Arguments[0].Expression);
                        if (oc.ArgumentList.Arguments.Count > 1) _semMax[name] = ConstInt(oc.ArgumentList.Arguments[1].Expression);
                    }
                    else if (initExpr is null) throw new TranslationException("a SemaphoreSlim field needs an initializer such as new SemaphoreSlim(1)", v);
                    AddField(f, new StateVar { Name = name, CsName = f.Name, Type = TlaType.Int, Kind = VarKind.Semaphore, Init = initial.ToString(), Comment = "SemaphoreSlim " + f.Name + ": free slots" });
                    if (_real && !_semMax.ContainsKey(name))
                    {
                        _spec.Constraints.Add($"{name} <= {RealIntMax}");
                        Note("bounds", $"a semaphore with no maximum is explored while it has at most {RealIntMax} free slots");
                    }
                    return;
                }
                if (t is INamedTypeSymbol { Name: "Channel", TypeArguments.Length: 1 } ch && ch.ContainingNamespace.ToDisplayString() == "System.Threading.Channels")
                {
                    var elem = TypeOf(ch.TypeArguments[0], v);
                    if (elem.Kind is TypeKind.Array) throw new TranslationException("a channel of arrays is not supported", v);
                    if (initExpr is not InvocationExpressionSyntax ci || Sem.GetSymbolInfo(ci).Symbol is not IMethodSymbol cm)
                        throw new TranslationException("a channel field needs an initializer such as Channel.CreateBounded<int>(2)", v);
                    if (cm.Name == "CreateUnbounded") throw new TranslationException("use Channel.CreateBounded<T>(capacity): an unbounded channel gives the checker an endless state space", v);
                    if (cm.Name != "CreateBounded" || ci.ArgumentList.Arguments.Count != 1 || Sem.GetConstantValue(ci.ArgumentList.Arguments[0].Expression).Value is not int cap)
                        throw new TranslationException("create the channel with Channel.CreateBounded<T>(capacity) and a constant capacity; BoundedChannelOptions are not supported yet", v);
                    _usesSequences = true;
                    AddField(f, new StateVar { Name = name, CsName = f.Name, Type = new TlaType(TypeKind.Seq, Elem: elem, Length: cap), Kind = VarKind.Channel, Init = "<<>>", Comment = $"Channel {f.Name}: the queued items, at most {cap}" });
                    return;
                }
                if (t.SpecialType == SpecialType.System_Object || _real && t.Name == "Lock")
                {
                    // A lock object. Under AtAwait a lock body runs inside one step anyway, so it needs no variable.
                    if (_spec.SharedAccess)
                        AddField(f, new StateVar { Name = name, CsName = f.Name, Type = TlaType.Int, Kind = VarKind.Lock, Init = "0", Comment = "lock (" + f.Name + "): the caller holding it, or 0" });
                    return;
                }
                if (t is INamedTypeSymbol cnt && CollOf(t) is { } coll)
                {
                    var max = Attr(f, "MaxCountAttribute") is { } mc ? (int)mc.ConstructorArguments[0].Value! : DefaultMaxCount;
                    if (max < 1) throw new TranslationException("[MaxCount] must be at least 1", v);
                    var ct = CollectionType(cnt, coll, v, max);
                    if (initExpr is null) throw new TranslationException($"give {f.Name} an initializer such as = new()", v);
                    var cinit = CollectionValue(new Path(isStart: true), initExpr, MethodCtx.Constant)
                        ?? throw new TranslationException("initialize a collection field with new(), [] or an initializer list", initExpr);
                    AddField(f, new StateVar { Name = name, CsName = f.Name, Type = ct, Kind = VarKind.Field, Init = cinit, Comment = $"{t.ToDisplayString()} {f.Name}, at most {max} items" });
                    return;
                }
                var tt = TypeOf(t, v);
                string init;
                if (initExpr is null) init = tt.Default;
                else init = FieldInit(initExpr, tt);
                if (tt.Kind == TypeKind.Array && initExpr is not null) tt = tt with { Length = ArrayLength(initExpr) };
                if (tt.Kind == TypeKind.Array && initExpr is null) throw new TranslationException("an array field needs an initializer with a fixed length, such as new int[3]", v);
                if (tt.Kind == TypeKind.Array && init == "") init = tt.Default;
                if (Attr(f, "RangeAttribute") is { } ra)
                    _spec.Constraints.Add($"{name} \\in {ra.ConstructorArguments[0].Value}..{ra.ConstructorArguments[1].Value}");
                else if (_real && tt.Kind == TypeKind.Int)
                {
                    // A real class: a counter that only grows would make the search endless, so ints are explored in a
                    // small range, and the report says so.
                    _spec.Constraints.Add($"{name} \\in {RealIntMin}..{RealIntMax}");
                    Note("bounds", $"int fields are explored while they stay between {RealIntMin} and {RealIntMax}");
                }
                AddField(f, new StateVar { Name = name, CsName = f.Name, Type = tt, Kind = VarKind.Field, Init = init, Comment = $"{t.ToDisplayString()} {f.Name}" });
            }
        }
    }

    void AddField(IFieldSymbol f, StateVar sv)
    {
        _fieldVars[f] = sv;
        _globals.Add(sv.Name);
        _spec.Vars.Add(sv);
    }

    TlaType TypeOf(ITypeSymbol t, SyntaxNode where)
    {
        switch (t.SpecialType)
        {
            case SpecialType.System_Int32: case SpecialType.System_Int64: case SpecialType.System_Int16:
            case SpecialType.System_Byte: case SpecialType.System_UInt32: case SpecialType.System_SByte: case SpecialType.System_UInt16:
                return TlaType.Int;
            case SpecialType.System_Boolean: return TlaType.Bool;
            case SpecialType.System_String: return TlaType.Str;
        }
        if (IsTaskType(t)) return TlaType.Int;
        if (t is INamedTypeSymbol nt && CollOf(t) is { } coll) return CollectionType(nt, coll, where, _localMaxCount);
        if (t.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum)
        {
            var members = t.GetMembers().OfType<IFieldSymbol>().Where(m => m.HasConstantValue).Select(m => m.Name).ToList();
            if (members.Count == 0) throw new TranslationException($"enum {t.Name} has no members", where);
            return new TlaType(TypeKind.Enum, t.Name, members);
        }
        if (t is IArrayTypeSymbol at && at.Rank == 1)
        {
            var elem = TypeOf(at.ElementType, where);
            if (elem.Kind == TypeKind.Array) throw new TranslationException("nested arrays are not supported yet", where);
            return new TlaType(TypeKind.Array, Elem: elem);
        }
        if (_real) return LabelType(t);
        throw new TranslationException($"type {t.ToDisplayString()} is not supported in a model; use int, bool, string, an enum, a fixed-size array, or a List, Queue, HashSet or Dictionary of those", where);
    }

    int ConstInt(ExpressionSyntax e)
    {
        var c = Sem.GetConstantValue(e);
        if (c.HasValue && c.Value is int i) return i;
        // A real class: a constructor argument stands for the fixed value the report names.
        if (_real && Sem.GetSymbolInfo(e).Symbol is IParameterSymbol ps && MethodCtx.Constant.Substitutions.Any(d => d.ContainsKey(ps))
            && int.TryParse(MethodCtx.Constant.Substitutions.First(d => d.ContainsKey(ps))[ps], out var sub))
            return sub;
        throw new TranslationException("expected a constant int", e);
    }

    string FieldInit(ExpressionSyntax e, TlaType t)
    {
        if (t.Kind == TypeKind.Array)
        {
            var items = ArrayItems(e);
            if (items is null) return ""; // new T[n]: default elements
            return "<<" + string.Join(", ", items.Select(x => ConstExpr(x))) + ">>";
        }
        return ConstExpr(e);
    }

    string ConstExpr(ExpressionSyntax e)
    {
        var p = new Path(isStart: true);
        var ctx = MethodCtx.Constant;
        return Expr(p, e, ctx);
    }

    IReadOnlyList<ExpressionSyntax>? ArrayItems(ExpressionSyntax e) => e switch
    {
        ArrayCreationExpressionSyntax ac when ac.Initializer is not null => ac.Initializer.Expressions,
        ImplicitArrayCreationExpressionSyntax ia => ia.Initializer.Expressions,
        CollectionExpressionSyntax ce => ce.Elements.Select(el => el is ExpressionElementSyntax ee ? ee.Expression : throw new TranslationException("spread elements are not supported", el)).ToList(),
        InitializerExpressionSyntax ie => ie.Expressions,
        _ => null,
    };

    int ArrayLength(ExpressionSyntax e)
    {
        var items = ArrayItems(e);
        if (items is not null) return items.Count;
        if (e is ArrayCreationExpressionSyntax ac && ac.Type.RankSpecifiers.Count == 1 && ac.Type.RankSpecifiers[0].Sizes.Count == 1)
            return ConstInt(ac.Type.RankSpecifiers[0].Sizes[0]);
        throw new TranslationException("an array field needs a fixed length, such as new int[3]", e);
    }


    void CollectInvariants(List<MethodDeclarationSyntax> methods)
    {
        foreach (var m in methods)
        {
            var s = Sym(m);
            bool inv = HasAttr(s, "InvariantAttribute") || HasAttr(s, "AlwaysAttribute");
            bool ev = HasAttr(s, "EventuallyAttribute");
            var lt = Attr(s, "LeadsToAttribute");
            if (!inv && !ev && lt is null) continue;
            if (s.ReturnType.SpecialType != SpecialType.System_Boolean || s.Parameters.Length > 0)
                throw new TranslationException($"{s.Name} must be a bool method with no parameters", m.Identifier.GetLocation());
            var expr = PureBody(m);
            var name = Tla.Ident(s.Name);
            if (inv) _spec.Invariants.Add(new NamedExpr(name, expr, s.Name, Line(m)));
            if (ev) _spec.Properties.Add(new NamedExpr(name, $"<>({expr})", s.Name, Line(m)));
            if (lt is not null)
            {
                var targetName = (string)lt.ConstructorArguments[0].Value!;
                var target = methods.FirstOrDefault(x => x.Identifier.Text == targetName)
                    ?? throw new TranslationException($"[LeadsTo] names {targetName}, which is not a method of the model", m.Identifier.GetLocation());
                var texpr = PureBody(target);
                _spec.Properties.Add(new NamedExpr(name, $"({expr}) ~> ({texpr})", $"{s.Name} leads to {targetName}", Line(m)));
            }
        }
    }

    string PureBody(MethodDeclarationSyntax m)
    {
        var body = SingleExpression(m) ?? throw new TranslationException($"{m.Identifier.Text} must be an expression-bodied method or a single return statement", m.Identifier.GetLocation());
        return Expr(new Path(isStart: true), body, MethodCtx.Constant);
    }

    static ExpressionSyntax? SingleExpression(MethodDeclarationSyntax m)
    {
        if (m.ExpressionBody is not null) return m.ExpressionBody.Expression;
        if (m.Body is { Statements.Count: 1 } b && b.Statements[0] is ReturnStatementSyntax { Expression: not null } r) return r.Expression;
        return null;
    }


    sealed class MethodCtx
    {
        public static readonly MethodCtx Constant = new();
        public IMethodSymbol? Sym { get; }
        public MethodDeclarationSyntax? Decl { get; }
        public string Name { get; } = "";
        public bool PerCaller { get; }
        public Dictionary<string, string> LocalNames { get; } = new();
        public Dictionary<string, ScopeInfo> Scopes { get; } = new() { [""] = new ScopeInfo("", "", null, null, 0) };
        public Dictionary<string, string> ScopeIds { get; } = new();
        public List<StateVar> StoredVars { get; } = new();
        public HashSet<string> StoredNames { get; } = new();
        public Dictionary<(SyntaxNode, string), LabelRec> Labels { get; } = new();
        public Queue<LabelRec> Pending { get; } = new();
        public Dictionary<string, int> Counters { get; } = new();
        /// <summary>Inlined helper parameters: symbol to the argument's expression.</summary>
        public Stack<Dictionary<ISymbol, string>> Substitutions { get; } = new();
        public Dictionary<SyntaxNode, string> Temps { get; } = new();
        public Dictionary<string, string> Writes { get; } = new();
        /// <summary>WhenAll branch variable to the label where the caller waits for all branches.</summary>
        public Dictionary<string, string> BranchJoins { get; } = new();
        /// <summary>foreach (var kv in dict): the loop variable to its key variable and the dictionary as it was when the loop began.</summary>
        public Dictionary<ISymbol, (string Key, string Snap)> KvLocals { get; } = new(SymbolEqualityComparer.Default);
        /// <summary>Scopes of Task.WhenAny tasks, which keep running after the call that started them ends.</summary>
        public HashSet<string> AnyScopes { get; } = new();
        /// <summary>Per-caller variables that a call's end leaves alone, because a task started by Task.WhenAny may still use them.</summary>
        public HashSet<string> NoReset { get; } = new();
        /// <summary>A Task.WhenAny task's position variable to the variable that records which task finished first, and its number.</summary>
        public Dictionary<string, (string Won, int Index)> AnyWon { get; } = new();
        /// <summary>A task local passed to Task.WhenAny to its task's position variable.</summary>
        public Dictionary<string, string> TaskBranch { get; } = new();
        /// <summary>The local that holds Task.WhenAny's result to the position variables of its tasks, in order.</summary>
        public Dictionary<string, List<string>> Winners { get; } = new();
        /// <summary>Made-up values for code outside a real class, as parameters of the segment being translated.</summary>
        public List<ActionParam> Fresh { get; } = new();
        public Dictionary<string, string> FreshKeys { get; } = new();
        public Dictionary<string, string> Invented { get; } = new();
        /// <summary>Locals of a real class that hold something outside it, such as a task or an object from a service.</summary>
        public HashSet<ISymbol> OutsideLocals { get; } = new(SymbolEqualityComparer.Default);

        MethodCtx() { }
        public MethodCtx(IMethodSymbol sym, MethodDeclarationSyntax decl, bool perCaller, int overload = 1)
        {
            Sym = sym; Decl = decl; Name = Tla.Ident(sym.Name) + (overload > 1 ? $"_{overload}" : ""); PerCaller = perCaller;
        }
        public int Next(string tag) { Counters.TryGetValue(tag, out var n); Counters[tag] = ++n; return n; }
    }

    /// <summary>An inlined call (or a Task.WhenAll branch) running inside the caller's steps.</summary>
    sealed record ScopeInfo(string Id, string Label, IMethodSymbol? Callee, string? ResultVar, int Branch)
    {
        public string? Parent { get; init; }
    }

    sealed class LabelRec
    {
        public required string Name { get; init; }
        public required ImmutableStack<Frame> Frames { get; init; }
        public required int Line { get; init; }
        public required string Text { get; init; }
        public required string Tag { get; init; }
        public SyntaxNode? Node { get; init; }
        public string? ResultVar { get; init; }
        public ActionParam? ResultParam { get; init; }
        /// <summary>For a label inside a Task.WhenAll branch: the branch's position variable and the join label.</summary>
        public string? BranchVar { get; init; }
        public string? JoinLabel { get; init; }
        /// <summary>For an await on a stub marked [Throws]: the exceptions it can throw.</summary>
        public List<ITypeSymbol> ThrowTypes { get; init; } = new();
        /// <summary>For a join label: the branch position variables, in argument order.</summary>
        public List<string> JoinBranches { get; init; } = new();
        public string Where { get; init; } = "";
        /// <summary>An await on something outside a real class: its result is made up.</summary>
        public bool Invented { get; init; }
    }

    sealed record SegmentResult(string ActionName, ActionKind Kind, string? PcGuard, bool IsStart, List<ActionParam> Params, List<Ending> Endings, int Line, string Description)
    {
        /// <summary>The variable that holds this segment's position: pc, or a WhenAll branch's variable.</summary>
        public string PcVar { get; init; } = "pc";
        public List<string> ExtraGuards { get; init; } = new();
        /// <summary>Parameters whose values tla-cs made up for code it cannot see, with the C# they stand for.</summary>
        public Dictionary<string, string> Invented { get; init; } = new();
    }

    List<SegmentResult> TranslateMethod(MethodCtx ctx)
    {
        var m = ctx.Decl!;
        var s = ctx.Sym!;
        var results = new List<SegmentResult>();
        if (m.Body is null && m.ExpressionBody is null) throw new TranslationException($"{s.Name} has no body", m.Identifier.GetLocation());
        IReadOnlyList<Item> bodyItems = m.Body is not null
            ? m.Body.Statements.Select(x => (Item)new StmtItem(x)).ToList()
            : new List<Item> { new ExprItem(m.ExpressionBody!.Expression) };

        var start = new Path(isStart: true);
        var prms = new List<ActionParam>();
        if (ctx.PerCaller) prms.Add(new ActionParam("c", "Callers"));
        foreach (var p in s.Parameters)
        {
            if (p.Type.Name == "CancellationToken") continue;
            var dom = ParamDomain(p, m);
            var pname = Tla.Ident(p.Name);
            prms.Add(new ActionParam(pname, dom));
            var local = LocalNameIn(ctx, "", p, m);
            start.Env[local] = pname;
        }
        start.Frames = ImmutableStack<Frame>.Empty.Push(new Frame(bodyItems, 0));
        ctx.Fresh.Clear(); ctx.FreshKeys.Clear(); ctx.Invented.Clear();
        var endings = Run(ctx, start);
        prms.AddRange(ctx.Fresh);
        var startInvented = new Dictionary<string, string>(ctx.Invented);
        string startName = ctx.PerCaller ? $"{ctx.Name}_start" : ctx.Name;
        var paramText = string.Join(", ", s.Parameters.Where(p => p.Type.Name != "CancellationToken").Select(p => p.Name));
        results.Add(new SegmentResult(startName, ctx.PerCaller ? ActionKind.Start : ActionKind.Sync, ctx.PerCaller ? "idle" : null, true, prms, endings, Line(m), $"{s.Name}({paramText})") { Invented = startInvented });

        while (ctx.Pending.Count > 0)
        {
            var lab = ctx.Pending.Dequeue();
            var lp = new List<ActionParam> { new("c", "Callers") };
            ctx.Fresh.Clear(); ctx.FreshKeys.Clear(); ctx.Invented.Clear();
            var starts = new List<Path>();
            var p = new Path(isStart: false) { Frames = lab.Frames, Branch = lab.BranchVar };
            if (lab.ResultParam is not null)
            {
                lp.Add(lab.ResultParam);
                p.Env[lab.ResultVar!] = lab.ResultParam.Name;
            }
            if (lab.Tag == "join")
            {
                starts.AddRange(JoinPaths(ctx, lab, p));
            }
            else if (lab.Tag == "any")
            {
                // Task.WhenAny resumes once one of its tasks has finished; its result is that task's number.
                var won = Read(ctx, p, lab.JoinBranches[0]);
                AddCond(p, $"{won} # 0");
                if (lab.ResultVar is not null) p.Env[lab.ResultVar] = won;
                starts.Add(p);
            }
            else if (lab.ThrowTypes.Count > 0)
            {
                // A stub marked [Throws]: the await either completes or throws one of its exceptions.
                var thrown = new ActionParam("thrown", "{" + string.Join(", ", new[] { "none" }.Concat(lab.ThrowTypes.Select(t => t.Name)).Select(Tla.Str)) + "}");
                lp.Add(thrown);
                var ok = p.Clone(); AddCond(ok, "thrown = \"none\"");
                starts.Add(ok);
                foreach (var t in lab.ThrowTypes)
                {
                    var bad = p.Clone();
                    AddCond(bad, $"thrown = {Tla.Str(t.Name)}");
                    if (lab.ResultVar is not null) bad.Env.Remove(lab.ResultVar);
                    Throw(bad, t, lab.Node!, $"{t.Name} from `{lab.Text}` at {_spec.SourceFile}:{lab.Line} was not caught");
                    starts.Add(bad);
                }
            }
            else starts.Add(p);
            var ends = new List<Ending>();
            foreach (var sp in starts) ends.AddRange(Run(ctx, sp));
            lp.AddRange(ctx.Fresh);
            if (lab.ResultParam is not null && lab.Invented) ctx.Invented[lab.ResultParam.Name] = $"the result of `{lab.Text}`";
            var kind = lab.Tag is "await" or "join" or "any" ? ActionKind.Resume : ActionKind.Step;
            var actionName = lab.Tag == "await" ? lab.Name.Replace("_await", "_resume") : lab.Name;
            var who = lab.Where.Length > 0 ? lab.Where : s.Name;
            var desc = lab.Tag is "await" or "join" or "any" ? $"{who} resumes after `{lab.Text}`"
                : lab.Tag == "delay" ? $"`{lab.Text}` started by {s.Name} finishes"
                : $"{who} continues at {lab.Text}";
            results.Add(new SegmentResult(actionName, kind, lab.Name, false, lp, ends, lab.Line, desc)
            {
                PcVar = lab.BranchVar ?? "pc",
                ExtraGuards = lab.JoinLabel is not null ? new() { $"pc[c] = {Tla.Str(lab.JoinLabel)}" } : new(),
                Invented = new Dictionary<string, string>(ctx.Invented),
            });
        }
        foreach (var lab in ctx.Labels.Values.OrderBy(l => l.Name))
            _spec.Labels.Add(new LabelInfo { Name = lab.Name, Method = s.Name, Line = lab.Line, Text = lab.Text, Writes = ctx.Writes.GetValueOrDefault(lab.Name) is { } w ? _spec.Vars.First(v => v.Name == w).CsName : null });
        return results;
    }

    string ParamDomain(IParameterSymbol p, SyntaxNode where)
    {
        var dom = DomainFromAttrs(p, p.Type, where);
        if (dom is not null) return dom;
        if (_real) return DefaultDomain(p.Type, where, $"parameter {p.Name}");
        throw new TranslationException($"parameter {p.Name} needs [Values(...)] or [Range(min, max)] so the checker knows which values to try", p.Locations.FirstOrDefault());
    }

    /// <summary>The set of values from [Values] or [Range], or the whole type for bool and enums.</summary>
    string? DomainFromAttrs(ISymbol s, ITypeSymbol type, SyntaxNode where)
    {
        var va = Attr(s, "ValuesAttribute");
        if (va is not null)
        {
            var vals = va.ConstructorArguments.Length == 1 && va.ConstructorArguments[0].Kind == TypedConstantKind.Array
                ? va.ConstructorArguments[0].Values : va.ConstructorArguments;
            return "{" + string.Join(", ", vals.Select(v => ConstantToTla(v, type))) + "}";
        }
        var ra = Attr(s, "RangeAttribute");
        if (ra is not null) return $"{ra.ConstructorArguments[0].Value}..{ra.ConstructorArguments[1].Value}";
        if (type.SpecialType == SpecialType.System_Boolean) return "BOOLEAN";
        if (type.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum)
        {
            var t = TypeOf(type, where);
            return "{" + string.Join(", ", t.Members!.Select(Tla.Str)) + "}";
        }
        if (_real && TypeOf(type, where) is { Kind: TypeKind.Label } lt) return "{" + string.Join(", ", lt.Members!.Select(Tla.Str)) + "}";
        return null;
    }

    static string ConstantToTla(TypedConstant v, ITypeSymbol target)
    {
        if (v.Value is bool b) return b ? "TRUE" : "FALSE";
        if (v.Value is string str) return Tla.Str(str);
        if (v.Value is null) return TlaType.Null;
        if (target.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum || v.Type?.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum)
        {
            var enumType = target.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum ? target : v.Type!;
            var member = enumType.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, v.Value));
            if (member is not null) return Tla.Str(member.Name);
        }
        return Convert.ToString(v.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "0";
    }

    /// <summary>The TLA+ name for a local or parameter, registering it as a per-caller variable when it must survive a step.</summary>
    string LocalName(MethodCtx ctx, Path? p, ISymbol sym, SyntaxNode where) => LocalNameIn(ctx, p?.CurScope ?? "", sym, where);

    string LocalNameIn(MethodCtx ctx, string scope, ISymbol sym, SyntaxNode where)
    {
        var key = $"{sym.Name}#{sym.Locations.FirstOrDefault()?.SourceSpan.Start}@{scope}";
        if (ctx.LocalNames.TryGetValue(key, out var n)) return n;
        var label = ctx.Scopes.TryGetValue(scope, out var si) ? si.Label : "";
        n = Tla.Ident(ctx.Name + "_" + (label.Length > 0 ? label + "_" : "") + sym.Name);
        ctx.LocalNames[key] = n;
        if (ctx.PerCaller && (_storeAll || _storedSet.Contains(n)))
        {
            var t = sym switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => throw new InvalidOperationException() };
            var tt = TypeOf(t, where);
            if (tt.Kind == TypeKind.Array) throw new TranslationException("array locals are not supported; use a field", where);
            var owner = si?.Callee is { } callee ? $"{callee.Name} (called from {ctx.Sym!.Name})" : ctx.Sym!.Name;
            if (InAnyBranch(ctx, scope)) ctx.NoReset.Add(n);
            StoreVar(ctx, new StateVar { Name = n, CsName = sym.Name, Type = tt, Kind = VarKind.Local, PerCaller = true, Method = ctx.Sym!.Name, Init = $"[c \\in Callers |-> {tt.Default}]", Comment = $"local {sym.Name} of {owner}, per caller" });
        }
        return n;
    }

    string TempVar(MethodCtx ctx, TlaType t, string what, string scope = "")
    {
        var n = $"{ctx.Name}_tmp{ctx.Next("tmp")}";
        if (InAnyBranch(ctx, scope)) ctx.NoReset.Add(n);
        StoreVar(ctx, new StateVar { Name = n, CsName = what, Type = t, Kind = VarKind.Temp, PerCaller = true, Method = ctx.Sym!.Name, Init = $"[c \\in Callers |-> {t.Default}]", Comment = $"value read by {what} before its write, per caller" });
        return n;
    }

    static void StoreVar(MethodCtx ctx, StateVar v)
    {
        if (ctx.StoredNames.Add(v.Name)) ctx.StoredVars.Add(v);
    }


    abstract record Item(SyntaxNode Node);
    sealed record StmtItem(StatementSyntax Stmt) : Item(Stmt);
    sealed record ExprItem(ExpressionSyntax Expr) : Item(Expr);
    sealed record SynthItem(SyntaxNode Node, Action<Path> Run) : Item(Node);
    /// <summary>Takes a semaphore slot or a lock, waiting if none is free. A WaitAsync with a timeout can give up
    /// (Timeout names the bool that gets false, or is ""), and one with a token can be cancelled.</summary>
    sealed record AcquireItem(SyntaxNode Node, string Var, bool IsSemaphore, string Text, string? Timeout = null, bool Cancel = false) : Item(Node);
    sealed record ReleaseItem(SyntaxNode Node, string Var, bool IsSemaphore) : Item(Node);
    sealed record ForCheckItem(ForStatementSyntax For) : Item(For);
    /// <summary>The await of a return await, storing its value for the caller of an inlined method.</summary>
    sealed record AwaitIntoItem(AwaitExpressionSyntax Await, string? Target) : Item(Await);
    sealed record FinallyItem(BlockSyntax Block) : Item(Block);
    /// <summary>Marks where a try block ends; a throw inside it lands on the matching catch clause.</summary>
    sealed record CatchItem(TryStatementSyntax Try) : Item(Try);
    /// <summary>Marks the end of a catch body; `throw;` rethrows its type.</summary>
    sealed record EndCatchItem(SyntaxNode Node, ITypeSymbol Type) : Item(Node);
    /// <summary>An exception that nothing caught: ends the call (or the WhenAll branch) after pending finally blocks.</summary>
    sealed record ThrowEndItem(SyntaxNode Node, ITypeSymbol Type, string Message) : Item(Node);
    /// <summary>Blocks until the bounded channel has room, then writes the value held in Tmp.</summary>
    sealed record ChannelWriteItem(SyntaxNode Node, string Chan, string Tmp, string Text) : Item(Node);
    /// <summary>Blocks until the channel has an item, then takes it into Target (or drops it).</summary>
    sealed record ChannelReadItem(SyntaxNode Node, string Chan, string? Target, string Text) : Item(Node);
    /// <summary>Runs a call's body in its own scope; a return inside it ends here.</summary>
    sealed record ScopeEndItem(SyntaxNode Node, string Scope) : Item(Node);

    sealed record Frame(IReadOnlyList<Item> Items, int Index, string Scope = "");

    sealed class Path
    {
        public bool IsStart { get; }
        public List<string> Conds { get; private set; } = new();
        public Dictionary<string, string> Env { get; private set; } = new();
        public ImmutableStack<Frame> Frames { get; set; } = ImmutableStack<Frame>.Empty;
        public bool AtStart { get; set; } = true;
        public bool Touched { get; set; }
        public Dictionary<SyntaxNode, int> Loops { get; private set; } = new();
        /// <summary>Inside a Task.WhenAll branch: the branch's position variable.</summary>
        public string? Branch { get; set; }
        public Path(bool isStart) { IsStart = isStart; }
        public Path Clone() => new(IsStart)
        {
            Conds = new(Conds), Env = new(Env), Frames = Frames, AtStart = AtStart, Touched = Touched, Loops = new(Loops), Branch = Branch,
        };
        public string CurScope => Frames.IsEmpty ? "" : Frames.Peek().Scope;
        public void Push(params Item[] items) => Frames = Frames.Push(new Frame(items, 0, CurScope));
        public void Push(IReadOnlyList<Item> items) => Frames = Frames.Push(new Frame(items, 0, CurScope));
        public void PushScoped(IReadOnlyList<Item> items, string scope) => Frames = Frames.Push(new Frame(items, 0, scope));
    }

    sealed record Ending(Path Path, string NextPc, string? Thrown = null);

    static Item? NextItem(Path p)
    {
        while (!p.Frames.IsEmpty)
        {
            var f = p.Frames.Peek();
            if (f.Index < f.Items.Count)
            {
                p.Frames = p.Frames.Pop().Push(f with { Index = f.Index + 1 });
                return f.Items[f.Index];
            }
            p.Frames = p.Frames.Pop();
        }
        return null;
    }

    static bool HasMore(Path p) => p.Frames.Any(f => f.Index < f.Items.Count);

    /// <summary>A branch that only returns touches nothing more, so it needs no step of its own.</summary>
    static bool NextIsPlainReturn(Path p)
    {
        var top = p.Frames.FirstOrDefault(f => f.Index < f.Items.Count);
        if (top is null) return false;
        var item = top.Items[top.Index];
        var stmt = item is StmtItem { Stmt: BlockSyntax { Statements.Count: 1 } b } ? b.Statements[0] : (item as StmtItem)?.Stmt;
        if (stmt is not ReturnStatementSyntax { Expression: null }) return false;
        return !p.Frames.Any(f => f.Items.Skip(f.Index).Any(i => i is FinallyItem or ReleaseItem));
    }

    /// <summary>The C# the caller will run next, for labels and traces.</summary>
    (string Text, int Line)? NextText(ImmutableStack<Frame> frames)
    {
        foreach (var f in frames)
        {
            if (f.Index >= f.Items.Count) continue;
            SyntaxNode node = f.Items[f.Index] switch
            {
                StmtItem { Stmt: BlockSyntax b } when b.Statements.Count > 0 => b.Statements[0],
                FinallyItem fi => fi.Block,
                var it => it.Node,
            };
            if (f.Items[f.Index] is FinallyItem) return ("the finally block", Line(node));
            if (f.Items[f.Index] is ReleaseItem) return ("the end of the lock", Line(node));
            var first = node.ToString().Split('\n')[0].Trim();
            if (first.Length > 48) first = first[..45] + "...";
            return ($"`{first}`", Line(node));
        }
        return null;
    }

    List<Ending> Run(MethodCtx ctx, Path start)
    {
        var work = new Stack<Path>();
        var done = new List<Ending>();
        work.Push(start);
        int guard = 0;
        while (work.Count > 0)
        {
            if (++guard > 20000) throw new TranslationException($"{ctx.Sym!.Name} has too many paths through one step; split it with awaits or simplify it", ctx.Decl);
            var p = work.Pop();
            var item = NextItem(p);
            if (item is null) { done.Add(new Ending(p, "idle")); continue; }
            var outs = new List<Path>();
            Exec(ctx, p, item, outs, done);
            foreach (var o in outs.AsEnumerable().Reverse()) work.Push(o);
        }
        return done;
    }

    /// <summary>Ends the current step: the caller will next run the given continuation from a new label.</summary>
    void EndAt(MethodCtx ctx, Path p, SyntaxNode node, string tag, ImmutableStack<Frame> frames, string text, List<Ending> done,
        string? resultVar = null, ActionParam? resultParam = null, int line = 0, List<ITypeSymbol>? throwTypes = null, bool invented = false)
    {
        var lab = GetLabel(ctx, p, node, tag, tag, frames, text, line, resultVar, resultParam, throwTypes, invented: invented);
        done.Add(new Ending(p, lab.Name));
    }

    LabelRec GetLabel(MethodCtx ctx, Path p, SyntaxNode node, string tag, string key, ImmutableStack<Frame> frames, string text, int line = 0,
        string? resultVar = null, ActionParam? resultParam = null, List<ITypeSymbol>? throwTypes = null, List<string>? joinBranches = null, bool invented = false)
    {
        if (!ctx.PerCaller) throw new TranslationException($"{ctx.Sym!.Name} runs as one atomic step, so it cannot wait here; make it async", node);
        var scope = p.CurScope;
        if (!ctx.Labels.TryGetValue((node, key + "@" + scope), out var lab))
        {
            var si = ctx.Scopes.GetValueOrDefault(scope);
            lab = new LabelRec
            {
                Name = $"{ctx.Name}_{tag}{ctx.Next(tag)}",
                Frames = frames, Line = line > 0 ? line : Line(node), Text = text, Tag = tag, Node = node,
                ResultVar = resultVar, ResultParam = resultParam,
                BranchVar = p.Branch, JoinLabel = p.Branch is null ? null : ctx.BranchJoins.GetValueOrDefault(p.Branch),
                ThrowTypes = throwTypes ?? new(), JoinBranches = joinBranches ?? new(),
                Invented = invented,
                Where = si?.Callee is null ? "" : si.Branch > 0 ? $"{si.Callee.Name} ({(InAnyBranch(ctx, scope) ? "task" : "branch")} {si.Branch} of {(InAnyBranch(ctx, scope) ? "Task.WhenAny" : "Task.WhenAll")} in {ctx.Sym!.Name})" : $"{si.Callee.Name} (called from {ctx.Sym!.Name})",
            };
            ctx.Labels[(node, key + "@" + scope)] = lab;
            ctx.Pending.Enqueue(lab);
        }
        return lab;
    }

    void Exec(MethodCtx ctx, Path p, Item item, List<Path> outs, List<Ending> done)
    {
        bool wasStart = p.AtStart;
        switch (item)
        {
            case AcquireItem acq:
                if (!wasStart)
                {
                    EndAt(ctx, p, acq.Node, acq.IsSemaphore ? "wait" : "lock", p.Frames.Push(new Frame(new Item[] { acq }, 0, p.CurScope)), acq.Text, done);
                    return;
                }
                var cur = Read(ctx, p, acq.Var);
                if (acq.Timeout is not null)
                {
                    var gaveUp = p.Clone(); gaveUp.AtStart = false;
                    if (acq.Timeout != "") gaveUp.Env[acq.Timeout] = "FALSE";
                    outs.Add(gaveUp);
                    if (acq.Timeout != "") p.Env[acq.Timeout] = "TRUE";
                }
                if (acq.Cancel)
                {
                    var cancelled = p.Clone(); cancelled.AtStart = false;
                    if (_real)
                    {
                        // Shown in a trace, so a run that needs the cancel says so.
                        var flag = FreshFor(ctx, p, acq.Node, "cancelling", Sem.Compilation.GetSpecialType(SpecialType.System_Boolean), $"the token of {acq.Text} (line {Line(acq.Node)}) is cancelled while it waits", listed: false);
                        AddCond(cancelled, flag);
                        AddCond(p, $"~{flag}");
                    }
                    // Measured on .NET 10: a token cancelled while the wait is pending gives OperationCanceledException.
                    Throw(cancelled, ExceptionType("System.OperationCanceledException"), acq.Node, $"OperationCanceledException from {acq.Text} at {_spec.SourceFile}:{Line(acq.Node)} was not caught");
                    outs.Add(cancelled);
                }
                if (acq.IsSemaphore) { p.Conds.Add($"{Tla.Paren(cur)} > 0"); p.Env[acq.Var] = $"{Tla.Paren(cur)} - 1"; }
                else { p.Conds.Add($"{Tla.Paren(cur)} = 0"); p.Env[acq.Var] = "c"; }
                p.AtStart = false;
                outs.Add(p);
                return;
            case ReleaseItem rel:
                Release(ctx, p, rel);
                p.AtStart = false;
                outs.Add(p);
                return;
            case SynthItem syn:
                p.Touched = false;
                syn.Run(p);
                p.AtStart = false;
                AfterSimple(ctx, p, syn.Node, outs, done);
                return;
            case ExprItem ei:
                p.Touched = false;
                ApplyChecks(ctx, p, ei.Expr, outs, done);
                if (ExprStatement(ctx, p, ei.Expr, ei.Expr, outs, done)) return;
                p.AtStart = false;
                AfterSimple(ctx, p, ei.Expr, outs, done);
                return;
            case FinallyItem fin:
                p.Push(fin.Block.Statements.Select(x => (Item)new StmtItem(x)).ToList());
                outs.Add(p);
                return;
            case CatchItem or EndCatchItem or ScopeEndItem:
                outs.Add(p);
                return;
            case ThrowEndItem te:
                if (p.Branch is not null) { done.Add(new Ending(p, "idle", te.Type.Name)); return; }
                // In a real class, an exception the class throws itself is taken as intended: the call just ends.
                if (_real && te.Node is ThrowStatementSyntax or ThrowExpressionSyntax) { done.Add(new Ending(p, "idle")); return; }
                // A cancelled wait that reaches the caller is what cancelling is for; only how the class handles it matters.
                if (_real && IsCancel(te.Type)) { Note("cancel", ""); done.Add(new Ending(p, "idle")); return; }
                Fail(p, te.Node, Tla.Str(te.Message));
                done.Add(new Ending(p, "idle"));
                return;
            case ChannelWriteItem cw:
            {
                if (!wasStart) { EndAt(ctx, p, cw.Node, "wait", p.Frames.Push(new Frame(new Item[] { cw }, 0, p.CurScope)), cw.Text, done); return; }
                var q = Read(ctx, p, cw.Chan);
                var cap = _spec.Vars.First(v => v.Name == cw.Chan).Type.Length;
                AddCond(p, $"Len({q}) < {cap}");
                p.Env[cw.Chan] = $"Append({q}, {Read(ctx, p, cw.Tmp)})";
                p.AtStart = false;
                outs.Add(p);
                return;
            }
            case ChannelReadItem cr:
            {
                if (!wasStart) { EndAt(ctx, p, cr.Node, "wait", p.Frames.Push(new Frame(new Item[] { cr }, 0, p.CurScope)), cr.Text, done); return; }
                var q = Read(ctx, p, cr.Chan);
                AddCond(p, $"{q} # <<>>");
                if (cr.Target is not null) p.Env[cr.Target] = $"Head({q})";
                p.Env[cr.Chan] = $"Tail({q})";
                p.AtStart = false;
                outs.Add(p);
                return;
            }
            case AwaitIntoItem ai:
                p.Touched = false;
                Await(ctx, p, ai.Await, ai.Target, Sem.GetTypeInfo(ai.Await).Type, outs, done);
                return;
            case ForEachItem fei:
                MoveNext(ctx, p, fei, outs, done);
                return;
            case ForCheckItem fc:
                Loop(ctx, p, fc.For, fc.For.Condition, () => new Item[] { new StmtItem(fc.For.Statement) }
                    .Concat(fc.For.Incrementors.Select(i => (Item)new ExprItem(i))).Append(fc).ToArray(), outs, done);
                return;
            case StmtItem si:
                ExecStmt(ctx, p, si.Stmt, outs, done);
                return;
        }
    }

    /// <summary>Under shared-access interleaving, a statement that touched a model field ends the step.</summary>
    void AfterSimple(MethodCtx ctx, Path p, SyntaxNode node, List<Path> outs, List<Ending> done)
    {
        if (_spec.SharedAccess && p.Touched && HasMore(p))
        {
            p.Touched = false;
            var (txt, ln) = NextText(p.Frames) ?? ($"line {Line(node)}", 0);
            EndAt(ctx, p, node, "step", p.Frames, txt, done, line: ln);
            return;
        }
        outs.Add(p);
    }

    void ExecStmt(MethodCtx ctx, Path p, StatementSyntax s, List<Path> outs, List<Ending> done)
    {
        p.Touched = false;
        ApplyChecks(ctx, p, s switch
        {
            ExpressionStatementSyntax es0 => es0.Expression,
            LocalDeclarationStatementSyntax ld0 => ld0.Declaration,
            ReturnStatementSyntax rs0 => rs0.Expression,
            IfStatementSyntax if0 => if0.Condition,
            ForEachStatementSyntax fe0 => fe0.Expression,
            ForEachVariableStatementSyntax fv0 => fv0.Expression,
            _ => null,
        }, outs, done);
        if (_real && s is IfStatementSyntax && Inert(ctx, s))
        {
            outs.Add(p);
            return;
        }
        switch (s)
        {
            case BlockSyntax b:
                p.Push(b.Statements.Select(x => (Item)new StmtItem(x)).ToList());
                outs.Add(p);
                return;
            case EmptyStatementSyntax:
                outs.Add(p);
                return;
            case ExpressionStatementSyntax es:
                if (ExprStatement(ctx, p, es.Expression, s, outs, done)) return;
                p.AtStart = false;
                AfterSimple(ctx, p, s, outs, done);
                return;
            case LocalDeclarationStatementSyntax ld:
                foreach (var v in ld.Declaration.Variables)
                {
                    var sym = Sem.GetDeclaredSymbol(v)!;
                    var init = v.Initializer?.Value;
                    if (init is AwaitExpressionSyntax { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "WhenAll" } } })
                        throw new TranslationException("the results of Task.WhenAll cannot be used yet; have each branch write its result to a field", init);
                    if (Irrelevant(sym) && (init is null || !HasEffects(init)))
                    {
                        // A real class: this local only feeds logging, messages or outside calls, so it is not tracked.
                        ctx.OutsideLocals.Add((ILocalSymbol)sym);
                        continue;
                    }
                    var name = LocalName(ctx, p, sym, v);
                    if (init is AwaitExpressionSyntax aw)
                    {
                        if (ld.Declaration.Variables.Count > 1) throw new TranslationException("declare an awaited local on its own line", ld);
                        Await(ctx, p, aw, Irrelevant(sym) ? null : name, ((ILocalSymbol)sym).Type, outs, done);
                        return;
                    }
                    if (_real && init is not null && init is not AwaitExpressionSyntax && (IsTaskType(((ILocalSymbol)sym).Type) && !IsTaskStart(init) || OutsideValue(ctx, init) && TypeOf(((ILocalSymbol)sym).Type, v).Kind == TypeKind.Label))
                    {
                        // A task or object that comes from outside the class: awaiting it pauses; its members are made up.
                        ctx.OutsideLocals.Add(sym);
                        continue;
                    }
                    if (init is not null && IsTaskType(((ILocalSymbol)sym).Type) && init is not AwaitExpressionSyntax)
                    {
                        // A task started now and awaited by the Task.WhenAny that follows; it starts there.
                        CheckTaskLocal(ld, v, init);
                        continue;
                    }
                    if (init is InvocationExpressionSyntax linv && InlineTarget(linv) is { } lcallee && SingleExpressionOf(lcallee) is null)
                    {
                        if (ld.Declaration.Variables.Count > 1) throw new TranslationException("declare this local on its own line", ld);
                        if (lcallee.IsAsync) throw new TranslationException($"await {lcallee.Name}", linv);
                        p.Env[name] = TypeOf(((ILocalSymbol)sym).Type, v).Default;
                        Inline(ctx, p, linv, lcallee, name, awaited: false);
                        outs.Add(p);
                        return;
                    }
                    p.Env[name] = init is null ? TypeOf(((ILocalSymbol)sym).Type, v).Default : Expr(p, init, ctx);
                }
                p.AtStart = false;
                AfterSimple(ctx, p, s, outs, done);
                return;
            case IfStatementSyntax ifs when ChannelTryCondition(ifs.Condition, out var tryInv, out var negated):
            {
                var tried = ChannelTry(ctx, p, tryInv!)!.Value;
                var (thenP, elseP) = negated ? (tried.Fail, tried.Ok) : (tried.Ok, tried.Fail);
                thenP.AtStart = false; elseP.AtStart = false;
                thenP.Push(new StmtItem(ifs.Statement));
                Branch(ctx, thenP, ifs, "then", true, outs, done);
                if (ifs.Else is not null) elseP.Push(new StmtItem(ifs.Else.Statement));
                Branch(ctx, elseP, ifs, "else", true, outs, done);
                return;
            }
            case IfStatementSyntax ifs:
            {
                var cond = Expr(p, ifs.Condition, ctx);
                bool touched = p.Touched;
                p.AtStart = false;
                var thenP = p.Clone();
                if (cond != "FALSE")
                {
                    if (cond != "TRUE") AddCond(thenP, cond);
                    thenP.Push(new StmtItem(ifs.Statement));
                    Branch(ctx, thenP, ifs, "then", touched, outs, done);
                }
                if (cond != "TRUE")
                {
                    if (cond != "FALSE") AddCond(p, Negate(cond));
                    if (ifs.Else is not null) p.Push(new StmtItem(ifs.Else.Statement));
                    Branch(ctx, p, ifs, "else", touched, outs, done);
                }
                return;
            }
            case ReturnStatementSyntax rs:
                Return(ctx, p, rs, outs, done);
                return;
            case ThrowStatementSyntax th:
            {
                ITypeSymbol type;
                if (th.Expression is null)
                {
                    type = p.Frames.SelectMany(f => f.Items.Skip(f.Index)).OfType<EndCatchItem>().FirstOrDefault()?.Type
                        ?? throw new TranslationException("throw; is supported only inside a catch block", th);
                }
                else type = Sem.GetTypeInfo(th.Expression).Type ?? throw new TranslationException("cannot tell what this throws", th);
                Throw(p, type, th, $"{type.Name} thrown at {_spec.SourceFile}:{Line(th)} was not caught");
                outs.Add(p);
                return;
            }
            case TryStatementSyntax ts:
            {
                var filter = ts.Catches.FirstOrDefault(c => c.Filter is not null);
                if (filter is not null) throw new TranslationException("exception filters (catch ... when) are not supported yet", filter.Filter);
                var items = new List<Item> { new StmtItem(ts.Block) };
                if (ts.Catches.Count > 0) items.Add(new CatchItem(ts));
                if (ts.Finally is not null) items.Add(new FinallyItem(ts.Finally.Block));
                p.Push(items);
                outs.Add(p);
                return;
            }
            case WhileStatementSyntax ws:
                Loop(ctx, p, ws, ws.Condition, () => new Item[] { new StmtItem(ws.Statement), new StmtItem(ws) }, outs, done);
                return;
            case ForStatementSyntax fs:
            {
                var items = new List<Item>();
                if (fs.Declaration is not null)
                {
                    foreach (var v in fs.Declaration.Variables)
                    {
                        var sym = Sem.GetDeclaredSymbol(v)!;
                        var name = LocalName(ctx, p, sym, v);
                        p.Env[name] = v.Initializer is null ? "0" : Expr(p, v.Initializer.Value, ctx);
                    }
                }
                foreach (var i in fs.Initializers) items.Add(new ExprItem(i));
                items.Add(new ForCheckItem(fs));
                p.Push(items);
                p.AtStart = false;
                outs.Add(p);
                return;
            }
            case ForEachStatementSyntax fe:
                ForEach(ctx, p, fe, fe.Expression, fe.Statement, outs, done);
                return;
            case ForEachVariableStatementSyntax fev:
                ForEach(ctx, p, fev, fev.Expression, fev.Statement, outs, done);
                return;
            case UsingStatementSyntax us when _real:
            {
                // A real class: the resource comes from outside (its Dispose is not followed); an awaited one pauses first.
                Note("ignored", "Dispose at the end of a using block");
                ExpressionSyntax? res = us.Expression;
                if (us.Declaration is { } ud)
                {
                    foreach (var uv in ud.Variables) if (Sem.GetDeclaredSymbol(uv) is ILocalSymbol ul) ctx.OutsideLocals.Add(ul);
                    res = ud.Variables.Count == 1 ? ud.Variables[0].Initializer?.Value : null;
                }
                p.Push(new StmtItem(us.Statement));
                p.AtStart = false;
                if (res is AwaitExpressionSyntax uaw) { Await(ctx, p, uaw, null, null, outs, done); return; }
                if (res is not null && HasEffects(res)) throw new TranslationException("a using resource that changes the class is not supported yet", res);
                outs.Add(p);
                return;
            }
            case LockStatementSyntax ls:
            {
                if (!_spec.SharedAccess) { p.Push(new StmtItem(ls.Statement)); outs.Add(p); return; }
                var v = FieldVarOf(ls.Expression) ?? throw new TranslationException("lock on a model field of type object, such as readonly object gate = new object()", ls.Expression);
                if (v.Kind != VarKind.Lock) throw new TranslationException("lock target must be an object field", ls.Expression);
                p.Push(new AcquireItem(ls, v.Name, false, $"`lock ({ls.Expression})`"), new StmtItem(ls.Statement), new ReleaseItem(ls, v.Name, false));
                outs.Add(p);
                return;
            }
            default:
                throw new TranslationException($"{s.Kind()} is not supported in a model yet", s);
        }
    }

    void Branch(MethodCtx ctx, Path p, SyntaxNode node, string tag, bool touched, List<Path> outs, List<Ending> done)
    {
        if (_spec.SharedAccess && touched && HasMore(p) && !NextIsPlainReturn(p))
        {
            var (txt, ln) = NextText(p.Frames) ?? ($"the {tag} branch of line {Line(node)}", 0);
            EndAtKeyed(ctx, p, node, "step", tag, p.Frames, txt, done, ln);
            return;
        }
        outs.Add(p);
    }

    void EndAtKeyed(MethodCtx ctx, Path p, SyntaxNode node, string tag, string key, ImmutableStack<Frame> frames, string text, List<Ending> done, int line = 0)
    {
        var lab = GetLabel(ctx, p, node, tag, tag + ":" + key, frames, text, line);
        done.Add(new Ending(p, lab.Name));
    }

    void Loop(MethodCtx ctx, Path p, SyntaxNode node, ExpressionSyntax? condition, Func<Item[]> body, List<Path> outs, List<Ending> done)
    {
        p.Loops.TryGetValue(node, out var n);
        if (_real && n >= MaxRealLoop && condition is not null && OutsideValue(ctx, condition))
        {
            // A real class: a loop whose condition is made up goes round at most a few times in one step.
            Note("bounds", $"a loop whose condition tla-cs makes up runs at most {MaxRealLoop} times in one step");
            outs.Add(p);
            return;
        }
        if (n >= MaxUnroll) throw new TranslationException($"this loop runs more than {MaxUnroll} times in one step; put an await in it or give it a small constant bound", node);
        p.Loops[node] = n + 1;
        ApplyChecks(ctx, p, condition, outs, done);
        var cond = condition is null ? "TRUE" : Expr(p, condition, ctx);
        bool touched = p.Touched;
        p.AtStart = false;
        if (cond != "FALSE")
        {
            var inP = p.Clone();
            if (cond != "TRUE") AddCond(inP, cond);
            inP.Push(body());
            Branch(ctx, inP, node, "then", touched, outs, done);
        }
        if (cond != "TRUE")
        {
            if (cond != "FALSE") AddCond(p, Negate(cond));
            Branch(ctx, p, node, "else", touched, outs, done);
        }
    }

    static void AddCond(Path p, string cond)
    {
        if (!p.Conds.Contains(cond)) p.Conds.Add(cond);
    }

    static string Negate(string cond) =>
        cond.StartsWith("~") && Tla.Paren(cond[1..]) == cond[1..] ? cond[1..] : "~" + Tla.Paren(cond);

    void Fail(Path p, SyntaxNode where, string message)
    {
        _usesFailure = true;
        _globals.Add(FailVar);
        p.Env[FailVar] = message;
    }

    void Release(MethodCtx ctx, Path p, ReleaseItem rel)
    {
        var cur = Read(ctx, p, rel.Var);
        p.Env[rel.Var] = rel.IsSemaphore ? $"{Tla.Paren(cur)} + 1" : "0";
    }

    /// <summary>
    /// A return: in the method itself it ends the call; in an inlined call or a WhenAll branch it ends that scope,
    /// storing the value for the caller. Pending finally blocks and lock releases run first, innermost first.
    /// </summary>
    void Return(MethodCtx ctx, Path p, ReturnStatementSyntax rs, List<Path> outs, List<Ending> done)
    {
        var scope = p.CurScope;
        // return await X; runs X first (its value goes to the caller of an inlined method), then returns.
        if (rs.Expression is AwaitExpressionSyntax raw)
        {
            var into = scope == "" ? null : ctx.Scopes[scope].ResultVar;
            p.Push(new Item[] { new AwaitIntoItem(raw, into), new StmtItem(SyntaxFactory.ReturnStatement()) });
            outs.Add(p);
            return;
        }
        if (scope == "")
        {
            // A value returned from the method itself is not used, but changes it makes (such as set.Add(x)) count.
            if (rs.Expression is not null && HasEffects(rs.Expression)) Expr(p, rs.Expression, ctx);
            var all = PendingCleanup(p.Frames, _ => true);
            if (all.Count == 0) { done.Add(new Ending(p, "idle")); return; }
            p.Frames = PushCleanup(ImmutableStack<Frame>.Empty, all);
            outs.Add(p);
            return;
        }
        var si = ctx.Scopes[scope];
        if (rs.Expression is not null && si.ResultVar is not null) p.Env[si.ResultVar] = Expr(p, rs.Expression, ctx);
        bool Inside(Frame f) => f.Scope == scope || f.Scope.StartsWith(scope + "/");
        var pending = PendingCleanup(p.Frames, Inside);
        var rest = p.Frames;
        while (!rest.IsEmpty && Inside(rest.Peek())) rest = rest.Pop();
        p.Frames = PushCleanup(rest, pending);
        outs.Add(p);
    }

    /// <summary>Finally blocks and lock releases still to run in the given frames, innermost first, with their scopes.</summary>
    static List<(Item Item, string Scope)> PendingCleanup(ImmutableStack<Frame> frames, Func<Frame, bool> which)
    {
        var pending = new List<(Item, string)>();
        foreach (var f in frames)
        {
            if (!which(f)) break;
            for (int i = f.Index; i < f.Items.Count; i++)
                if (f.Items[i] is FinallyItem or ReleaseItem) pending.Add((f.Items[i], f.Scope));
        }
        return pending;
    }

    static ImmutableStack<Frame> PushCleanup(ImmutableStack<Frame> under, List<(Item Item, string Scope)> pending)
    {
        for (int i = pending.Count - 1; i >= 0; i--) under = under.Push(new Frame(new[] { pending[i].Item }, 0, pending[i].Scope));
        return under;
    }

    /// <summary>
    /// Throws: finds the nearest enclosing try whose catch clause matches, running finally blocks and lock releases on the way.
    /// Nothing caught: the call ends as a failure, or the WhenAll branch ends as thrown.
    /// </summary>
    void Throw(Path p, ITypeSymbol type, SyntaxNode node, string message)
    {
        var frames = p.Frames.ToList();
        var pending = new List<(Item, string)>();
        for (int fi = 0; fi < frames.Count; fi++)
        {
            var f = frames[fi];
            for (int j = f.Index; j < f.Items.Count; j++)
            {
                var it = f.Items[j];
                if (it is CatchItem ci)
                {
                    var clause = ci.Try.Catches.FirstOrDefault(cl => cl.Declaration is null ||
                        (Sem.GetTypeInfo(cl.Declaration.Type).Type is { } ct && DerivesFrom(type, ct)));
                    if (clause is not null)
                    {
                        var stack = ImmutableStack<Frame>.Empty;
                        for (int k = frames.Count - 1; k > fi; k--) stack = stack.Push(frames[k]);
                        stack = stack.Push(f with { Index = j + 1 });
                        var body = clause.Block.Statements.Select(x => (Item)new StmtItem(x)).Append(new EndCatchItem(clause, type)).ToList();
                        stack = stack.Push(new Frame(body, 0, f.Scope));
                        p.Frames = PushCleanup(stack, pending);
                        return;
                    }
                }
                if (it is FinallyItem or ReleaseItem) pending.Add((it, f.Scope));
            }
        }
        var end = ImmutableStack<Frame>.Empty.Push(new Frame(new Item[] { new ThrowEndItem(node, type, message) }, 0, ""));
        p.Frames = PushCleanup(end, pending);
    }


    /// <summary>Returns true when it has already placed the path in outs or done (an await, a split write, an inlined call).</summary>
    bool ExprStatement(MethodCtx ctx, Path p, ExpressionSyntax e, SyntaxNode stmt, List<Path> outs, List<Ending> done)
    {
        if (_real && IgnoredStatement(ctx, p, e)) return false;
        switch (e)
        {
            case AwaitExpressionSyntax aw:
                Await(ctx, p, aw, null, null, outs, done);
                return true;
            case AssignmentExpressionSyntax asg:
            {
                if (asg.Right is AwaitExpressionSyntax raw)
                {
                    if (!asg.IsKind(SyntaxKind.SimpleAssignmentExpression)) throw new TranslationException("use a plain = with an awaited value", asg);
                    var (tv, ttype) = AwaitTarget(ctx, p, asg.Left);
                    Await(ctx, p, raw, tv, ttype, outs, done);
                    return true;
                }
                if (asg.IsKind(SyntaxKind.SimpleAssignmentExpression) && asg.Right is InvocationExpressionSyntax rinv && InlineTarget(rinv) is { } rcallee)
                {
                    var (tv, _) = AwaitTarget(ctx, p, asg.Left);
                    Inline(ctx, p, rinv, rcallee, tv, awaited: false);
                    outs.Add(p);
                    return true;
                }
                string? op = asg.Kind() switch
                {
                    SyntaxKind.SimpleAssignmentExpression => null,
                    SyntaxKind.AddAssignmentExpression => "+",
                    SyntaxKind.SubtractAssignmentExpression => "-",
                    SyntaxKind.MultiplyAssignmentExpression => "*",
                    SyntaxKind.DivideAssignmentExpression => "\\div",
                    SyntaxKind.ModuloAssignmentExpression => "%",
                    SyntaxKind.AndAssignmentExpression => "/\\",
                    SyntaxKind.OrAssignmentExpression => "\\/",
                    _ => throw new TranslationException($"{asg.OperatorToken.Text} is not supported", asg),
                };
                return Assign(ctx, p, asg.Left, op, asg.Right, stmt, done);
            }
            case PostfixUnaryExpressionSyntax pu when pu.IsKind(SyntaxKind.PostIncrementExpression) || pu.IsKind(SyntaxKind.PostDecrementExpression):
                return Assign(ctx, p, pu.Operand, pu.IsKind(SyntaxKind.PostIncrementExpression) ? "+" : "-", null, stmt, done);
            case PrefixUnaryExpressionSyntax pr when pr.IsKind(SyntaxKind.PreIncrementExpression) || pr.IsKind(SyntaxKind.PreDecrementExpression):
                return Assign(ctx, p, pr.Operand, pr.IsKind(SyntaxKind.PreIncrementExpression) ? "+" : "-", null, stmt, done);
            case InvocationExpressionSyntax inv:
                if (ChannelTry(ctx, p, inv) is { } tried)
                {
                    tried.Ok.AtStart = false; tried.Fail.AtStart = false;
                    AfterSimple(ctx, tried.Ok, stmt, outs, done);
                    AfterSimple(ctx, tried.Fail, stmt, outs, done);
                    return true;
                }
                if (InlineTarget(inv) is { } callee && !HasAttr(callee, "StubAttribute"))
                {
                    if (callee.IsAsync) throw new TranslationException($"call {callee.Name} with await: a call that is not awaited would run on as a separate task, which is not supported", inv);
                    Inline(ctx, p, inv, callee, null, awaited: false);
                    outs.Add(p);
                    return true;
                }
                return CallStatement(ctx, p, inv, done);
            default:
                throw new TranslationException($"this kind of statement is not supported in a model: {e.Kind()}", e);
        }
    }

    (string Var, ITypeSymbol Type) AwaitTarget(MethodCtx ctx, Path p, ExpressionSyntax left)
    {
        var sym = Sem.GetSymbolInfo(left).Symbol;
        if (sym is ILocalSymbol l) return (LocalName(ctx, p, l, left), l.Type);
        if (sym is IFieldSymbol f && _fieldVars.TryGetValue(f, out var fv) && fv.Kind == VarKind.Field) return (fv.Name, f.Type);
        throw new TranslationException("an awaited value can go into a local or a model field", left);
    }

    /// <summary>Under shared access, a field write that depends on a field read is split in two steps, so a lost update can show.</summary>
    bool Assign(MethodCtx ctx, Path p, ExpressionSyntax target, string? op, ExpressionSyntax? rhs, SyntaxNode stmt, List<Ending> done)
    {
        var sym = Sem.GetSymbolInfo(target is ElementAccessExpressionSyntax ea0 ? ea0.Expression : target).Symbol;
        string? index = null;
        if (target is ElementAccessExpressionSyntax ea)
        {
            if (ea.ArgumentList.Arguments.Count != 1) throw new TranslationException("only one-dimensional arrays are supported", ea);
            index = Expr(p, ea.ArgumentList.Arguments[0].Expression, ctx);
        }
        string varName;
        bool isField = false;
        if (sym is IFieldSymbol f && _fieldVars.TryGetValue(f, out var fv))
        {
            if (fv.Kind != VarKind.Field) throw new TranslationException($"{f.Name} cannot be assigned here", target);
            varName = fv.Name; isField = true;
        }
        else if (sym is ILocalSymbol or IParameterSymbol) varName = LocalName(ctx, p, sym, target);
        else throw new TranslationException("can only assign to model fields, locals and array elements", target);
        var ecoll = target is ElementAccessExpressionSyntax eac ? CollOf(eac.Expression) : null;
        bool isDict = ecoll is Coll.Dict or Coll.ConcurrentDict;
        if (ecoll is Coll.Set or Coll.Queue) throw new TranslationException("only lists and dictionaries can be indexed", target);
        if (index is not null && !isField && ecoll is null) throw new TranslationException("array locals are not supported", target);
        if (isDict) Use("Put");

        if (isField && index is null && op == "+" && sym is IFieldSymbol gf && Attr(gf, "RangeAttribute") is null && !_spec.Growing.Contains(gf.Name))
            _spec.Growing.Add(gf.Name);
        bool touchedBefore = p.Touched;
        p.Touched = false;
        string rhsExpr = rhs is null ? "1" : Expr(p, rhs, ctx);
        bool rhsReadsField = p.Touched;
        p.Touched = touchedBefore || isField || rhsReadsField;

        string Element(string whole) => index is null ? whole : $"{Tla.Paren(whole)}[{(isDict ? index : PlusOne(index))}]";
        string Compose(string current, string value) => op is null ? value : $"{Tla.Paren(current)} {op} {Tla.Paren(value)}";
        string Store(string whole, string value) => index is null ? value : isDict ? $"Put({whole}, {index}, {value})" : $"[{whole} EXCEPT ![{PlusOne(index)}] = {value}]";

        if (isField && _spec.SharedAccess && ctx.PerCaller && (op is not null || rhsReadsField))
        {
            // Step 1 reads (and computes) into a temp; step 2 writes. Another caller can run in between: a lost update.
            var ft = _spec.Vars.First(v => v.Name == varName).Type;
            if (!ctx.Temps.TryGetValue(stmt, out var tmp))
                ctx.Temps[stmt] = tmp = TempVar(ctx, index is null ? ft : ft.Elem!, stmt.ToString().Trim().TrimEnd(';'), p.CurScope);
            var current = Element(Read(ctx, p, varName));
            p.Env[tmp] = Compose(current, rhsExpr);
            var write = new SynthItem(stmt, q =>
            {
                q.Env[varName] = Store(Read(ctx, q, varName), Read(ctx, q, tmp));
                q.Touched = true;
            });
            p.AtStart = false;
            EndAt(ctx, p, stmt, "write", p.Frames.Push(new Frame(new Item[] { write }, 0)), $"the write in `{stmt.ToString().Trim()}`", done);
            ctx.Writes[ctx.Labels[(stmt, "write@" + p.CurScope)].Name] = varName;
            return true;
        }
        var cur = Read(ctx, p, varName);
        p.Env[varName] = Store(cur, Compose(Element(cur), rhsExpr));
        return false;
    }

    static string PlusOne(string index) => int.TryParse(index, out var i) ? (i + 1).ToString() : $"{Tla.Paren(index)} + 1";

    void Await(MethodCtx ctx, Path p, AwaitExpressionSyntax aw, string? targetVar, ITypeSymbol? targetType, List<Path> outs, List<Ending> done)
    {
        var e = aw.Expression;
        if (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "ConfigureAwait" } cam }) e = cam.Expression;
        var text = "await " + System.Text.RegularExpressions.Regex.Replace(e.ToString(), @"\s+", " ");
        if (text.Length > 70) text = text[..67] + "...";
        p.AtStart = false;
        if (e is InvocationExpressionSyntax inv && MethodOf(inv) is IMethodSymbol ms)
        {
            if (ms.ContainingType?.Name == "Task" && (ms.Name == "Yield" || ms.Name == "Delay"))
            {
                if (targetVar is not null) throw new TranslationException($"Task.{ms.Name} has no result", aw);
                // A Task.Delay with a token can be cancelled while it waits, which throws TaskCanceledException (measured on .NET 10).
                bool delayToken = ms.Name == "Delay" && inv.ArgumentList.Arguments.Any(a => Sem.GetTypeInfo(a.Expression).Type?.Name == "CancellationToken");
                EndAt(ctx, p, aw, "await", p.Frames, text, done, throwTypes: delayToken ? new() { ExceptionType("System.Threading.Tasks.TaskCanceledException") } : null);
                return;
            }
            if (ms.ContainingType?.Name == "Task" && ms.Name == "WhenAll")
            {
                if (targetVar is not null) throw new TranslationException("the results of Task.WhenAll cannot be used yet; have each branch write its result to a field", aw);
                WhenAll(ctx, p, aw, inv, text, outs, done);
                return;
            }
            if (ms.ContainingType?.Name == "Task" && ms.Name == "WhenAny")
            {
                WhenAny(ctx, p, aw, inv, text, targetVar, outs, done);
                return;
            }
            if (ms.ContainingType?.Name == "Task" && ms.Name == "Run")
                throw new TranslationException("Task.Run is not supported yet; make the work an async model method and await it, or use Task.WhenAll or Task.WhenAny", aw);
            if (ms.Name == "WaitAsync" && inv.Expression is MemberAccessExpressionSyntax wma && FieldVarOf(wma.Expression) is { Kind: VarKind.Semaphore } sem)
            {
                // A free slot is taken at once and the method carries on; otherwise it waits until a slot is released.
                // With a timeout it can give up instead (and returns false); with a token it can be cancelled.
                bool timeout = false, cancel = false;
                foreach (var a in inv.ArgumentList.Arguments)
                {
                    var at = Sem.GetTypeInfo(a.Expression).Type;
                    // A real class: an argument whose type tla-cs cannot see takes the type of the overload's parameter.
                    if (_real && (at is null || at.TypeKind == Microsoft.CodeAnalysis.TypeKind.Error) && inv.ArgumentList.Arguments.IndexOf(a) is var ai && ai < ms.Parameters.Length)
                        at = ms.Parameters[ai].Type;
                    if (at?.Name == "CancellationToken") cancel = true;
                    else if (at?.SpecialType == SpecialType.System_Int32 || at?.Name == "TimeSpan") timeout = true;
                    else throw new TranslationException("WaitAsync takes a timeout, a CancellationToken or both", a);
                }
                if (targetVar is not null && !timeout) throw new TranslationException("WaitAsync without a timeout has no result", aw);
                _blocking = true;
                if (cancel)
                {
                    // A token that is already cancelled fails the wait at once, slot or no slot, with TaskCanceledException.
                    var early = p.Clone();
                    if (_real)
                    {
                        // Shown in a trace as a made-up value, so a run that needs the cancel says so.
                        var flag = FreshFor(ctx, p, aw, "cancelled", Sem.Compilation.GetSpecialType(SpecialType.System_Boolean), $"the token of `{text}` (line {Line(aw)}) was already cancelled", listed: false);
                        AddCond(early, flag);
                        AddCond(p, $"~{flag}");
                    }
                    Throw(early, ExceptionType("System.Threading.Tasks.TaskCanceledException"), aw, $"TaskCanceledException from `{text}` (its token was already cancelled) at {_spec.SourceFile}:{Line(aw)} was not caught");
                    outs.Add(early);
                }
                var cur = Read(ctx, p, sem.Name);
                var free = p.Clone();
                AddCond(free, $"{Tla.Paren(cur)} > 0");
                free.Env[sem.Name] = $"{Tla.Paren(cur)} - 1";
                if (targetVar is not null) free.Env[targetVar] = "TRUE";
                free.Touched = true;
                AfterSimple(ctx, free, aw, outs, done);
                AddCond(p, $"{Tla.Paren(cur)} = 0");
                var acquire = new AcquireItem(aw, sem.Name, true, $"`{text}`", timeout ? targetVar ?? "" : null, cancel);
                EndAt(ctx, p, aw, "await", p.Frames.Push(new Frame(new Item[] { acquire }, 0, p.CurScope)), text, done);
                return;
            }
            if (ms.Name is "WriteAsync" or "ReadAsync" && inv.Expression is MemberAccessExpressionSyntax cma && ChannelOf(cma.Expression, ms.Name == "WriteAsync" ? "Writer" : "Reader") is { } chan)
            {
                _blocking = true;
                var q = Read(ctx, p, chan.Name);
                var ready = p.Clone();
                ready.Touched = true;
                if (ms.Name == "WriteAsync")
                {
                    if (targetVar is not null) throw new TranslationException("WriteAsync has no result", aw);
                    var value = Expr(p, inv.ArgumentList.Arguments[0].Expression, ctx);
                    AddCond(ready, $"Len({q}) < {chan.Type.Length}");
                    ready.Env[chan.Name] = $"Append({q}, {value})";
                    AfterSimple(ctx, ready, aw, outs, done);
                    AddCond(p, $"Len({q}) = {chan.Type.Length}");
                    if (!ctx.Temps.TryGetValue(aw, out var tmp))
                        ctx.Temps[aw] = tmp = TempVar(ctx, chan.Type.Elem!, $"the value {e} waits to write", p.CurScope);
                    p.Env[tmp] = value;
                    var write = new ChannelWriteItem(aw, chan.Name, tmp, $"`{text}`");
                    EndAt(ctx, p, aw, "await", p.Frames.Push(new Frame(new Item[] { write }, 0, p.CurScope)), text, done);
                }
                else
                {
                    AddCond(ready, $"{q} # <<>>");
                    if (targetVar is not null) ready.Env[targetVar] = $"Head({q})";
                    ready.Env[chan.Name] = $"Tail({q})";
                    AfterSimple(ctx, ready, aw, outs, done);
                    AddCond(p, $"{q} = <<>>");
                    var read = new ChannelReadItem(aw, chan.Name, targetVar, $"`{text}`");
                    EndAt(ctx, p, aw, "await", p.Frames.Push(new Frame(new Item[] { read }, 0, p.CurScope)), text, done);
                }
                return;
            }
            if (SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type) && HasAttr(ms, "StubAttribute"))
            {
                ActionParam? rp = null;
                if (targetVar is not null)
                {
                    var resultType = (ms.ReturnType as INamedTypeSymbol)?.TypeArguments.FirstOrDefault()
                        ?? throw new TranslationException($"{ms.Name} returns no value", aw);
                    var dom = DomainFromAttrs(ms, resultType, aw)
                        ?? throw new TranslationException($"stub {ms.Name} needs [Values(...)] or [Range(min, max)] for the results it can return", ms.Locations.FirstOrDefault());
                    // Name the result after what it is stored in; avoid clashing with a variable of the module.
                    var local = _spec.Vars.Any(v => v.Name == targetVar) ? targetVar + "Result" : targetVar[(targetVar.LastIndexOf('_') + 1)..];
                    if (_spec.Vars.Any(v => v.Name == local) || _globals.Contains(local) || local == "thrown") local += "Result";
                    rp = new ActionParam(Tla.Ident(local), dom);
                }
                EndAt(ctx, p, aw, "await", p.Frames, text, done, targetVar, rp, throwTypes: ThrowsTypes(ms));
                return;
            }
            if (SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type))
            {
                // Awaiting a model method: its body runs inside this call until it finishes, pausing at its own awaits.
                Inline(ctx, p, inv, ms, targetVar, awaited: true);
                outs.Add(p);
                return;
            }
        }
        if (e is IdentifierNameSyntax && Sem.GetSymbolInfo(e).Symbol is ILocalSymbol tl && IsTaskType(tl.Type) && !ctx.OutsideLocals.Contains(tl))
        {
            AwaitTaskLocal(ctx, p, aw, LocalName(ctx, p, tl, e), targetVar, text, outs, done);
            return;
        }
        if (e is MemberAccessExpressionSyntax { Name.Identifier.Text: "CompletedTask" })
        {
            EndAt(ctx, p, aw, "await", p.Frames, text, done);
            return;
        }
        if (_real && OutsideAwait(ctx, p, aw, e, text, targetVar, done)) return;
        throw new TranslationException("only awaits on [Stub] methods, model methods, Task.WhenAll, Task.Yield, Task.Delay, SemaphoreSlim.WaitAsync and channel ReadAsync/WriteAsync are supported", aw);
    }

    IMethodSymbol? InlineTarget(InvocationExpressionSyntax inv) =>
        MethodOf(inv) is IMethodSymbol ms && SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type) && !HasAttr(ms, "StubAttribute") ? ms : null;

    static ExpressionSyntax? SingleExpressionOf(IMethodSymbol ms) =>
        ms.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is MethodDeclarationSyntax d ? SingleExpression(d) : null;

    /// <summary>One scope per call site, parent scope and WhenAll branch, so its locals and labels are its own.</summary>
    string ScopeFor(MethodCtx ctx, SyntaxNode site, string parent, IMethodSymbol callee, string? resultVar, int branch)
    {
        var key = $"{site.SpanStart}:{branch}@{parent}";
        if (ctx.ScopeIds.TryGetValue(key, out var id)) return id;
        var label = branch > 0 ? $"b{branch}_{callee.Name}{ctx.Next("scope")}" : $"{callee.Name}{ctx.Next("scope")}";
        id = (parent.Length > 0 ? parent + "/" : "") + label;
        ctx.ScopeIds[key] = id;
        ctx.Scopes[id] = new ScopeInfo(id, label, callee, resultVar, branch) { Parent = parent };
        return id;
    }

    void Inline(MethodCtx ctx, Path p, InvocationExpressionSyntax inv, IMethodSymbol callee, string? resultVar, bool awaited, int branch = 0)
    {
        int depth = SymbolEqualityComparer.Default.Equals(callee, ctx.Sym) ? 1 : 0;
        for (var sc = p.CurScope; sc.Length > 0; sc = ctx.Scopes[sc].Parent ?? "")
            if (SymbolEqualityComparer.Default.Equals(ctx.Scopes[sc].Callee, callee)) depth++;
        if (depth > 0 && !_real)
            throw new TranslationException(SymbolEqualityComparer.Default.Equals(callee, ctx.Sym) ? $"{callee.Name} calls itself; recursive calls are not supported" : $"{callee.Name} ends up calling itself; recursive calls are not supported", inv);
        if (depth >= MaxRecursion)
        {
            // A real class: recursion is followed a few levels; a deeper call returns at once with no effect.
            Note("bounds", $"recursive calls to {callee.Name} are followed {MaxRecursion} levels deep; a deeper call is taken to return at once");
            if (resultVar is not null) p.Env[resultVar] = TypeOf(callee.ReturnType is INamedTypeSymbol { IsGenericType: true } rt && IsTaskType(rt) ? rt.TypeArguments[0] : callee.ReturnType, inv).Default;
            return;
        }
        var decl = callee.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax
            ?? throw new TranslationException($"cannot find the body of {callee.Name}", inv);
        IReadOnlyList<Item> body;
        if (decl.Body is not null) body = decl.Body.Statements.Select(x => (Item)new StmtItem(x)).ToList();
        else if (callee.IsAsync) throw new TranslationException($"give {callee.Name} a block body so it can be awaited", decl);
        else body = new List<Item> { new ExprItem(decl.ExpressionBody!.Expression) };
        var args = inv.ArgumentList.Arguments;
        if (args.Any(a => !a.RefKindKeyword.IsKind(SyntaxKind.None))) throw new TranslationException("ref and out arguments to model methods are not supported", inv);
        // Arguments are evaluated in the caller's scope, before the callee runs.
        var values = new List<string>();
        for (int i = 0; i < callee.Parameters.Length; i++)
        {
            if (callee.Parameters[i].Type.Name == "CancellationToken") values.Add("");
            else if (i < args.Count && Irrelevant(callee.Parameters[i]) && !HasEffects(args[i].Expression)) values.Add("");
            else if (i < args.Count) values.Add(Expr(p, args[i].Expression, ctx));
            else if (callee.Parameters[i].HasExplicitDefaultValue) values.Add(ConstantValue(callee.Parameters[i].ExplicitDefaultValue));
            else throw new TranslationException($"pass every argument to {callee.Name}", inv);
        }
        var scope = ScopeFor(ctx, inv, p.CurScope, callee, resultVar, branch);
        for (int i = 0; i < callee.Parameters.Length; i++)
            if (values[i] != "") p.Env[LocalNameIn(ctx, scope, callee.Parameters[i], inv)] = values[i];
        p.PushScoped(body.Append(new ScopeEndItem(inv, scope)).ToList(), scope);
    }

    static string ConstantValue(object? v) => v switch
    {
        bool b => b ? "TRUE" : "FALSE",
        null => "0",
        _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "0",
    };

    /// <summary>
    /// await Task.WhenAll(A(), B()): each branch runs until its first real await, in argument order, inside this step.
    /// The caller then waits at a join label; each branch carries on in its own steps, and the caller resumes once all
    /// are done, rethrowing the first branch's exception (in argument order) if any branch threw.
    /// </summary>
    void WhenAll(MethodCtx ctx, Path p, AwaitExpressionSyntax aw, InvocationExpressionSyntax inv, string text, List<Path> outs, List<Ending> done)
    {
        if (p.Branch is not null) throw new TranslationException("Task.WhenAll inside a Task.WhenAll branch is not supported yet", aw);
        var args = inv.ArgumentList.Arguments.Select(a => a.Expression).ToList();
        if (args.Count == 1 && ArrayItems(args[0]) is { } listed) args = listed.ToList();
        var callees = new List<(InvocationExpressionSyntax Call, IMethodSymbol Callee)>();
        foreach (var a in args)
        {
            if (a is InvocationExpressionSyntax ai && InlineTarget(ai) is { IsAsync: true } cm) callees.Add((ai, cm));
            else throw new TranslationException("each task of Task.WhenAll must be a call to an async model method, such as Task.WhenAll(SaveAsync(1), SaveAsync(2)) or Task.WhenAll([SaveAsync(1), SaveAsync(2)]); a list of tasks built at run time is not supported", a);
        }
        if (callees.Count < 2) throw new TranslationException("Task.WhenAll needs at least two calls", inv);
        _blocking = true;
        var siteKey = $"all:{aw.SpanStart}@{p.CurScope}";
        if (!ctx.ScopeIds.TryGetValue(siteKey, out var allId)) ctx.ScopeIds[siteKey] = allId = $"all{ctx.Next("all")}";
        var vars = new List<string>();
        for (int i = 0; i < callees.Count; i++)
        {
            var v = $"{ctx.Name}_{allId}_b{i + 1}";
            vars.Add(v);
            StoreVar(ctx, new StateVar { Name = v, CsName = $"branch {i + 1} ({callees[i].Callee.Name})", Type = TlaType.Str, Kind = VarKind.BranchPc, PerCaller = true, Method = ctx.Sym!.Name, Init = "[c \\in Callers |-> \"idle\"]", Comment = $"where branch {i + 1} of `{text}` is, per caller: idle, a step, done or thrown:<type>" });
        }
        var join = GetLabel(ctx, p, aw, "join", "join", p.Frames, text, joinBranches: vars);
        foreach (var v in vars) ctx.BranchJoins[v] = join.Name;

        var current = new List<(Path P, List<string> Values)> { (p, new List<string>()) };
        for (int i = 0; i < callees.Count; i++)
        {
            var next = new List<(Path, List<string>)>();
            foreach (var (q, values) in current)
            {
                var callerFrames = q.Frames;
                var bq = q.Clone();
                bq.Branch = vars[i];
                Inline(ctx, bq, callees[i].Call, callees[i].Callee, null, awaited: true, branch: i + 1);
                // Keep only the branch's own frame so the branch ends when its body does.
                bq.Frames = ImmutableStack<Frame>.Empty.Push(bq.Frames.Peek());
                foreach (var end in Run(ctx, bq))
                {
                    var r = end.Path;
                    var value = end.NextPc != "idle" ? end.NextPc : end.Thrown is not null ? "thrown:" + end.Thrown : "done";
                    r.Env[vars[i]] = Tla.Str(value);
                    r.Frames = callerFrames;
                    r.Branch = null;
                    next.Add((r, values.Append(value).ToList()));
                }
            }
            current = next;
        }
        foreach (var (r, values) in current)
        {
            if (values.All(v => v == "done" || v.StartsWith("thrown:")))
            {
                // Every branch finished without pausing: the await completes at once.
                foreach (var v in vars) r.Env[v] = "\"idle\"";
                var first = values.FirstOrDefault(v => v.StartsWith("thrown:"));
                if (first is not null)
                {
                    var tname = first["thrown:".Length..];
                    Throw(r, _exceptionTypes[tname], aw, $"{tname} from a branch of `{text}` at {_spec.SourceFile}:{Line(aw)} was not caught");
                }
                outs.Add(r);
            }
            else done.Add(new Ending(r, join.Name));
        }
    }

    /// <summary>The paths out of a join label: all branches done, or the first branch (in argument order) that threw.</summary>
    List<Path> JoinPaths(MethodCtx ctx, LabelRec lab, Path p)
    {
        var paths = new List<Path>();
        var finished = "{" + string.Join(", ", new[] { "done" }.Concat(_exceptionTypes.Keys.Select(k => "thrown:" + k)).Select(Tla.Str)) + "}";
        var reads = lab.JoinBranches.Select(v => Read(ctx, p, v)).ToList();
        var ok = p.Clone();
        foreach (var r in reads) AddCond(ok, $"{r} = \"done\"");
        foreach (var v in lab.JoinBranches) ok.Env[v] = "\"idle\"";
        paths.Add(ok);
        for (int i = 0; i < reads.Count; i++)
            foreach (var (tname, ttype) in _exceptionTypes)
            {
                var bad = p.Clone();
                for (int j = 0; j < reads.Count; j++)
                    AddCond(bad, j < i ? $"{reads[j]} = \"done\"" : j == i ? $"{reads[j]} = {Tla.Str("thrown:" + tname)}" : $"{reads[j]} \\in {finished}");
                foreach (var v in lab.JoinBranches) bad.Env[v] = "\"idle\"";
                Throw(bad, ttype, lab.Node!, $"{tname} from branch {i + 1} of `{lab.Text}` at {_spec.SourceFile}:{lab.Line} was not caught");
                paths.Add(bad);
            }
        return paths;
    }

    StateVar? ChannelOf(ExpressionSyntax e, string side) =>
        e is MemberAccessExpressionSyntax { Name.Identifier.Text: var n } ma && n == side && FieldVarOf(ma.Expression) is { Kind: VarKind.Channel } v ? v : null;

    static bool ChannelTryCondition(ExpressionSyntax cond, out InvocationExpressionSyntax? inv, out bool negated)
    {
        negated = false;
        while (cond is ParenthesizedExpressionSyntax pe) cond = pe.Expression;
        if (cond is PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } not) { negated = true; cond = not.Operand; }
        while (cond is ParenthesizedExpressionSyntax pe2) cond = pe2.Expression;
        inv = cond as InvocationExpressionSyntax;
        return inv?.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "TryRead" or "TryWrite" };
    }

    /// <summary>ch.Reader.TryRead(out x) or ch.Writer.TryWrite(v): the path where it succeeds and the path where it does not.</summary>
    (Path Ok, Path Fail)? ChannelTry(MethodCtx ctx, Path p, InvocationExpressionSyntax inv)
    {
        if (inv.Expression is not MemberAccessExpressionSyntax { Name.Identifier.Text: var op } ma || op is not ("TryRead" or "TryWrite")) return null;
        var chan = ChannelOf(ma.Expression, op == "TryRead" ? "Reader" : "Writer");
        if (chan is null) return null;
        var q = Read(ctx, p, chan.Name);
        var ok = p.Clone(); ok.Touched = true; p.Touched = true;
        if (op == "TryWrite")
        {
            var value = Expr(p, inv.ArgumentList.Arguments[0].Expression, ctx);
            AddCond(ok, $"Len({q}) < {chan.Type.Length}");
            ok.Env[chan.Name] = $"Append({q}, {value})";
            AddCond(p, $"Len({q}) = {chan.Type.Length}");
        }
        else
        {
            AddCond(ok, $"{q} # <<>>");
            var arg = inv.ArgumentList.Arguments[0].Expression;
            string? target = arg switch
            {
                DeclarationExpressionSyntax { Designation: SingleVariableDesignationSyntax sv } => LocalName(ctx, ok, Sem.GetDeclaredSymbol(sv)!, sv),
                DeclarationExpressionSyntax { Designation: DiscardDesignationSyntax } => null,
                IdentifierNameSyntax { Identifier.Text: "_" } => null,
                _ => Sem.GetSymbolInfo(arg).Symbol is ILocalSymbol l ? LocalName(ctx, ok, l, arg)
                    : FieldVarOf(arg) is { Kind: VarKind.Field } fv ? fv.Name
                    : throw new TranslationException("TryRead needs out var x, out _, a local or a model field", arg),
            };
            if (target is not null) ok.Env[target] = $"Head({q})";
            ok.Env[chan.Name] = $"Tail({q})";
            AddCond(p, $"{q} = <<>>");
        }
        return (ok, p);
    }

    bool CallStatement(MethodCtx ctx, Path p, InvocationExpressionSyntax inv, List<Ending> done)
    {
        var ms = MethodOf(inv) as IMethodSymbol
            ?? throw new TranslationException("cannot resolve this call", inv);
        var ct = ms.ContainingType?.ToDisplayString() ?? "";
        var args = inv.ArgumentList.Arguments;
        if (ct == "System.Threading.Interlocked") { Interlocked(ctx, p, ms, inv); return false; }
        if (CollectionCall(ctx, p, inv) is not null) return false;
        if (ct == "System.Threading.SemaphoreSlim" && inv.Expression is MemberAccessExpressionSyntax sma && FieldVarOf(sma.Expression) is { Kind: VarKind.Semaphore } sem)
        {
            if (ms.Name == "Release")
            {
                var cur = Read(ctx, p, sem.Name);
                var n = args.Count == 1 ? Expr(p, args[0].Expression, ctx) : "1";
                p.Env[sem.Name] = $"{Tla.Paren(cur)} + {Tla.Paren(n)}";
                p.Touched = true;
                return false;
            }
            if (ms.Name == "Wait")
            {
                p.Push(new AcquireItem(inv, sem.Name, true, $"`{inv}`"));
                return false;
            }
        }
        if ((ct == "System.Diagnostics.Debug" || ct == "System.Diagnostics.Trace") && ms.Name == "Assert")
        {
            _usesFailure = true; _globals.Add(FailVar);
            var cond = Expr(p, args[0].Expression, ctx);
            var cur = Read(ctx, p, FailVar);
            var note = args.Count > 1 && Sem.GetConstantValue(args[1].Expression).Value is string m ? ": " + m : "";
            var msg = Tla.Str($"Debug.Assert at {_spec.SourceFile}:{Line(inv)}{note}");
            p.Env[FailVar] = $"IF {cond} THEN {cur} ELSE {msg}";
            return false;
        }
        if ((ct == "System.Diagnostics.Debug" && ms.Name.StartsWith("Write")) || ct == "System.Console") return false;
        if (ct == "TlaCs.Tla" && ms.Name == "Assume") { AddCond(p, Expr(p, args[0].Expression, ctx)); return false; }
        if (SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type))
        {
            // Only stubs reach here (other model methods are inlined); a stub call that is not awaited changes nothing.
            if (ThrowsTypes(ms).Count > 0) throw new TranslationException($"{ms.Name} is marked [Throws]; await it so the checker can try both outcomes", inv);
            return false;
        }
        throw new TranslationException($"calls to {ct}.{ms.Name} are not supported in a model", inv);
    }

    string Interlocked(MethodCtx ctx, Path p, IMethodSymbol ms, InvocationExpressionSyntax inv)
    {
        var args = inv.ArgumentList.Arguments;
        var fv = FieldVarOf(args[0].Expression) ?? throw new TranslationException("Interlocked needs a model field passed by ref", args[0]);
        var cur = Read(ctx, p, fv.Name);
        p.Touched = true;
        string Arg(int i) => Expr(p, args[i].Expression, ctx);
        switch (ms.Name)
        {
            case "Increment": p.Env[fv.Name] = $"{Tla.Paren(cur)} + 1"; return p.Env[fv.Name];
            case "Decrement": p.Env[fv.Name] = $"{Tla.Paren(cur)} - 1"; return p.Env[fv.Name];
            case "Add": { var a = Arg(1); p.Env[fv.Name] = $"{Tla.Paren(cur)} + {Tla.Paren(a)}"; return p.Env[fv.Name]; }
            case "Exchange": { var a = Arg(1); p.Env[fv.Name] = a; return cur; }
            case "CompareExchange":
            {
                var value = Arg(1); var comparand = Arg(2);
                p.Env[fv.Name] = $"IF {Tla.Paren(cur)} = {Tla.Paren(comparand)} THEN {value} ELSE {cur}";
                return cur;
            }
            case "Read": return cur;
        }
        throw new TranslationException($"Interlocked.{ms.Name} is not supported", inv);
    }

    StateVar? FieldVarOf(ExpressionSyntax e)
    {
        if (e is RefExpressionSyntax r) e = r.Expression;
        return Sem.GetSymbolInfo(e).Symbol is IFieldSymbol f && _fieldVars.TryGetValue(f, out var v) ? v : null;
    }


    string Read(MethodCtx ctx, Path p, string name)
    {
        if (p.Env.TryGetValue(name, out var v))
        {
            if (!p.IsStart && v == $"{name}[c]") ReadFromStorage.Add(name);
            return v;
        }
        if (_globals.Contains(name)) return name;
        if (ctx.StoredNames.Contains(name))
        {
            var sv = ctx.StoredVars.First(x => x.Name == name);
            if (p.IsStart && !ctx.NoReset.Contains(name)) return DefaultOf(sv);
            ReadFromStorage.Add(name);
            return $"{name}[c]";
        }
        throw new TranslationException($"internal: {name} read before it was assigned in this step");
    }

    string Expr(Path p, ExpressionSyntax e, MethodCtx ctx)
    {
        if (_real && ctx != MethodCtx.Constant && OutsideValue(ctx, e)) return Fresh(ctx, p, e);
        // Names go through Name(): Roslyn gives enum members an int value, but in TLA+ they are strings.
        var cv = Sem.GetConstantValue(e);
        if (cv.HasValue && e is not (IdentifierNameSyntax or MemberAccessExpressionSyntax))
        {
            if (cv.Value is bool b) return b ? "TRUE" : "FALSE";
            if (cv.Value is int or long or short or byte) return Convert.ToString(cv.Value, System.Globalization.CultureInfo.InvariantCulture)!;
            if (cv.Value is string s) return Tla.Str(s);
        }
        switch (e)
        {
            case ParenthesizedExpressionSyntax pe: return Expr(p, pe.Expression, ctx);
            case CastExpressionSyntax ce: return Expr(p, ce.Expression, ctx);
            case LiteralExpressionSyntax lit:
                if (lit.IsKind(SyntaxKind.TrueLiteralExpression)) return "TRUE";
                if (lit.IsKind(SyntaxKind.FalseLiteralExpression)) return "FALSE";
                if (lit.IsKind(SyntaxKind.NumericLiteralExpression)) return lit.Token.ValueText;
                if (lit.IsKind(SyntaxKind.StringLiteralExpression)) return Tla.Str(lit.Token.ValueText);
                if (lit.IsKind(SyntaxKind.NullLiteralExpression))
                {
                    if (Sem.GetTypeInfo(lit).ConvertedType?.SpecialType == SpecialType.System_String || _real) return TlaType.Null;
                    throw new TranslationException("null is supported only for strings", lit);
                }
                break;
            case InterpolatedStringExpressionSyntax:
                throw new TranslationException(StringsAreLabels, e);
            case BaseObjectCreationExpressionSyntax or CollectionExpressionSyntax when CollectionValue(p, e, ctx) is { } cv2:
                return cv2;
            case IdentifierNameSyntax or MemberAccessExpressionSyntax:
                return Name(p, e, ctx);
            case PrefixUnaryExpressionSyntax pu:
            {
                var o = Expr(p, pu.Operand, ctx);
                if (pu.IsKind(SyntaxKind.LogicalNotExpression)) return Negate(o);
                if (pu.IsKind(SyntaxKind.UnaryMinusExpression)) return "-" + Tla.Paren(o);
                if (pu.IsKind(SyntaxKind.UnaryPlusExpression)) return o;
                break;
            }
            case IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } } isNull:
                return $"{Tla.Paren(Expr(p, isNull.Expression, ctx))} = {TlaType.Null}";
            case IsPatternExpressionSyntax { Pattern: UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } } } notNull:
                return $"{Tla.Paren(Expr(p, notNull.Expression, ctx))} # {TlaType.Null}";
            case BinaryExpressionSyntax be:
            {
                string? op = be.Kind() switch
                {
                    SyntaxKind.LogicalAndExpression => "/\\",
                    SyntaxKind.LogicalOrExpression => "\\/",
                    SyntaxKind.EqualsExpression => "=",
                    SyntaxKind.NotEqualsExpression => "#",
                    SyntaxKind.LessThanExpression => "<",
                    SyntaxKind.LessThanOrEqualExpression => "<=",
                    SyntaxKind.GreaterThanExpression => ">",
                    SyntaxKind.GreaterThanOrEqualExpression => ">=",
                    SyntaxKind.AddExpression => "+",
                    SyntaxKind.SubtractExpression => "-",
                    SyntaxKind.MultiplyExpression => "*",
                    SyntaxKind.DivideExpression => "\\div",
                    SyntaxKind.ModuloExpression => "%",
                    SyntaxKind.BitwiseAndExpression when IsBool(be.Left) => "/\\",
                    SyntaxKind.BitwiseOrExpression when IsBool(be.Left) => "\\/",
                    SyntaxKind.ExclusiveOrExpression when IsBool(be.Left) => "#",
                    _ => null,
                };
                if (op is null) break;
                if (be.IsKind(SyntaxKind.AddExpression) && (IsString(be.Left) || IsString(be.Right)))
                    throw new TranslationException(StringsAreLabels, be);
                var l = Expr(p, be.Left, ctx);
                var r = Expr(p, be.Right, ctx);
                return $"{Tla.Paren(l)} {op} {Tla.Paren(r)}";
            }
            case ConditionalExpressionSyntax c:
                return $"IF {Expr(p, c.Condition, ctx)} THEN {Expr(p, c.WhenTrue, ctx)} ELSE {Expr(p, c.WhenFalse, ctx)}";
            case ElementAccessExpressionSyntax ea:
            {
                if (IsString(ea.Expression)) throw new TranslationException(StringsAreLabels, ea);
                if (CollectionElement(p, ea, ctx) is { } el) return el;
                var arr = Expr(p, ea.Expression, ctx);
                var idx = Expr(p, ea.ArgumentList.Arguments[0].Expression, ctx);
                return $"{Tla.Paren(arr)}[{PlusOne(idx)}]";
            }
            case InvocationExpressionSyntax inv:
                return Call(p, inv, ctx);
            case AwaitExpressionSyntax:
                throw new TranslationException("await is supported only as a statement or as the value of a local or assignment, such as var x = await LoadAsync();", e);
        }
        throw new TranslationException($"this expression is not supported in a model: {e}", e);
    }

    bool IsBool(ExpressionSyntax e) => Sem.GetTypeInfo(e).Type?.SpecialType == SpecialType.System_Boolean;
    bool IsString(ExpressionSyntax e) => Sem.GetTypeInfo(e).Type?.SpecialType == SpecialType.System_String;

    const string StringsAreLabels = "strings in a model are labels: compare them with == or != and use them as keys; joining, slicing and formatting strings are not supported";

    string Name(Path p, ExpressionSyntax e, MethodCtx ctx)
    {
        var sym = Sem.GetSymbolInfo(e).Symbol;
        foreach (var sub in ctx.Substitutions)
            if (sym is not null && sub.TryGetValue(sym, out var s)) return s;
        switch (sym)
        {
            case IFieldSymbol f when f.ContainingType.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum:
                return Tla.Str(f.Name);
            case IFieldSymbol f when f.IsConst:
                return Expr(p, (ExpressionSyntax)((VariableDeclaratorSyntax)f.DeclaringSyntaxReferences[0].GetSyntax()).Initializer!.Value, ctx);
            case IFieldSymbol f when _fieldVars.TryGetValue(f, out var fv0) && fv0.Kind == VarKind.Channel:
                throw new TranslationException($"use {f.Name}.Reader.Count, ReadAsync, TryRead or {f.Name}.Writer.WriteAsync, TryWrite; other channel members are not supported yet", e);
            case IFieldSymbol f when _fieldVars.TryGetValue(f, out var fv):
                p.Touched = true;
                if (ctx == MethodCtx.Constant) return fv.Name;
                return Read(ctx, p, fv.Name);
            case ILocalSymbol or IParameterSymbol:
                if (ctx == MethodCtx.Constant) throw new TranslationException("invariants cannot read locals", e);
                if (sym is ILocalSymbol kvs && ctx.KvLocals.ContainsKey(kvs))
                    throw new TranslationException("use kv.Key and kv.Value", e);
                if (sym is ILocalSymbol { Type: var lt } && IsException(lt))
                    throw new TranslationException("exception objects cannot be used in a model; catch the type without using the variable", e);
                return Read(ctx, p, LocalName(ctx, p, sym, e));
            case IPropertySymbol { Name: "Length" } when e is MemberAccessExpressionSyntax ma:
            {
                var arr = FieldVarOf(ma.Expression);
                if (arr?.Type.Kind == TypeKind.Array) return arr.Type.Length.ToString();
                break;
            }
            case IPropertySymbol { Name: "Count" } when e is MemberAccessExpressionSyntax kvc && kvc.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Keys" or "Values" } kvm && CollOf(kvm.Expression) is not null:
                return CountOf(TypeKind.Dict, Expr(p, kvm.Expression, ctx));
            case IPropertySymbol { Name: "Count" } when e is MemberAccessExpressionSyntax ccm && CollOf(ccm.Expression) is { } cc:
                return CountOf(KindOf(cc), Expr(p, ccm.Expression, ctx));
            case IPropertySymbol { Name: "Key" or "Value" } kp when e is MemberAccessExpressionSyntax kvp && Sem.GetSymbolInfo(kvp.Expression).Symbol is ILocalSymbol kvl && ctx.KvLocals.TryGetValue(kvl, out var kvv):
            {
                var key = Read(ctx, p, kvv.Key);
                return kp.Name == "Key" ? key : $"{Read(ctx, p, kvv.Snap)}[{key}]";
            }
            case IPropertySymbol { Name: "Length" } when e is MemberAccessExpressionSyntax sl && IsString(sl.Expression):
                throw new TranslationException(StringsAreLabels, e);
            case IPropertySymbol { Name: "Count" } when e is MemberAccessExpressionSyntax cma && ChannelOf(cma.Expression, "Reader") is { } ch:
                p.Touched = true;
                return $"Len({(ctx == MethodCtx.Constant ? ch.Name : Read(ctx, p, ch.Name))})";
            case IPropertySymbol { Name: "CurrentCount" } when e is MemberAccessExpressionSyntax ma2 && FieldVarOf(ma2.Expression) is { Kind: VarKind.Semaphore } sv:
                p.Touched = true;
                return ctx == MethodCtx.Constant ? sv.Name : Read(ctx, p, sv.Name);
        }
        throw new TranslationException($"{e} is not a model field, local or constant", e);
    }

    string Call(Path p, InvocationExpressionSyntax inv, MethodCtx ctx)
    {
        var ms = MethodOf(inv) as IMethodSymbol ?? throw new TranslationException("cannot resolve this call", inv);
        var ct = ms.ContainingType?.ToDisplayString() ?? "";
        var args = inv.ArgumentList.Arguments;
        if (ct == "System.Threading.Interlocked")
        {
            if (ctx == MethodCtx.Constant) throw new TranslationException("invariants must not change state", inv);
            return Interlocked(ctx, p, ms, inv);
        }
        if (CollectionCall(ctx, p, inv) is { } cres)
        {
            if (cres == "") throw new TranslationException($"{ms.Name} has no value", inv);
            return cres;
        }
        if (ms.Name == "Equals" && (ms.ContainingType?.SpecialType == SpecialType.System_String))
        {
            var (a, b) = ms.IsStatic ? (args[0].Expression, args[1].Expression) : (((MemberAccessExpressionSyntax)inv.Expression).Expression, args[0].Expression);
            if (args.Count > (ms.IsStatic ? 2 : 1)) throw new TranslationException("string comparison options are not supported", inv);
            return $"{Tla.Paren(Expr(p, a, ctx))} = {Tla.Paren(Expr(p, b, ctx))}";
        }
        if (ct == "string" && ms.Name == "IsNullOrEmpty")
        {
            var a = Expr(p, args[0].Expression, ctx);
            return $"{Tla.Paren(a)} \\in {{{TlaType.Null}, \"\"}}";
        }
        if (ct == "string" || ms.ContainingType?.SpecialType == SpecialType.System_String) throw new TranslationException(StringsAreLabels, inv);
        if (ct == "System.Math" && (ms.Name == "Min" || ms.Name == "Max") && args.Count == 2)
        {
            var a = Expr(p, args[0].Expression, ctx); var b = Expr(p, args[1].Expression, ctx);
            var cmp = ms.Name == "Min" ? "<=" : ">=";
            return $"IF {Tla.Paren(a)} {cmp} {Tla.Paren(b)} THEN {a} ELSE {b}";
        }
        if (ct == "System.Math" && ms.Name == "Abs" && args.Count == 1)
        {
            var a = Expr(p, args[0].Expression, ctx);
            return $"IF {Tla.Paren(a)} < 0 THEN -{Tla.Paren(a)} ELSE {a}";
        }
        if (SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type) && !HasAttr(ms, "StubAttribute"))
        {
            var decl = ms.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax;
            var body = decl is null ? null : SingleExpression(decl);
            if (body is null) throw new TranslationException($"{ms.Name} can be used in an expression only if it is a single expression, such as bool Full() => count == max;", inv);
            var sub = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
            for (int i = 0; i < ms.Parameters.Length; i++) sub[ms.Parameters[i]] = Tla.Paren(Expr(p, args[i].Expression, ctx));
            ctx.Substitutions.Push(sub);
            try { return Expr(p, body, ctx); }
            finally { ctx.Substitutions.Pop(); }
        }
        throw new TranslationException($"calls to {ct}.{ms.Name} are not supported in an expression", inv);
    }


    TlaAction BuildAction(MethodCtx ctx, SegmentResult seg)
    {
        var a = new TlaAction
        {
            Name = seg.ActionName,
            Method = ctx.Sym!.Name,
            Kind = seg.Kind,
            PerCaller = ctx.PerCaller,
            PcGuard = seg.PcGuard,
            Line = seg.Line,
            Description = seg.Description,
            Fair = HasAttr(ctx.Sym!, "FairAttribute"),
            PcVar = seg.PcVar,
            ExtraGuards = seg.ExtraGuards,
        };
        a.Params.AddRange(seg.Params);
        foreach (var (k, v) in seg.Invented) a.Invented[k] = v;
        bool branch = seg.PcVar != "pc";
        var seen = new HashSet<string>();
        foreach (var end in seg.Endings)
        {
            var d = new Disjunct();
            d.Conds.AddRange(end.Path.Conds);
            foreach (var g in _globals)
                if (end.Path.Env.TryGetValue(g, out var v) && v != g) d.Updates[g] = v;
            if (ctx.PerCaller)
            {
                // The caller's own position: pc, or this branch's variable (which ends as done or thrown:<type>).
                var from = seg.PcGuard ?? "idle";
                var to = end.NextPc;
                if (branch && to == "idle") to = end.Thrown is not null ? "thrown:" + end.Thrown : "done";
                bool callEnds = !branch && to == "idle";
                foreach (var sv in ctx.StoredVars)
                {
                    if (sv.Name == seg.PcVar) continue;
                    var initial = seg.IsStart && !ctx.NoReset.Contains(sv.Name) ? DefaultOf(sv) : $"{sv.Name}[c]";
                    var final = end.Path.Env.TryGetValue(sv.Name, out var fv) ? fv : initial;
                    if (callEnds && !ctx.NoReset.Contains(sv.Name)) final = DefaultOf(sv);
                    if (final != initial) d.Updates[sv.Name] = $"[{sv.Name} EXCEPT ![c] = {final}]";
                }
                if (to != from) d.Updates[seg.PcVar] = $"[{seg.PcVar} EXCEPT ![c] = {Tla.Str(to)}]";
                if (branch && to != from && (to == "done" || to.StartsWith("thrown:")) && ctx.AnyWon.TryGetValue(seg.PcVar, out var aw))
                    d.Updates[aw.Won] = $"[{aw.Won} EXCEPT ![c] = IF {aw.Won}[c] = 0 THEN {aw.Index} ELSE {aw.Won}[c]]";
            }
        var key = string.Join("|", d.Conds) + "=>" + string.Join("|", d.Updates.OrderBy(k => k.Key).Select(k => k.Key + ":" + k.Value));
            if (seen.Add(key)) a.Disjuncts.Add(d);
        }
        // A path that changes nothing is a stutter step, which [Next]_vars allows anyway; leave it out for readability.
        var moving = a.Disjuncts.Where(d => d.Updates.Count > 0).ToList();
        if (moving.Count > 0 && moving.Count < a.Disjuncts.Count) { a.Disjuncts.Clear(); a.Disjuncts.AddRange(moving); }
        if (_real) PruneReal(a);
        return a;
    }
}

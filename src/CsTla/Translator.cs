using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CsTla.Tool;

/// <summary>
/// Turns a [TlaModel] class into a <see cref="SpecModel"/>. Each public method becomes one or more actions:
/// async methods are cut at every await, and each segment is executed symbolically so that every path through it
/// becomes one disjunct with its conditions and the new value of each variable it changes.
/// </summary>
public sealed class Translator
{
    // ---- inputs -------------------------------------------------------------------------------------------
    readonly ModelLoader.Loaded _l;
    readonly INamedTypeSymbol _type;
    readonly bool _storeAll;
    readonly HashSet<string> _storedSet;
    SemanticModel Sem => _l.Semantic;

    // ---- outputs ------------------------------------------------------------------------------------------
    readonly SpecModel _spec;
    /// <summary>Locals whose value was read from a previous segment (pass 1 fills it; pass 2 stores only these).</summary>
    public HashSet<string> ReadFromStorage { get; } = new();

    // ---- state --------------------------------------------------------------------------------------------
    readonly Dictionary<ISymbol, StateVar> _fieldVars = new(SymbolEqualityComparer.Default);
    readonly HashSet<string> _globals = new();
    bool _usesFailure;
    const string FailVar = "failedAt";
    const int MaxUnroll = 16;

    Translator(ModelLoader.Loaded l, bool storeAll, HashSet<string> storedSet)
    {
        _l = l;
        _type = l.Semantic.GetDeclaredSymbol(l.ModelClass)!;
        _storeAll = storeAll;
        _storedSet = storedSet;
        var attr = _type.GetAttributes().First(a => a.AttributeClass?.Name == "TlaModelAttribute");
        int callers = 2; bool shared = false;
        foreach (var (k, v) in attr.NamedArguments)
        {
            if (k == "Callers") callers = (int)v.Value!;
            if (k == "Interleave") shared = (int)v.Value! == 1;
        }
        if (callers < 1 || callers > 8) throw new TranslationException("Callers must be between 1 and 8", l.ModelClass.Identifier.GetLocation());
        _spec = new SpecModel
        {
            ModuleName = l.ModelClass.Identifier.Text,
            SourceFile = System.IO.Path.GetFileName(l.File),
            Callers = callers,
            SharedAccess = shared,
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

    // ===================================================================================================== build

    SpecModel Build()
    {
        CollectFields();
        var methods = _l.ModelClass.Members.OfType<MethodDeclarationSyntax>().ToList();
        var actionMethods = methods.Where(IsAction).ToList();
        bool anyPerCaller = actionMethods.Any(m => IsPerCaller(Sym(m)));

        var methodResults = new List<(MethodCtx Ctx, List<SegmentResult> Segs)>();
        foreach (var m in actionMethods)
        {
            var ctx = new MethodCtx(Sym(m), m, IsPerCaller(Sym(m)));
            methodResults.Add((ctx, TranslateMethod(ctx)));
        }

        // Variables: fields first, then locals and temps, then the failure flag and the program counter.
        foreach (var (ctx, _) in methodResults) _spec.Vars.AddRange(ctx.StoredVars);
        if (_usesFailure)
        {
            _spec.Vars.Add(new StateVar { Name = FailVar, CsName = "failure", Type = TlaType.Str, Kind = VarKind.Failure, Init = Tla.Str("none"), Comment = "where a Debug.Assert or throw fired, or \"none\"" });
            _spec.Invariants.Insert(0, new NamedExpr("NoFailures", $"{FailVar} = {Tla.Str("none")}", "no Debug.Assert fails and nothing is thrown", 0));
        }
        if (anyPerCaller)
            _spec.Vars.Add(new StateVar { Name = "pc", CsName = "pc", Type = TlaType.Str, Kind = VarKind.Pc, PerCaller = true, Init = "[c \\in Callers |-> \"idle\"]", Comment = "where each caller is: \"idle\" or the step it waits at" });

        foreach (var (ctx, segs) in methodResults)
            foreach (var seg in segs)
                _spec.Actions.Add(BuildAction(ctx, seg));

        CollectInvariants(methods);
        return _spec;
    }

    IMethodSymbol Sym(MethodDeclarationSyntax m) => Sem.GetDeclaredSymbol(m)!;

    bool IsAction(MethodDeclarationSyntax m)
    {
        var s = Sym(m);
        return s.DeclaredAccessibility == Accessibility.Public && !s.IsStatic && !HasAttr(s, "StubAttribute") && !IsPropertyMethod(s);
    }

    bool IsPropertyMethod(IMethodSymbol s) => new[] { "InvariantAttribute", "AlwaysAttribute", "EventuallyAttribute", "LeadsToAttribute" }.Any(a => HasAttr(s, a));

    bool IsPerCaller(IMethodSymbol s) => s.IsAsync || _spec.SharedAccess;

    static bool HasAttr(ISymbol s, string name) => s.GetAttributes().Any(a => a.AttributeClass?.Name == name);
    static AttributeData? Attr(ISymbol s, string name) => s.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == name);

    int Line(SyntaxNode n) => n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    // ==================================================================================================== fields

    void CollectFields()
    {
        foreach (var fd in _l.ModelClass.Members.OfType<FieldDeclarationSyntax>())
        {
            foreach (var v in fd.Declaration.Variables)
            {
                var f = (IFieldSymbol)Sem.GetDeclaredSymbol(v)!;
                if (f.IsConst) continue;
                var name = Tla.Ident(f.Name);
                var t = f.Type;
                if (t.Name == "SemaphoreSlim")
                {
                    int initial = 1;
                    if (v.Initializer?.Value is BaseObjectCreationExpressionSyntax oc && oc.ArgumentList?.Arguments.Count > 0)
                        initial = ConstInt(oc.ArgumentList.Arguments[0].Expression);
                    else if (v.Initializer is null) throw new TranslationException("a SemaphoreSlim field needs an initializer such as new SemaphoreSlim(1)", v);
                    AddField(f, new StateVar { Name = name, CsName = f.Name, Type = TlaType.Int, Kind = VarKind.Semaphore, Init = initial.ToString(), Comment = "SemaphoreSlim " + f.Name + ": free slots" });
                    continue;
                }
                if (t.SpecialType == SpecialType.System_Object)
                {
                    // A lock object. Under AtAwait a lock body runs inside one step anyway, so it needs no variable.
                    if (_spec.SharedAccess)
                        AddField(f, new StateVar { Name = name, CsName = f.Name, Type = TlaType.Int, Kind = VarKind.Lock, Init = "0", Comment = "lock (" + f.Name + "): the caller holding it, or 0" });
                    continue;
                }
                var tt = TypeOf(t, v);
                string init;
                if (v.Initializer is null) init = tt.Default;
                else init = FieldInit(v.Initializer.Value, tt);
                if (tt.Kind == TypeKind.Array && v.Initializer is not null) tt = tt with { Length = ArrayLength(v.Initializer.Value) };
                if (tt.Kind == TypeKind.Array && v.Initializer is null) throw new TranslationException("an array field needs an initializer with a fixed length, such as new int[3]", v);
                if (tt.Kind == TypeKind.Array && init == "") init = tt.Default;
                (int, int)? range = null;
                var ra = Attr(f, "RangeAttribute");
                if (ra is not null)
                {
                    range = ((int)ra.ConstructorArguments[0].Value!, (int)ra.ConstructorArguments[1].Value!);
                    _spec.Constraints.Add($"{name} \\in {range.Value.Item1}..{range.Value.Item2}");
                }
                AddField(f, new StateVar { Name = name, CsName = f.Name, Type = tt, Kind = VarKind.Field, Init = init, Comment = $"{t.ToDisplayString()} {f.Name}", Range = range });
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
        }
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
        throw new TranslationException($"type {t.ToDisplayString()} is not supported in a model; use int, bool, an enum or a fixed-size array of those", where);
    }

    int ConstInt(ExpressionSyntax e)
    {
        var c = Sem.GetConstantValue(e);
        if (c.HasValue && c.Value is int i) return i;
        throw new TranslationException("expected a constant int", e);
    }

    string FieldInit(ExpressionSyntax e, TlaType t)
    {
        if (t.Kind == TypeKind.Array)
        {
            var items = ArrayItems(e);
            if (items is null) return ""; // new T[n]: default elements
            return "<<" + string.Join(", ", items.Select(x => ConstExpr(x, t.Elem!))) + ">>";
        }
        return ConstExpr(e, t);
    }

    string ConstExpr(ExpressionSyntax e, TlaType t)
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

    // ============================================================================================ invariants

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

    // =============================================================================================== methods

    sealed class MethodCtx
    {
        public static readonly MethodCtx Constant = new();
        public IMethodSymbol? Sym { get; }
        public MethodDeclarationSyntax? Decl { get; }
        public string Name { get; } = "";
        public bool PerCaller { get; }
        public Dictionary<ISymbol, string> LocalNames { get; } = new(SymbolEqualityComparer.Default);
        public List<StateVar> StoredVars { get; } = new();
        public HashSet<string> StoredNames { get; } = new();
        public Dictionary<(SyntaxNode, string), LabelRec> Labels { get; } = new();
        public Queue<LabelRec> Pending { get; } = new();
        public Dictionary<string, int> Counters { get; } = new();
        /// <summary>Inlined helper parameters: symbol to the argument's expression.</summary>
        public Stack<Dictionary<ISymbol, string>> Substitutions { get; } = new();
        public List<ActionParam> StartParams { get; } = new();
        public Dictionary<SyntaxNode, string> Temps { get; } = new();
        public Dictionary<string, string> Writes { get; } = new();

        MethodCtx() { }
        public MethodCtx(IMethodSymbol sym, MethodDeclarationSyntax decl, bool perCaller)
        {
            Sym = sym; Decl = decl; Name = Tla.Ident(sym.Name); PerCaller = perCaller;
        }
        public int Next(string tag) { Counters.TryGetValue(tag, out var n); Counters[tag] = ++n; return n; }
    }

    sealed class LabelRec
    {
        public required string Name { get; init; }
        public required ImmutableStack<Frame> Frames { get; init; }
        public required int Line { get; init; }
        public required string Text { get; init; }
        public required string Tag { get; init; }
        public string? ResultVar { get; init; }
        public ActionParam? ResultParam { get; init; }
    }

    sealed record SegmentResult(string ActionName, ActionKind Kind, string? PcGuard, bool IsStart, List<ActionParam> Params, List<Ending> Endings, int Line, string Description);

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
            var dom = ParamDomain(p, m);
            var pname = Tla.Ident(p.Name);
            prms.Add(new ActionParam(pname, dom));
            var local = LocalName(ctx, p, m);
            start.Env[local] = pname;
        }
        start.Frames = ImmutableStack<Frame>.Empty.Push(new Frame(bodyItems, 0));
        var endings = Run(ctx, start);
        string startName = ctx.PerCaller ? $"{ctx.Name}_start" : ctx.Name;
        var paramText = string.Join(", ", s.Parameters.Select(p => p.Name));
        results.Add(new SegmentResult(startName, ctx.PerCaller ? ActionKind.Start : ActionKind.Sync, ctx.PerCaller ? "idle" : null, true, prms, endings, Line(m), $"{s.Name}({paramText})"));

        while (ctx.Pending.Count > 0)
        {
            var lab = ctx.Pending.Dequeue();
            var p = new Path(isStart: false) { Frames = lab.Frames };
            var lp = new List<ActionParam> { new("c", "Callers") };
            if (lab.ResultParam is not null)
            {
                lp.Add(lab.ResultParam);
                p.Env[lab.ResultVar!] = lab.ResultParam.Name;
            }
            var ends = Run(ctx, p);
            var kind = lab.Tag == "await" ? ActionKind.Resume : ActionKind.Step;
            var actionName = lab.Tag == "await" ? lab.Name.Replace("_await", "_resume") : lab.Name;
            var desc = lab.Tag == "await" ? $"{s.Name} resumes after `{lab.Text}`" : $"{s.Name} continues at {lab.Text}";
            results.Add(new SegmentResult(actionName, kind, lab.Name, false, lp, ends, lab.Line, desc));
        }
        foreach (var lab in ctx.Labels.Values.OrderBy(l => l.Name))
            _spec.Labels.Add(new LabelInfo { Name = lab.Name, Method = s.Name, Line = lab.Line, Text = lab.Text, Writes = ctx.Writes.GetValueOrDefault(lab.Name) is { } w ? _spec.Vars.First(v => v.Name == w).CsName : null });
        return results;
    }

    string ParamDomain(IParameterSymbol p, SyntaxNode where)
    {
        var dom = DomainFromAttrs(p, p.Type, where);
        if (dom is not null) return dom;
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
        return null;
    }

    static string ConstantToTla(TypedConstant v, ITypeSymbol target)
    {
        if (v.Value is bool b) return b ? "TRUE" : "FALSE";
        if (target.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum || v.Type?.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum)
        {
            var enumType = target.TypeKind == Microsoft.CodeAnalysis.TypeKind.Enum ? target : v.Type!;
            var member = enumType.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => f.HasConstantValue && Equals(f.ConstantValue, v.Value));
            if (member is not null) return Tla.Str(member.Name);
        }
        return Convert.ToString(v.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "0";
    }

    /// <summary>The TLA+ name for a local or parameter, registering it as a per-caller variable when it must survive a step.</summary>
    string LocalName(MethodCtx ctx, ISymbol sym, SyntaxNode where)
    {
        if (ctx.LocalNames.TryGetValue(sym, out var n)) return n;
        n = Tla.Ident(ctx.Name + "_" + sym.Name);
        ctx.LocalNames[sym] = n;
        if (ctx.PerCaller && (_storeAll || _storedSet.Contains(n)))
        {
            var t = sym switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => throw new InvalidOperationException() };
            var tt = TypeOf(t, where);
            if (tt.Kind == TypeKind.Array) throw new TranslationException("array locals are not supported; use a field", where);
            StoreVar(ctx, new StateVar { Name = n, CsName = sym.Name, Type = tt, Kind = VarKind.Local, PerCaller = true, Method = ctx.Sym!.Name, Init = $"[c \\in Callers |-> {tt.Default}]", Comment = $"local {sym.Name} of {ctx.Sym!.Name}, per caller" });
        }
        return n;
    }

    string TempVar(MethodCtx ctx, TlaType t, string what)
    {
        var n = $"{ctx.Name}_tmp{ctx.Next("tmp")}";
        StoreVar(ctx, new StateVar { Name = n, CsName = what, Type = t, Kind = VarKind.Temp, PerCaller = true, Method = ctx.Sym!.Name, Init = $"[c \\in Callers |-> {t.Default}]", Comment = $"value read by {what} before its write, per caller" });
        return n;
    }

    static void StoreVar(MethodCtx ctx, StateVar v)
    {
        if (ctx.StoredNames.Add(v.Name)) ctx.StoredVars.Add(v);
    }

    // ============================================================================================ execution

    abstract record Item(SyntaxNode Node);
    sealed record StmtItem(StatementSyntax Stmt) : Item(Stmt);
    sealed record ExprItem(ExpressionSyntax Expr) : Item(Expr);
    sealed record SynthItem(SyntaxNode Node, Action<Path> Run) : Item(Node);
    sealed record AcquireItem(SyntaxNode Node, string Var, bool IsSemaphore, string Text) : Item(Node);
    sealed record ReleaseItem(SyntaxNode Node, string Var, bool IsSemaphore) : Item(Node);
    sealed record ForCheckItem(ForStatementSyntax For) : Item(For);
    sealed record FinallyItem(BlockSyntax Block) : Item(Block);

    sealed record Frame(IReadOnlyList<Item> Items, int Index);

    sealed class Path
    {
        public bool IsStart { get; }
        public List<string> Conds { get; private set; } = new();
        public Dictionary<string, string> Env { get; private set; } = new();
        public ImmutableStack<Frame> Frames { get; set; } = ImmutableStack<Frame>.Empty;
        public bool AtStart { get; set; } = true;
        public bool Touched { get; set; }
        public Dictionary<SyntaxNode, int> Loops { get; private set; } = new();
        public Path(bool isStart) { IsStart = isStart; }
        public Path Clone() => new(IsStart)
        {
            Conds = new(Conds), Env = new(Env), Frames = Frames, AtStart = AtStart, Touched = Touched, Loops = new(Loops),
        };
        public void Push(params Item[] items) => Frames = Frames.Push(new Frame(items, 0));
        public void Push(IReadOnlyList<Item> items) => Frames = Frames.Push(new Frame(items, 0));
    }

    sealed record Ending(Path Path, string NextPc);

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
        string? resultVar = null, ActionParam? resultParam = null, int line = 0)
    {
        if (!ctx.PerCaller) throw new TranslationException($"{ctx.Sym!.Name} runs as one atomic step, so it cannot wait here; make it async", node);
        if (!ctx.Labels.TryGetValue((node, tag), out var lab))
        {
            lab = new LabelRec
            {
                Name = $"{ctx.Name}_{tag}{ctx.Next(tag)}",
                Frames = frames, Line = line > 0 ? line : Line(node), Text = text, Tag = tag,
                ResultVar = resultVar, ResultParam = resultParam,
            };
            ctx.Labels[(node, tag)] = lab;
            ctx.Pending.Enqueue(lab);
        }
        done.Add(new Ending(p, lab.Name));
    }

    void Exec(MethodCtx ctx, Path p, Item item, List<Path> outs, List<Ending> done)
    {
        bool wasStart = p.AtStart;
        switch (item)
        {
            case AcquireItem acq:
                if (!wasStart)
                {
                    EndAt(ctx, p, acq.Node, acq.IsSemaphore ? "wait" : "lock", p.Frames.Push(new Frame(new Item[] { acq }, 0)), acq.Text, done);
                    return;
                }
                var cur = Read(ctx, p, acq.Var);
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
                if (ExprStatement(ctx, p, ei.Expr, ei.Expr, done)) return;
                p.AtStart = false;
                AfterSimple(ctx, p, ei.Expr, outs, done);
                return;
            case FinallyItem fin:
                p.Push(fin.Block.Statements.Select(x => (Item)new StmtItem(x)).ToList());
                outs.Add(p);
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
                if (ExprStatement(ctx, p, es.Expression, s, done)) return;
                p.AtStart = false;
                AfterSimple(ctx, p, s, outs, done);
                return;
            case LocalDeclarationStatementSyntax ld:
                foreach (var v in ld.Declaration.Variables)
                {
                    var sym = Sem.GetDeclaredSymbol(v)!;
                    var name = LocalName(ctx, sym, v);
                    var init = v.Initializer?.Value;
                    if (init is AwaitExpressionSyntax aw)
                    {
                        if (ld.Declaration.Variables.Count > 1) throw new TranslationException("declare an awaited local on its own line", ld);
                        Await(ctx, p, aw, name, ((ILocalSymbol)sym).Type, done);
                        return;
                    }
                    p.Env[name] = init is null ? TypeOf(((ILocalSymbol)sym).Type, v).Default : Expr(p, init, ctx);
                }
                p.AtStart = false;
                AfterSimple(ctx, p, s, outs, done);
                return;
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
            case ReturnStatementSyntax:
                Unwind(p, outs, done);
                return;
            case ThrowStatementSyntax th:
                Fail(p, th, Tla.Str($"throw at {_spec.SourceFile}:{Line(th)}"));
                Unwind(p, outs, done);
                return;
            case TryStatementSyntax ts:
                if (ts.Catches.Count > 0) throw new TranslationException("try/catch is not supported yet; try/finally is", ts);
                if (ts.Finally is null) { p.Push(new StmtItem(ts.Block)); outs.Add(p); return; }
                p.Push(new StmtItem(ts.Block), new FinallyItem(ts.Finally.Block));
                outs.Add(p);
                return;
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
                        var name = LocalName(ctx, sym, v);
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
        if (!ctx.Labels.TryGetValue((node, tag + ":" + key), out var lab))
        {
            lab = new LabelRec { Name = $"{ctx.Name}_{tag}{ctx.Next(tag)}", Frames = frames, Line = line > 0 ? line : Line(node), Text = text, Tag = tag };
            ctx.Labels[(node, tag + ":" + key)] = lab;
            ctx.Pending.Enqueue(lab);
        }
        done.Add(new Ending(p, lab.Name));
    }

    void Loop(MethodCtx ctx, Path p, SyntaxNode node, ExpressionSyntax? condition, Func<Item[]> body, List<Path> outs, List<Ending> done)
    {
        p.Loops.TryGetValue(node, out var n);
        if (n >= MaxUnroll) throw new TranslationException($"this loop runs more than {MaxUnroll} times in one step; put an await in it or give it a small constant bound", node);
        p.Loops[node] = n + 1;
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

    /// <summary>On return or throw: run the pending finally blocks and lock releases, innermost first, then end the call.</summary>
    static void Unwind(Path p, List<Path> outs, List<Ending> done)
    {
        var pending = new List<Item>();
        foreach (var f in p.Frames)
            for (int i = f.Index; i < f.Items.Count; i++)
                if (f.Items[i] is FinallyItem or ReleaseItem) pending.Add(f.Items[i]);
        if (pending.Count == 0) { done.Add(new Ending(p, "idle")); return; }
        p.Frames = ImmutableStack<Frame>.Empty.Push(new Frame(pending, 0));
        outs.Add(p);
    }

    // ================================================================================ expression statements

    /// <summary>Runs an expression statement. Returns true when it ended the step itself (an await or a split write).</summary>
    bool ExprStatement(MethodCtx ctx, Path p, ExpressionSyntax e, SyntaxNode stmt, List<Ending> done)
    {
        switch (e)
        {
            case AwaitExpressionSyntax aw:
                Await(ctx, p, aw, null, null, done);
                return true;
            case AssignmentExpressionSyntax asg:
            {
                if (asg.Right is AwaitExpressionSyntax raw)
                {
                    if (!asg.IsKind(SyntaxKind.SimpleAssignmentExpression)) throw new TranslationException("use a plain = with an awaited value", asg);
                    var (tv, ttype) = AwaitTarget(ctx, asg.Left);
                    Await(ctx, p, raw, tv, ttype, done);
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
                return CallStatement(ctx, p, inv, done);
            default:
                throw new TranslationException($"this kind of statement is not supported in a model: {e.Kind()}", e);
        }
    }

    (string Var, ITypeSymbol Type) AwaitTarget(MethodCtx ctx, ExpressionSyntax left)
    {
        var sym = Sem.GetSymbolInfo(left).Symbol;
        if (sym is ILocalSymbol l) return (LocalName(ctx, l, left), l.Type);
        if (sym is IFieldSymbol f && _fieldVars.TryGetValue(f, out var fv) && fv.Kind == VarKind.Field) return (fv.Name, f.Type);
        throw new TranslationException("an awaited value can go into a local or a model field", left);
    }

    /// <summary>Assigns to a field, local or array element. Under shared access, a field write that depends on a field read is split in two steps.</summary>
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
        else if (sym is ILocalSymbol or IParameterSymbol) varName = LocalName(ctx, sym, target);
        else throw new TranslationException("can only assign to model fields, locals and array elements", target);
        if (index is not null && !isField) throw new TranslationException("array locals are not supported", target);

        bool touchedBefore = p.Touched;
        p.Touched = false;
        string rhsExpr = rhs is null ? "1" : Expr(p, rhs, ctx);
        bool rhsReadsField = p.Touched;
        p.Touched = touchedBefore || isField || rhsReadsField;

        string Element(string whole) => index is null ? whole : $"{Tla.Paren(whole)}[{PlusOne(index)}]";
        string Compose(string current, string value) => op is null ? value : $"{Tla.Paren(current)} {op} {Tla.Paren(value)}";
        string Store(string whole, string value) => index is null ? value : $"[{whole} EXCEPT ![{PlusOne(index)}] = {value}]";

        if (isField && _spec.SharedAccess && ctx.PerCaller && (op is not null || rhsReadsField))
        {
            // Step 1 reads (and computes) into a temp; step 2 writes. Another caller can run in between: a lost update.
            var ft = _spec.Vars.First(v => v.Name == varName).Type;
            if (!ctx.Temps.TryGetValue(stmt, out var tmp))
                ctx.Temps[stmt] = tmp = TempVar(ctx, index is null ? ft : ft.Elem!, stmt.ToString().Trim().TrimEnd(';'));
            var current = Element(Read(ctx, p, varName));
            p.Env[tmp] = Compose(current, rhsExpr);
            var write = new SynthItem(stmt, q =>
            {
                q.Env[varName] = Store(Read(ctx, q, varName), Read(ctx, q, tmp));
                q.Touched = true;
            });
            p.AtStart = false;
            EndAt(ctx, p, stmt, "write", p.Frames.Push(new Frame(new Item[] { write }, 0)), $"the write in `{stmt.ToString().Trim()}`", done);
            ctx.Writes[ctx.Labels[(stmt, "write")].Name] = varName;
            return true;
        }
        var cur = Read(ctx, p, varName);
        p.Env[varName] = Store(cur, Compose(Element(cur), rhsExpr));
        return false;
    }

    static string PlusOne(string index) => int.TryParse(index, out var i) ? (i + 1).ToString() : $"{Tla.Paren(index)} + 1";

    void Await(MethodCtx ctx, Path p, AwaitExpressionSyntax aw, string? targetVar, ITypeSymbol? targetType, List<Ending> done)
    {
        var e = aw.Expression;
        // Unwrap .ConfigureAwait(...)
        if (e is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "ConfigureAwait" } cam }) e = cam.Expression;
        var text = "await " + e.ToString();
        p.AtStart = false;
        if (e is InvocationExpressionSyntax inv && Sem.GetSymbolInfo(inv).Symbol is IMethodSymbol ms)
        {
            if (ms.ContainingType?.Name == "Task" && (ms.Name == "Yield" || ms.Name == "Delay"))
            {
                if (targetVar is not null) throw new TranslationException($"Task.{ms.Name} has no result", aw);
                EndAt(ctx, p, aw, "await", p.Frames, text, done);
                return;
            }
            if (ms.Name == "WaitAsync" && inv.Expression is MemberAccessExpressionSyntax wma && FieldVarOf(wma.Expression) is { Kind: VarKind.Semaphore } sem)
            {
                var acquire = new AcquireItem(aw, sem.Name, true, $"`{text}`");
                EndAt(ctx, p, aw, "await", p.Frames.Push(new Frame(new Item[] { acquire }, 0)), text, done);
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
                    var baseName = _spec.Vars.Any(v => v.Name == targetVar) ? targetVar + "Result" : targetVar.Substring(ctx.Name.Length + 1);
                    if (_spec.Vars.Any(v => v.Name == baseName) || _globals.Contains(baseName)) baseName += "Result";
                    rp = new ActionParam(Tla.Ident(baseName), dom);
                }
                EndAt(ctx, p, aw, "await", p.Frames, text, done, targetVar, rp);
                return;
            }
            if (SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type))
                throw new TranslationException($"awaiting another model method ({ms.Name}) is not supported yet; mark outside calls [Stub] or inline the code", aw);
        }
        if (e is MemberAccessExpressionSyntax { Name.Identifier.Text: "CompletedTask" })
        {
            EndAt(ctx, p, aw, "await", p.Frames, text, done);
            return;
        }
        throw new TranslationException("only awaits on [Stub] methods, Task.Yield, Task.Delay and SemaphoreSlim.WaitAsync are supported", aw);
    }

    bool CallStatement(MethodCtx ctx, Path p, InvocationExpressionSyntax inv, List<Ending> done)
    {
        var ms = Sem.GetSymbolInfo(inv).Symbol as IMethodSymbol
            ?? throw new TranslationException("cannot resolve this call", inv);
        var ct = ms.ContainingType?.ToDisplayString() ?? "";
        var args = inv.ArgumentList.Arguments;
        if (ct == "System.Threading.Interlocked") { Interlocked(ctx, p, ms, inv); return false; }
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
        if (ct == "CsTla.Tla" && ms.Name == "Assume") { AddCond(p, Expr(p, args[0].Expression, ctx)); return false; }
        if (SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type))
        {
            if (HasAttr(ms, "StubAttribute")) return false; // an outside call with no effect on the model
            var decl = ms.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as MethodDeclarationSyntax
                ?? throw new TranslationException($"cannot find {ms.Name}", inv);
            if (ms.IsAsync) throw new TranslationException($"call {ms.Name} with await, and mark it [Stub] if it is an outside call", inv);
            if (decl.DescendantNodes().OfType<ReturnStatementSyntax>().Any() && SingleExpression(decl) is null)
                throw new TranslationException($"{ms.Name} can be inlined only if it has no return statements", inv);
            // Inline the helper: bind its parameters, then run its body as part of this step.
            for (int i = 0; i < ms.Parameters.Length; i++)
            {
                var pn = LocalName(ctx, ms.Parameters[i], inv);
                p.Env[pn] = i < args.Count ? Expr(p, args[i].Expression, ctx) : "0";
            }
            if (decl.Body is not null) p.Push(decl.Body.Statements.Select(x => (Item)new StmtItem(x)).ToList());
            else if (decl.ExpressionBody is not null) p.Push(new ExprItem(decl.ExpressionBody.Expression));
            return false;
        }
        throw new TranslationException($"calls to {ct}.{ms.Name} are not supported in a model", inv);
    }

    /// <summary>Interlocked operations update a field atomically and return a value.</summary>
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

    // ============================================================================================ expressions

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
            if (p.IsStart) return sv.Type.Default;
            ReadFromStorage.Add(name);
            return $"{name}[c]";
        }
        if (_storeAll) return "0";
        throw new TranslationException($"internal: {name} read before it was assigned in this step");
    }

    string Expr(Path p, ExpressionSyntax e, MethodCtx ctx)
    {
        var cv = Sem.GetConstantValue(e);
        if (cv.HasValue && e is not IdentifierNameSyntax { } && e is not MemberAccessExpressionSyntax)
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
                break;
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
                var l = Expr(p, be.Left, ctx);
                var r = Expr(p, be.Right, ctx);
                return $"{Tla.Paren(l)} {op} {Tla.Paren(r)}";
            }
            case ConditionalExpressionSyntax c:
                return $"IF {Expr(p, c.Condition, ctx)} THEN {Expr(p, c.WhenTrue, ctx)} ELSE {Expr(p, c.WhenFalse, ctx)}";
            case ElementAccessExpressionSyntax ea:
            {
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
            case IFieldSymbol f when _fieldVars.TryGetValue(f, out var fv):
                p.Touched = true;
                if (ctx == MethodCtx.Constant) return fv.Name;
                return Read(ctx, p, fv.Name);
            case ILocalSymbol or IParameterSymbol:
                if (ctx == MethodCtx.Constant) throw new TranslationException("invariants cannot read locals", e);
                return Read(ctx, p, LocalName(ctx, sym, e));
            case IPropertySymbol { Name: "Length" } when e is MemberAccessExpressionSyntax ma:
            {
                var arr = FieldVarOf(ma.Expression);
                if (arr?.Type.Kind == TypeKind.Array) return arr.Type.Length.ToString();
                break;
            }
            case IPropertySymbol { Name: "CurrentCount" } when e is MemberAccessExpressionSyntax ma2 && FieldVarOf(ma2.Expression) is { Kind: VarKind.Semaphore } sv:
                p.Touched = true;
                return ctx == MethodCtx.Constant ? sv.Name : Read(ctx, p, sv.Name);
        }
        throw new TranslationException($"{e} is not a model field, local or constant", e);
    }

    string Call(Path p, InvocationExpressionSyntax inv, MethodCtx ctx)
    {
        var ms = Sem.GetSymbolInfo(inv).Symbol as IMethodSymbol ?? throw new TranslationException("cannot resolve this call", inv);
        var ct = ms.ContainingType?.ToDisplayString() ?? "";
        var args = inv.ArgumentList.Arguments;
        if (ct == "System.Threading.Interlocked")
        {
            if (ctx == MethodCtx.Constant) throw new TranslationException("invariants must not change state", inv);
            return Interlocked(ctx, p, ms, inv);
        }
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

    // ============================================================================================== actions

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
        };
        a.Params.AddRange(seg.Params);
        var seen = new HashSet<string>();
        foreach (var end in seg.Endings)
        {
            var d = new Disjunct();
            d.Conds.AddRange(end.Path.Conds);
            foreach (var g in _globals)
                if (end.Path.Env.TryGetValue(g, out var v) && v != g) d.Updates[g] = v;
            if (ctx.PerCaller)
            {
                foreach (var sv in ctx.StoredVars)
                {
                    var initial = seg.IsStart ? sv.Type.Default : $"{sv.Name}[c]";
                    var final = end.Path.Env.TryGetValue(sv.Name, out var fv) ? fv : initial;
                    if (end.NextPc == "idle") final = sv.Type.Default;
                    if (final != initial) d.Updates[sv.Name] = $"[{sv.Name} EXCEPT ![c] = {final}]";
                }
                var from = seg.PcGuard ?? "idle";
                if (end.NextPc != from) d.Updates["pc"] = $"[pc EXCEPT ![c] = {Tla.Str(end.NextPc)}]";
            }
            var key = string.Join("|", d.Conds) + "=>" + string.Join("|", d.Updates.OrderBy(k => k.Key).Select(k => k.Key + ":" + k.Value));
            if (seen.Add(key)) a.Disjuncts.Add(d);
        }
        // A path that changes nothing is a stutter step, which [Next]_vars allows anyway; leave it out for readability.
        var moving = a.Disjuncts.Where(d => d.Updates.Count > 0).ToList();
        if (moving.Count > 0 && moving.Count < a.Disjuncts.Count) { a.Disjuncts.Clear(); a.Disjuncts.AddRange(moving); }
        return a;
    }
}

using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TlaCs.Tool;

/// <summary>
/// Checking a class from the user's own code, with no model file. What tla-cs can see (the class's fields,
/// collections, semaphores and its own methods) is translated as usual. What it cannot see (services, loggers,
/// objects from other libraries) is outside the class: an await on it pauses and gives a made-up value, a call
/// on it that is not awaited is ignored, and a value read from it is made up from a small set. Every such choice
/// is listed with the result, and each made-up value is marked in a failure's trace.
/// </summary>
public sealed partial class Translator
{
    const int MaxRecursion = 2;
    const int RealIntMin = -3, RealIntMax = 6;
    const int OutsideItems = 2;
    readonly HashSet<ISymbol> _outsideFields = new(SymbolEqualityComparer.Default);
    readonly List<(string Kind, string Text)> _notes = new();
    readonly Dictionary<string, TlaType> _labels = new();

    static readonly HashSet<string> KnownStatics = new()
    {
        "Task", "ValueTask", "Math", "Interlocked", "Debug", "Trace", "Console", "Tla", "String", "Channel", "SemaphoreSlim", "Volatile",
    };

    /// <summary>The method a call names. In a real class some argument types are unknown, so Roslyn may only offer a single candidate; take it.</summary>
    ISymbol? MethodOf(InvocationExpressionSyntax inv)
    {
        var info = Sem.GetSymbolInfo(inv);
        if (info.Symbol is not null || !_real) return info.Symbol;
        if (info.CandidateSymbols.Length == 1) return info.CandidateSymbols[0];
        // Several overloads of one method, such as Task.Delay(int, token) and Task.Delay(TimeSpan, token), when an
        // argument's type is unknown: keep those that take this many arguments and agree on every argument that is known.
        var args = inv.ArgumentList.Arguments;
        var fits = info.CandidateSymbols.OfType<IMethodSymbol>()
            .Where(m => m.Parameters.Length == args.Count && args.Select((a, i) => Sem.GetTypeInfo(a.Expression).Type is not { TypeKind: not Microsoft.CodeAnalysis.TypeKind.Error } t
                || Sem.Compilation.ClassifyConversion(t, m.Parameters[i].Type).IsImplicit).All(ok => ok))
            .ToList();
        return fits.Count > 0 && fits.All(f => f.Name == fits[0].Name && SymbolEqualityComparer.Default.Equals(f.ContainingType, fits[0].ContainingType)) ? fits[0] : null;
    }

    readonly Dictionary<ISymbol, bool> _irrelevant = new(SymbolEqualityComparer.Default);

    /// <summary>
    /// A local or parameter whose value only feeds logging, messages or calls outside the class: what it holds cannot
    /// change what the class does, so it is not tracked (which keeps the state space small).
    /// </summary>
    bool Irrelevant(ISymbol s)
    {
        if (!_real || s is not (ILocalSymbol or IParameterSymbol)) return false;
        if (_irrelevant.TryGetValue(s, out var known)) return known;
        var type = TypeOfSymbol(s);
        if (type is not null && type.Kind is not (TypeKind.Label or TypeKind.Str or TypeKind.Int or TypeKind.Bool)) return _irrelevant[s] = false;
        if (s is IParameterSymbol { IsParams: true } or IParameterSymbol { RefKind: not RefKind.None } or ILocalSymbol { RefKind: not RefKind.None }) return _irrelevant[s] = false;
        var body = s.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax().FirstAncestorOrSelf<MemberDeclarationSyntax>();
        if (body is null) return _irrelevant[s] = false;
        _irrelevant[s] = true; // a recursive call passing it along does not make it matter
        bool result = body.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(id => id.Identifier.Text == s.Name && SymbolEqualityComparer.Default.Equals(Sem.GetSymbolInfo(id).Symbol, s))
            .All(UseIrrelevant);
        return _irrelevant[s] = result;
    }

    bool UseIrrelevant(ExpressionSyntax x)
    {
        if (x.Ancestors().TakeWhile(a => a is not MemberDeclarationSyntax).Any(a => a is LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax))
            return true;
        switch (x.Parent)
        {
            case ParenthesizedExpressionSyntax or CastExpressionSyntax:
                return UseIrrelevant((ExpressionSyntax)x.Parent);
            case InterpolationSyntax:
                return true;
            case ConditionalAccessExpressionSyntax ca when ca.Expression == x:
                return CollOf(x) is null;
            case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax inv } list } arg:
            {
                if (!arg.RefKindKeyword.IsKind(SyntaxKind.None)) return false;
                if (InlineTarget(inv) is { } ms)
                {
                    int i = arg.NameColon is { } nc ? ms.Parameters.IndexOf(ms.Parameters.FirstOrDefault(q => q.Name == nc.Name.Identifier.Text)!) : list.Arguments.IndexOf(arg);
                    return i >= 0 && i < ms.Parameters.Length && !ms.Parameters[i].IsParams && Irrelevant(ms.Parameters[i]);
                }
                return OutsideCall(inv);
            }
            case ArgumentSyntax { Parent: ArgumentListSyntax { Parent: BaseObjectCreationExpressionSyntax oc } }:
            {
                var t = Sem.GetTypeInfo(oc).Type;
                return CollOf(t) is null && t?.Name != "SemaphoreSlim" && !(t is not null && IsException(t));
            }
            case BinaryExpressionSyntax be when be.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.LessThanExpression
                or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression:
            {
                // A comparison tla-cs makes up as a whole: against a member of a type it cannot see, or an ordering of
                // values it cannot see.
                var other = be.Left == x ? be.Right : be.Left;
                bool ordering = !be.IsKind(SyntaxKind.EqualsExpression) && !be.IsKind(SyntaxKind.NotEqualsExpression);
                if (ordering && TypeOf(Sem.GetTypeInfo(x).Type ?? Sem.Compilation.ObjectType, x).Kind == TypeKind.Label) return true;
                return other.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any(m => Sem.GetSymbolInfo(m.Expression).Symbol is ITypeSymbol ts
                    && !SymbolEqualityComparer.Default.Equals(ts, _type) && !KnownStatics.Contains(ts.Name) && ts.TypeKind != Microsoft.CodeAnalysis.TypeKind.Enum);
            }
            case MemberAccessExpressionSyntax ma when ma.Expression == x:
                if (ma.Parent is InvocationExpressionSyntax inv2 && inv2.Expression == ma) return OutsideCall(inv2);
                return UseIrrelevant(ma);
            default:
                return false;
        }
    }

    /// <summary>A call whose result tla-cs makes up as a whole, so its arguments and receiver change nothing.</summary>
    bool OutsideCall(InvocationExpressionSyntax inv)
    {
        if (InlineTarget(inv) is not null) return false;
        if (inv.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }) return true;
        if (inv.Expression is MemberAccessExpressionSyntax ma)
        {
            if (CollOf(ma.Expression) is not null) return false;
            var rs = Sem.GetSymbolInfo(ma.Expression).Symbol;
            if (rs is IFieldSymbol f && _fieldVars.ContainsKey(f)) return false;
            if (rs is ITypeSymbol ts && (SymbolEqualityComparer.Default.Equals(ts, _type) || KnownStatics.Contains(ts.Name))) return false;
            if (Sem.GetTypeInfo(ma.Expression).Type is { } rt && (rt.Name is "SemaphoreSlim" or "Channel" or "ChannelReader" or "ChannelWriter" || IsTaskType(rt))) return false;
            return true;
        }
        return MethodOf(inv) is IMethodSymbol m && !SymbolEqualityComparer.Default.Equals(m.ContainingType, _type);
    }

    static ITypeSymbol? TypeOfSymbolRaw(ISymbol s) => s switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => null };

    /// <summary>
    /// Code of the class that tla-cs never runs: lambdas passed to calls (other than a collection's own) and local
    /// functions, when they use the class's fields or methods. The report lists them, so a pass is not read as covering them.
    /// </summary>
    void NoteUnchecked()
    {
        bool UsesClass(SyntaxNode n) => n.DescendantNodes().OfType<SimpleNameSyntax>().Any(x =>
            Sem.GetSymbolInfo(x).Symbol is { } sym && SymbolEqualityComparer.Default.Equals(sym.ContainingType, _type) && sym is IFieldSymbol or IMethodSymbol or IPropertySymbol);
        foreach (var m in _l.ModelClass.Members.OfType<MethodDeclarationSyntax>())
        {
            foreach (var fn in m.DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>())
            {
                if (fn.Parent is not ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax inv } }) continue;
                if (inv.Expression is MemberAccessExpressionSyntax ma && CollOf(ma.Expression) is not null) continue;
                if (UsesClass(fn)) Note("lambdas", $"the lambda passed to `{Short(inv.Expression)}` in {m.Identifier.Text} (line {Line(fn)})");
            }
            foreach (var lf in m.DescendantNodes().OfType<LocalFunctionStatementSyntax>())
                if (UsesClass(lf)) Note("lambdas", $"the local function {lf.Identifier.Text} in {m.Identifier.Text} (line {Line(lf)})");
        }
    }

    static bool IsCancel(ITypeSymbol t) => t.Name is "OperationCanceledException" or "TaskCanceledException";

    void Note(string kind, string text)
    {
        if (!_notes.Contains((kind, text))) _notes.Add((kind, text));
    }

    void Skip(MethodDeclarationSyntax m, string reason, Location? at)
    {
        var line = (at ?? m.Identifier.GetLocation()).GetLineSpan().StartLinePosition.Line + 1;
        Note("skipped", $"{m.Identifier.Text} (line {line}): {reason}");
    }

    bool IsRealEntry(MethodDeclarationSyntax m, IMethodSymbol s)
    {
        if (s.IsStatic && !_type.IsStatic || s.IsAbstract || s.IsExtern || m.Body is null && m.ExpressionBody is null) return false;
        if (s.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)) return false;
        if (_l.Methods is not null) return _l.Methods.Contains(s.Name);
        return true;
    }

    /// <summary>A type tla-cs cannot follow: its values are one of two made-up labels, such as AgentId1 and AgentId2.</summary>
    TlaType LabelType(ITypeSymbol t)
    {
        if (t is INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } n) t = n.TypeArguments[0];
        var name = t is IArrayTypeSymbol at ? at.ElementType.Name + "Array" : t.Name.Length > 0 ? t.Name : "Value";
        if (!_labels.TryGetValue(name, out var lt))
        {
            lt = new TlaType(TypeKind.Label, EnumName: null, Members: Enumerable.Range(1, 2).Select(i => $"{name}{i}").ToList());
            _labels[name] = lt;
            Note("types", name);
        }
        return lt;
    }

    /// <summary>The values a parameter, or a value from outside the class, can take when nothing says.</summary>
    string DefaultDomain(ITypeSymbol? t, SyntaxNode where, string? what)
    {
        if (t is INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } n) t = n.TypeArguments[0];
        switch (t?.SpecialType)
        {
            case SpecialType.System_Boolean: return "BOOLEAN";
            case SpecialType.System_Int32: case SpecialType.System_Int64: case SpecialType.System_Int16: case SpecialType.System_Byte:
            case SpecialType.System_UInt32: case SpecialType.System_UInt16: case SpecialType.System_SByte:
                Note("bounds", "ints that come from parameters or outside the class are 0 or 1");
                return "0..1";
            case SpecialType.System_String:
                Note("bounds", "strings that come from parameters or outside the class are \"a\" or \"b\"");
                return "{\"a\", \"b\"}";
        }
        if (t is null) return "{" + string.Join(", ", LabelType(Sem.Compilation.ObjectType).Members!.Select(Tla.Str)) + "}";
        var tt = TypeOf(t, where);
        if (tt.Kind is TypeKind.Enum or TypeKind.Label) return "{" + string.Join(", ", tt.Members!.Select(Tla.Str)) + "}";
        throw new TranslationException($"tla-cs cannot make up values of type {t.ToDisplayString()}{(what is null ? "" : " for " + what)}", where);
    }

    /// <summary>A made-up value for an expression outside the class, as a parameter of the step it is read in.</summary>
    string Fresh(MethodCtx ctx, Path p, ExpressionSyntax e)
    {
        if (MemberOfLabel(ctx, p, e) is { } member) return member;
        var type = Known(e, Sem.GetTypeInfo(e).ConvertedType ?? Sem.GetTypeInfo(e).Type);
        var name = FreshFor(ctx, p, e, "", type, $"`{Short(e)}`");
        if (e is InvocationExpressionSyntax inv)
            foreach (var a in inv.ArgumentList.Arguments.Where(a => a.RefKindKeyword.IsKind(SyntaxKind.OutKeyword)))
            {
                var target = OutTarget(ctx, p, a);
                if (target is not null) p.Env[target] = FreshFor(ctx, p, a, "out", Sem.GetTypeInfo(a.Expression).Type, $"the out value of `{Short(e)}`");
            }
        return name;
    }

    /// <summary>
    /// x.Prop where x is a value of a type tla-cs cannot see: the same object gives the same value every time, so the
    /// value is looked up in a table made up once at the start, one entry per made-up object.
    /// </summary>
    string? MemberOfLabel(MethodCtx ctx, Path p, ExpressionSyntax e)
    {
        if (e is not MemberAccessExpressionSyntax ma || ma.Parent is InvocationExpressionSyntax) return null;
        var rs = Sem.GetSymbolInfo(ma.Expression).Symbol;
        if (rs is not (ILocalSymbol or IParameterSymbol) || rs is ILocalSymbol l && ctx.OutsideLocals.Contains(l)) return null;
        if (TypeOfSymbol(rs) is not { Kind: TypeKind.Label } owner || TypeOfSymbolRaw(rs)?.Name == "CancellationToken") return null;
        if (Sem.GetSymbolInfo(ma).Symbol is IMethodSymbol) return null;
        var type = Known(ma, Sem.GetTypeInfo(ma).Type);
        var ownerName = owner.Members![0][..^1];
        var member = ma.Name.Identifier.Text;
        var name = Tla.Ident($"made_{ownerName}_{member}");
        if (!_globals.Contains(name))
        {
            var keys = "{" + string.Join(", ", owner.Members.Select(Tla.Str).Append(TlaType.Null)) + "}";
            var domain = DefaultDomain(type, ma, null);
            var valueType = TypeOf(type ?? Sem.Compilation.ObjectType, ma);
            _globals.Add(name);
            _spec.Vars.Add(new StateVar
            {
                Name = name, CsName = $"made-up {member} of each {ownerName}", Kind = VarKind.Field,
                Type = new TlaType(TypeKind.Dict, Key: owner, Elem: valueType), Init = $"\\in [{keys} -> {domain}]",
                Comment = $"made up: the {member} of each {ownerName}, fixed from the start",
            });
            Note("outside", $"`.{member}` of each {ownerName} is made up once and stays the same");
        }
        return $"{name}[{Read(ctx, p, LocalName(ctx, p, rs, ma.Expression))}]";
    }

    /// <summary>
    /// A type Roslyn could not work out (it lives in a project tla-cs did not read) is taken from where the value goes:
    /// the parameter it is passed to, such as the key of a dictionary lookup, so made-up values can match the class's own.
    /// </summary>
    ITypeSymbol? Known(ExpressionSyntax e, ITypeSymbol? type)
    {
        static bool Named(ITypeSymbol? t) => t is not null && (t.TypeKind != Microsoft.CodeAnalysis.TypeKind.Error || t.Name.Length > 0);
        if (Named(type)) return type;
        // Or from where it is stored: a local with a declared type, or the target of an assignment.
        var up = e.Parent is AwaitExpressionSyntax aw ? aw : e;
        if (up.Parent is EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax vd } && Sem.GetDeclaredSymbol(vd) is ILocalSymbol dl && Named(dl.Type))
            return dl.Type;
        if (up.Parent is AssignmentExpressionSyntax asg && asg.Right == up && Sem.GetTypeInfo(asg.Left).Type is { } lt && Named(lt))
            return lt;
        // A condition, or an operand of !, && or ||, can only be a bool.
        if (e.Parent is IfStatementSyntax ifs && ifs.Condition == e || e.Parent is WhileStatementSyntax ws && ws.Condition == e
            || e.Parent is ConditionalExpressionSyntax ce && ce.Condition == e || e.Parent is PrefixUnaryExpressionSyntax pu && pu.IsKind(SyntaxKind.LogicalNotExpression)
            || e.Parent is BinaryExpressionSyntax be && (be.IsKind(SyntaxKind.LogicalAndExpression) || be.IsKind(SyntaxKind.LogicalOrExpression)))
            return Sem.Compilation.GetSpecialType(SpecialType.System_Boolean);
        if (e.Parent is ArgumentSyntax { Parent: ArgumentListSyntax { Parent: InvocationExpressionSyntax inv } list } arg
            && MethodOf(inv) is IMethodSymbol ms)
        {
            int i = list.Arguments.IndexOf(arg);
            if (i >= 0 && i < ms.Parameters.Length && Named(ms.Parameters[i].Type)) return ms.Parameters[i].Type;
        }
        if (e.Parent is BracketedArgumentListSyntax { Parent: ElementAccessExpressionSyntax ea } && Sem.GetTypeInfo(ea.Expression).Type is INamedTypeSymbol { TypeArguments.Length: > 0 } nt
            && Named(nt.TypeArguments[0]))
            return nt.TypeArguments[0];
        return type;
    }

    string FreshFor(MethodCtx ctx, Path p, SyntaxNode node, string tag, ITypeSymbol? type, string text, bool listed = true)
    {
        var key = $"{node.SpanStart}:{node.Span.Length}:{tag}@{p.CurScope}#{string.Join(",", p.Loops.Values)}";
        if (ctx.FreshKeys.TryGetValue(key, out var name)) return name;
        var domain = DefaultDomain(type, node, null);
        name = $"made{ctx.Fresh.Count + 1}";
        ctx.Fresh.Add(new ActionParam(name, domain));
        ctx.FreshKeys[key] = name;
        ctx.Invented[name] = text;
        if (listed) Note("outside", $"{text} gives any {TypeName(type)}");
        return name;
    }

    static string TypeName(ITypeSymbol? t) => t switch
    {
        null => "value",
        INamedTypeSymbol { Name: "Nullable", TypeArguments.Length: 1 } n => n.TypeArguments[0].Name,
        { SpecialType: SpecialType.System_Boolean } => "bool",
        { SpecialType: SpecialType.System_Int32 } => "int",
        { SpecialType: SpecialType.System_String } => "string",
        _ => t.Name.Length > 0 ? t.Name : "value",
    };

    bool IsOutsideField(ISymbol? s) => s is IFieldSymbol f && (_outsideFields.Contains(f) || !f.IsConst && !_fieldVars.ContainsKey(f) && SymbolEqualityComparer.Default.Equals(f.ContainingType, _type) && f.Type.SpecialType != SpecialType.System_Object && f.Type.Name != "Lock")
        || s is IPropertySymbol ps && SymbolEqualityComparer.Default.Equals(ps.ContainingType, _type)
        || s is IEventSymbol;

    bool ModelReceiver(ExpressionSyntax e)
    {
        while (e is MemberAccessExpressionSyntax { Name.Identifier.Text: "Reader" or "Writer" or "Keys" or "Values" } m) e = m.Expression;
        if (CollOf(e) is not null) return true;
        return Sem.GetSymbolInfo(e).Symbol is IFieldSymbol f && _fieldVars.TryGetValue(f, out var v) && v.Kind is VarKind.Semaphore or VarKind.Channel or VarKind.Field;
    }

    /// <summary>True for an expression whose value comes from outside the class: a member of an object tla-cs cannot see, a call on one, a new object of another library's type.</summary>
    bool Outside(MethodCtx ctx, ExpressionSyntax e)
    {
        if (Sem.GetConstantValue(e).HasValue) return false;
        switch (e)
        {
            case ParenthesizedExpressionSyntax pe: return Outside(ctx, pe.Expression);
            case CastExpressionSyntax ce: return Outside(ctx, ce.Expression);
            case InterpolatedStringExpressionSyntax:
            case ConditionalAccessExpressionSyntax:
                return true;
            case ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax or CollectionExpressionSyntax:
                return CollOf(Sem.GetTypeInfo(e).ConvertedType) is null;
            case BaseObjectCreationExpressionSyntax oc:
            {
                var t = Sem.GetTypeInfo(oc).Type;
                return CollOf(t) is null && t?.Name != "SemaphoreSlim" && !(t is not null && IsException(t));
            }
            case IdentifierNameSyntax id:
            {
                var s = Sem.GetSymbolInfo(id).Symbol;
                // A token's state comes from whoever cancels it, outside the class; only waits model cancelling.
                if (s is ILocalSymbol or IParameterSymbol && TypeOfSymbolRaw(s)?.Name == "CancellationToken") return true;
                return s is ILocalSymbol l && ctx.OutsideLocals.Contains(l) || IsOutsideField(s);
            }
            case MemberAccessExpressionSyntax ma:
            {
                var s = Sem.GetSymbolInfo(ma).Symbol;
                if (s is IFieldSymbol { ContainingType.TypeKind: Microsoft.CodeAnalysis.TypeKind.Enum }) return false;
                if (ma.Expression is ThisExpressionSyntax or BaseExpressionSyntax) return IsOutsideField(s);
                if (ModelReceiver(ma.Expression)) return false;
                var rs = Sem.GetSymbolInfo(ma.Expression).Symbol;
                if (rs is ITypeSymbol ts) return !SymbolEqualityComparer.Default.Equals(ts, _type) && !KnownStatics.Contains(ts.Name);
                if (rs is ILocalSymbol rl && ctx.OutsideLocals.Contains(rl)) return true;
                if (rs is ILocalSymbol or IParameterSymbol && TypeOfSymbol(rs) is { Kind: TypeKind.Label }) return true;
                if (rs is ILocalSymbol or IParameterSymbol && TypeOfSymbol(rs)?.Kind is TypeKind.Str) return false;
                if (IsOutsideField(rs)) return true;
                return Outside(ctx, ma.Expression) || rs is null;
            }
            case InvocationExpressionSyntax inv:
            {
                if (inv.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" }) return false;
                if (InlineTarget(inv) is not null) return false;
                var ms = MethodOf(inv) as IMethodSymbol;
                if (inv.Expression is MemberAccessExpressionSyntax ima)
                {
                    if (ModelReceiver(ima.Expression)) return false;
                    var rs = Sem.GetSymbolInfo(ima.Expression).Symbol;
                    if (rs is ITypeSymbol ts && KnownStatics.Contains(ts.Name)) return false;
                    if (ms?.ContainingType?.SpecialType == SpecialType.System_String) return false;
                    if (ms is not null && SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type)) return false;
                    return true;
                }
                // A delegate held in a field, parameter or local, or a method tla-cs cannot resolve.
                return ms is null || ms.MethodKind == MethodKind.DelegateInvoke || !SymbolEqualityComparer.Default.Equals(ms.ContainingType, _type);
            }
            case ElementAccessExpressionSyntax ea:
                return CollOf(ea.Expression) is null && Sem.GetTypeInfo(ea.Expression).Type is not IArrayTypeSymbol;
        }
        return false;
    }

    TlaType? TypeOfSymbol(ISymbol s)
    {
        var t = s switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, IFieldSymbol f => f.Type, _ => null };
        if (t is null) return null;
        try { return TypeOf(t, _l.ModelClass); } catch (TranslationException) { return null; }
    }

    bool ContainsOutside(MethodCtx ctx, ExpressionSyntax e) =>
        e.DescendantNodesAndSelf(n => n is not (LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)).OfType<ExpressionSyntax>().Any(x => Outside(ctx, x));

    static readonly HashSet<string> Mutators = new()
    {
        "Add", "Remove", "TryAdd", "TryRemove", "Clear", "Enqueue", "Dequeue", "TryDequeue", "Insert", "RemoveAt", "GetOrAdd", "AddOrUpdate", "TryUpdate", "Release",
    };

    /// <summary>True when evaluating the expression changes something: an assignment, an out argument, a collection change, a call to the class's own methods.</summary>
    bool HasEffects(ExpressionSyntax e) =>
        e.DescendantNodesAndSelf(n => n is not (LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)).Any(n => n switch
        {
            AssignmentExpressionSyntax or DeclarationExpressionSyntax => true,
            PostfixUnaryExpressionSyntax or PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression } => n is not PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression },
            ArgumentSyntax a => !a.RefKindKeyword.IsKind(SyntaxKind.None),
            InvocationExpressionSyntax inv => InlineTarget(inv) is not null
                || inv.Expression is MemberAccessExpressionSyntax ma && (Mutators.Contains(ma.Name.Identifier.Text) && ModelReceiver(ma.Expression) || Sem.GetSymbolInfo(ma.Expression).Symbol is ITypeSymbol { Name: "Interlocked" }),
            _ => false,
        });

    /// <summary>
    /// A value tla-cs makes up: an expression from outside the class, or a comparison or sum that reads one
    /// (comparing two made-up values says nothing, so the whole comparison is made up instead).
    /// </summary>
    bool OutsideValue(MethodCtx ctx, ExpressionSyntax e)
    {
        if (Sem.GetConstantValue(e).HasValue || e is AwaitExpressionSyntax or LambdaExpressionSyntax) return false;
        if (Outside(ctx, e)) return true;
        if (e is IsPatternExpressionSyntax ip) return !HasEffects(ip.Expression) && ContainsLoose(ctx, ip.Expression);
        return e is BinaryExpressionSyntax be && !be.IsKind(SyntaxKind.LogicalAndExpression) && !be.IsKind(SyntaxKind.LogicalOrExpression)
            && !HasEffects(be) && (ContainsLoose(ctx, be.Left) || ContainsLoose(ctx, be.Right) || Ordering(be) && (IsLabelValue(be.Left) || IsLabelValue(be.Right)));
    }

    static bool Ordering(BinaryExpressionSyntax be) => be.Kind() is SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression
        or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression or SyntaxKind.AddExpression or SyntaxKind.SubtractExpression
        or SyntaxKind.MultiplyExpression or SyntaxKind.DivideExpression;

    /// <summary>A value of a type tla-cs cannot see (such as a double): it can be compared for equality but not ordered.</summary>
    bool IsLabelValue(ExpressionSyntax e) => Sem.GetTypeInfo(e).Type is { } t && !Sem.GetConstantValue(e).HasValue && TypeOf(t, e).Kind == TypeKind.Label;

    /// <summary>An outside value that is not a consistent member of a made-up object, so comparing it says nothing.</summary>
    bool ContainsLoose(MethodCtx ctx, ExpressionSyntax e) =>
        e.DescendantNodesAndSelf(n => n is not (LambdaExpressionSyntax or AnonymousMethodExpressionSyntax)).OfType<ExpressionSyntax>().Any(x => Outside(ctx, x) && !IsTableMember(ctx, x));

    bool IsTableMember(MethodCtx ctx, ExpressionSyntax e)
    {
        if (e is not MemberAccessExpressionSyntax ma || ma.Parent is InvocationExpressionSyntax) return false;
        var rs = Sem.GetSymbolInfo(ma.Expression).Symbol;
        if (rs is not (ILocalSymbol or IParameterSymbol) || rs is ILocalSymbol l && ctx.OutsideLocals.Contains(l)) return false;
        return TypeOfSymbol(rs) is { Kind: TypeKind.Label } && TypeOfSymbolRaw(rs)?.Name != "CancellationToken" && Sem.GetSymbolInfo(ma).Symbol is not IMethodSymbol;
    }

    bool OutsideTarget(MethodCtx ctx, ExpressionSyntax left) => left switch
    {
        IdentifierNameSyntax id => IsOutsideField(Sem.GetSymbolInfo(id).Symbol),
        MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } ma => IsOutsideField(Sem.GetSymbolInfo(ma).Symbol),
        MemberAccessExpressionSyntax ma => Outside(ctx, ma.Expression) || Sem.GetSymbolInfo(ma.Expression).Symbol is ISymbol s && TypeOfSymbol(s) is { Kind: TypeKind.Label },
        ElementAccessExpressionSyntax ea => CollOf(ea.Expression) is null && Sem.GetTypeInfo(ea.Expression).Type is not IArrayTypeSymbol,
        _ => false,
    };

    /// <summary>A statement on something outside the class (logging, an event, disposing a token source): it has no effect here.</summary>
    /// <summary>
    /// A statement that only logs, raises events or builds messages: whichever way its made-up conditions go, nothing
    /// tla-cs tracks changes, so it is passed over without forking on them (the calls are still listed as ignored).
    /// </summary>
    bool Inert(MethodCtx ctx, StatementSyntax st)
    {
        switch (st)
        {
            case BlockSyntax b: return b.Statements.All(x => Inert(ctx, x));
            case EmptyStatementSyntax: return true;
            case IfStatementSyntax ifs:
                return !HasEffects(ifs.Condition) && !ContainsAwait(ifs.Condition) && Inert(ctx, ifs.Statement) && (ifs.Else is null || Inert(ctx, ifs.Else.Statement));
            case LocalDeclarationStatementSyntax ld:
                return ld.Declaration.Variables.All(v => Sem.GetDeclaredSymbol(v) is ILocalSymbol l && Irrelevant(l) && (v.Initializer is null || !HasEffects(v.Initializer.Value) && !ContainsAwait(v.Initializer.Value)));
            case ExpressionStatementSyntax es:
                switch (es.Expression)
                {
                    case InvocationExpressionSyntax inv when OutsideCall(inv) && !inv.ArgumentList.Arguments.Any(a => !a.RefKindKeyword.IsKind(SyntaxKind.None) || HasEffects(a.Expression)):
                        Note("ignored", Short(inv.Expression));
                        return true;
                    case ConditionalAccessExpressionSyntax ca when CollOf(ca.Expression) is null && !ca.WhenNotNull.DescendantNodes().OfType<ArgumentSyntax>().Any(a => HasEffects(a.Expression)):
                        Note("ignored", Short(ca));
                        return true;
                    case AssignmentExpressionSyntax asg when asg.Left is IdentifierNameSyntax && Sem.GetSymbolInfo(asg.Left).Symbol is ILocalSymbol l && Irrelevant(l) && !HasEffects(asg.Right) && !ContainsAwait(asg.Right):
                        return true;
                }
                return false;
            default: return false;
        }
    }

    static bool ContainsAwait(SyntaxNode n) => n.DescendantNodesAndSelf().Any(x => x is AwaitExpressionSyntax);

    bool IgnoredStatement(MethodCtx ctx, Path p, ExpressionSyntax e)
    {
        switch (e)
        {
            case InvocationExpressionSyntax inv when Outside(ctx, inv):
                if (inv.ArgumentList.Arguments.Any(a => a.RefKindKeyword.IsKind(SyntaxKind.OutKeyword))) { Fresh(ctx, p, inv); return true; }
                Note("ignored", Short(inv.Expression));
                return true;
            case ConditionalAccessExpressionSyntax ca:
                Note("ignored", Short(ca));
                return true;
            case AssignmentExpressionSyntax asg when OutsideTarget(ctx, asg.Left) && asg.Right is not AwaitExpressionSyntax && !HasEffects(asg.Right):
                Note("writes", Short(asg.Left));
                return true;
            case PostfixUnaryExpressionSyntax pu when pu.Operand is { } o && OutsideTarget(ctx, o):
                Note("writes", Short(o));
                return true;
            case PrefixUnaryExpressionSyntax pr when pr.Operand is { } o2 && OutsideTarget(ctx, o2):
                Note("writes", Short(o2));
                return true;
        }
        return false;
    }

    /// <summary>An await on something outside the class: it pauses, and its result, if used, is made up.</summary>
    bool OutsideAwait(MethodCtx ctx, Path p, AwaitExpressionSyntax aw, ExpressionSyntax e, string text, string? targetVar, List<Ending> done)
    {
        if (!Outside(ctx, e) && !(e is IdentifierNameSyntax && Sem.GetSymbolInfo(e).Symbol is ILocalSymbol tl && IsTaskType(tl.Type))) return false;
        ActionParam? rp = null;
        var resultType = Known(aw, Sem.GetTypeInfo(aw).Type);
        if (targetVar is not null)
        {
            var local = targetVar[(targetVar.LastIndexOf('_') + 1)..];
            if (_spec.Vars.Any(v => v.Name == local) || _globals.Contains(local) || local is "thrown" or "c") local += "Result";
            rp = new ActionParam(Tla.Ident(local), DefaultDomain(resultType, aw, null));
            Note("outside", $"`{Short(aw)}` pauses and gives any {TypeName(resultType)}");
        }
        else Note("outside", $"`{Short(aw)}` pauses");
        EndAt(ctx, p, aw, "await", p.Frames, text, done, targetVar, rp, invented: true);
        return true;
    }

    /// <summary>foreach over something outside the class: it takes 0, 1 or 2 made-up items.</summary>
    void OutsideForEach(MethodCtx ctx, Path p, StatementSyntax node, ExpressionSyntax source, List<Path> outs)
    {
        if (node is not ForEachStatementSyntax fe) throw new TranslationException("write foreach (var x in items) over this", node);
        var sym = Sem.GetDeclaredSymbol(fe)!;
        var elem = LocalName(ctx, p, sym, fe);
        var pos = Hidden(ctx, p, node, "seen", TlaType.Int, $"how many items the foreach over `{Short(source)}` has taken");
        p.Env[pos] = "0";
        Note("bounds", $"foreach over `{Short(source)}`, which tla-cs cannot see, takes 0 to {OutsideItems} made-up items");
        p.AtStart = false;
        p.Push(new ForEachItem(node, pos, pos, null, null, "outside", elem, null, fe.Statement, OutsideItems, $"foreach (... in {Short(source)})"));
        outs.Add(p);
    }

    void MoveNextOutside(MethodCtx ctx, Path p, ForEachItem it, List<Path> outs, List<Ending> done)
    {
        p.Loops.TryGetValue(it.Node, out var count);
        p.Loops[it.Node] = ++count;
        p.AtStart = false;
        var pos = Read(ctx, p, it.Pos);
        var fe = (ForEachStatementSyntax)it.Node;
        var more = $"{pos} < {it.Max} /\\ {FreshFor(ctx, p, fe.Expression, "more", Sem.Compilation.GetSpecialType(SpecialType.System_Boolean), $"whether `{Short(fe.Expression)}` has another item")}";
        if (count <= it.Max)
        {
            var m = p.Clone();
            AddCond(m, more);
            m.Env[it.ElemVar!] = FreshFor(ctx, m, fe.Identifier.Parent!, "item", ((ILocalSymbol)Sem.GetDeclaredSymbol(fe)!).Type, $"an item of `{Short(fe.Expression)}`");
            m.Env[it.Pos] = int.TryParse(pos, out var n) ? (n + 1).ToString() : $"{pos} + 1";
            m.Push(new Item[] { new StmtItem(it.Body), it });
            Branch(ctx, m, it.Node, "then", false, outs, done);
            AddCond(p, Negate(more));
        }
        p.Env[it.Pos] = "0";
        Branch(ctx, p, it.Node, "else", false, outs, done);
    }

    /// <summary>The initial value of a field with no initializer, from a plain assignment in the constructor.</summary>
    ExpressionSyntax? CtorInit(IFieldSymbol f)
    {
        if (!_real) return null;
        var ctor = _l.ModelClass.Members.OfType<ConstructorDeclarationSyntax>().FirstOrDefault(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword));
        if (ctor is null) return null;
        var stmts = ctor.Body?.Statements.OfType<ExpressionStatementSyntax>().Select(s => s.Expression)
            ?? (ctor.ExpressionBody is { } eb ? new[] { eb.Expression } : Array.Empty<ExpressionSyntax>());
        foreach (var e in stmts)
            if (e is AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } a && SymbolEqualityComparer.Default.Equals(Sem.GetSymbolInfo(a.Left).Symbol, f))
                return a.Right;
        return null;
    }

    /// <summary>Constructor parameters stand for a fixed value while the initial state is worked out.</summary>
    Dictionary<ISymbol, string> CtorArgs()
    {
        var sub = new Dictionary<ISymbol, string>(SymbolEqualityComparer.Default);
        var ctor = _l.ModelClass.Members.OfType<ConstructorDeclarationSyntax>().FirstOrDefault(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword));
        if (ctor is null) return sub;
        foreach (var ps in ctor.ParameterList.Parameters)
        {
            var p = (IParameterSymbol)Sem.GetDeclaredSymbol(ps)!;
            string v;
            if (p.HasExplicitDefaultValue) v = p.ExplicitDefaultValue is string str ? Tla.Str(str) : ConstantValue(p.ExplicitDefaultValue);
            else v = DefaultDomain(p.Type, ps, null) switch { "BOOLEAN" => "FALSE", "0..1" => "1", var d => d.TrimStart('{').Split(',')[0].Trim().TrimEnd('}') };
            sub[p] = v;
        }
        return sub;
    }

    /// <summary>Real-class fields: the ones tla-cs can follow become state; the rest are outside the class.</summary>
    bool RealField(IFieldSymbol f, VariableDeclaratorSyntax v)
    {
        var t = f.Type;
        // A static class keeps its state in static fields, so those are tracked like instance fields elsewhere.
        if (f.IsStatic && !_type.IsStatic && !f.IsConst) { _outsideFields.Add(f); Note("fields", $"{f.Name} (static)"); return true; }
        if (t.SpecialType == SpecialType.System_Object || t.Name == "Lock") return false;
        if (t.Name is "SemaphoreSlim" || CollOf(t) is not null) return false;
        if (IsTaskType(t)) { OutsideField(f, TypeName(t)); return true; }
        if (t is INamedTypeSymbol { Name: "Channel" }) return false;
        TlaType tt;
        try { tt = TypeOf(t, v); } catch (TranslationException) { tt = LabelType(t); }
        if (tt.Kind is TypeKind.Label or TypeKind.Array || f.IsConst)
        {
            if (!f.IsConst) { _outsideFields.Add(f); Note("fields", $"{f.Name} ({TypeName(t)})"); }
            return true;
        }
        return false;
    }

    sealed class Popper(Stack<Dictionary<ISymbol, string>> stack) : IDisposable { public void Dispose() => stack.Pop(); }

    /// <summary>While a field's initial value is read from the constructor, its parameters stand for fixed values.</summary>
    IDisposable? CtorScope(ExpressionSyntax? init)
    {
        if (!_real || init is null) return null;
        var args = CtorArgs();
        foreach (var (p, v) in args)
            if (init.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(i => SymbolEqualityComparer.Default.Equals(Sem.GetSymbolInfo(i).Symbol, p)))
                Note("bounds", $"constructor argument {p.Name} is taken as {v}");
        MethodCtx.Constant.Substitutions.Push(args);
        return new Popper(MethodCtx.Constant.Substitutions);
    }

    void OutsideField(IFieldSymbol f, string why)
    {
        _outsideFields.Add(f);
        Note("fields", $"{f.Name} ({why})");
    }

    /// <summary>Drops parameters that no condition or update reads, so TLC does not try every value of an unused one.</summary>
    void PruneReal(TlaAction a)
    {
        var text = string.Join("\n", a.Disjuncts.SelectMany(d => d.Conds.Concat(d.Updates.Values)).Concat(a.ExtraGuards));
        a.Params.RemoveAll(p => p.Name != "c" && !Regex.IsMatch(text, $@"(?<![A-Za-z0-9_]){Regex.Escape(p.Name)}(?![A-Za-z0-9_])"));
        foreach (var k in a.Invented.Keys.ToList()) if (a.Params.All(p => p.Name != k)) a.Invented.Remove(k);
    }

    /// <summary>
    /// TLC tries every combination of an action's parameters, and a step through a real class can make up many values
    /// along different paths. Each group of paths that reads the same made-up values becomes its own action, so only the
    /// values a path reads are tried.
    /// </summary>
    void SplitWide()
    {
        static long Size(string domain) => domain == "BOOLEAN" ? 2 : Regex.Match(domain, @"^(-?\d+)\.\.(-?\d+)$") is { Success: true } m
            ? long.Parse(m.Groups[2].Value) - long.Parse(m.Groups[1].Value) + 1 : domain.StartsWith("{") ? domain.Count(ch => ch == ',') + 1 : 4;
        var result = new List<TlaAction>();
        foreach (var a in _spec.Actions)
        {
            long combos = a.Params.Where(p => p.Name != "c").Aggregate(1L, (acc, p) => acc * Size(p.Domain));
            if (combos <= 64 || a.Disjuncts.Count < 2) { result.Add(a); continue; }
            bool Uses(Disjunct d, string name) => d.Conds.Concat(d.Updates.Values).Any(t => Regex.IsMatch(t, $@"(?<![A-Za-z0-9_]){Regex.Escape(name)}(?![A-Za-z0-9_])"));
            var groups = a.Disjuncts.GroupBy(d => string.Join(",", a.Params.Where(p => p.Name == "c" || Uses(d, p.Name) || a.ExtraGuards.Any(g => g.Contains(p.Name))).Select(p => p.Name))).ToList();
            int n = 0;
            foreach (var g in groups)
            {
                var part = new TlaAction
                {
                    Name = $"{a.Name}_{++n}", Method = a.Method, Kind = a.Kind, PerCaller = a.PerCaller, PcGuard = a.PcGuard, Line = a.Line,
                    Description = a.Description, Fair = a.Fair, PcVar = a.PcVar, ExtraGuards = a.ExtraGuards, FairGroup = a.Name,
                };
                var keep = g.Key.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                part.Params.AddRange(a.Params.Where(p => keep.Contains(p.Name)));
                part.Disjuncts.AddRange(g);
                foreach (var (k, v) in a.Invented) if (keep.Contains(k)) part.Invented[k] = v;
                result.Add(part);
            }
        }
        _spec.Actions.Clear();
        _spec.Actions.AddRange(result);
    }

    void FinishReal(int read, int tried)
    {
        var r = _spec.Report;
        var file = System.IO.Path.GetFileName(_l.File);
        if (read == 0)
        {
            var why = string.Join("; ", _notes.Where(n => n.Kind == "skipped").Select(n => n.Text));
            if (tried == 0)
                throw new TranslationException($"{_type.Name} has no public or internal instance methods with a body to check (static, private and generic-only classes are not checked yet)", _l.ModelClass.Identifier.GetLocation());
            throw new TranslationException($"none of {_type.Name}'s public methods could be read: {why}", _l.ModelClass.Identifier.GetLocation());
        }
        r.Add($"Read {_type.Name} from {file} as it is, with no model file. {read} of {tried} public method{(tried == 1 ? "" : "s")} checked, {_spec.Callers} call{(_spec.Callers == 1 ? "" : "s")} at a time{(_spec.SharedAccess ? " on separate threads" : "")}.");
        void Section(string head, string kind, int max = 8)
        {
            var items = _notes.Where(n => n.Kind == kind).Select(n => n.Text).ToList();
            if (items.Count == 0) return;
            r.Add("  " + head);
            foreach (var i in items.Take(max)) r.Add("    - " + i);
            if (items.Count > max) r.Add($"    - and {items.Count - max} more");
        }
        Section("Skipped, so not checked:", "skipped");
        var types = _notes.Where(n => n.Kind == "types").Select(n => n.Text).ToList();
        if (types.Count > 0) r.Add($"  Types tla-cs cannot see ({string.Join(", ", types.Take(8))}{(types.Count > 8 ? ", ..." : "")}) take one of two made-up values each.");
        var fields = _notes.Where(n => n.Kind == "fields").Select(n => n.Text).ToList();
        if (fields.Count > 0) r.Add($"  Fields not tracked: {string.Join(", ", fields.Take(8))}{(fields.Count > 8 ? ", ..." : "")}.");
        Section("Made up for code outside the class:", "outside");
        var ignored = _notes.Where(n => n.Kind == "ignored").Select(n => n.Text).ToList();
        if (ignored.Count > 0) r.Add($"  Ignored calls outside the class: {string.Join(", ", ignored.Take(6).Select(x => "`" + x + "`"))}{(ignored.Count > 6 ? $" and {ignored.Count - 6} more" : "")}.");
        var writes = _notes.Where(n => n.Kind == "writes").Select(n => n.Text).ToList();
        if (writes.Count > 0) r.Add($"  Ignored writes outside the class: {string.Join(", ", writes.Take(6).Select(x => "`" + x + "`"))}{(writes.Count > 6 ? $" and {writes.Count - 6} more" : "")}.");
        NoteUnchecked();
        Section("Not checked: code of the class inside lambdas and local functions:", "lambdas");
        Section("Bounds:", "bounds");
        r.Add("  Checks: exceptions .NET itself throws (a missing key, a duplicate Add, a collection changed during foreach, a cancelled wait),");
        r.Add("  a semaphore released past its maximum, callers that can never continue, and Debug.Assert.");
        _spec.NotCovered.Add("exceptions the class throws on purpose, which are taken as intended");
        _spec.NotCovered.Add("failures of the outside calls listed above, which are taken to succeed");
        if (_notes.Any(n => n.Kind == "cancel")) _spec.NotCovered.Add("a cancelled wait that reaches the caller, which is taken as intended (how the class itself catches a cancel is checked)");
        _spec.NotCovered.Add(_spec.SharedAccess
            ? "races inside a single statement, and outside objects shared between threads"
            : "races between threads: calls interleave only at awaits (use --threads for server code)");
        if (_notes.Any(n => n.Kind == "skipped")) _spec.NotCovered.Add("the skipped methods");
        if (_notes.Any(n => n.Kind == "lambdas")) _spec.NotCovered.Add("code inside the lambdas and local functions listed above");
    }
}

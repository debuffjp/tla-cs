using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CsTla.Tool;

/// <summary>
/// await Task.WhenAny(...): the caller resumes once any task has finished, and the others keep running, even after
/// the caller's call has ended. A task's exception is kept in it: WhenAny itself never throws, an await on the task
/// rethrows, and a task nobody awaits drops it, as .NET does.
/// </summary>
public sealed partial class Translator
{
    static bool IsTaskType(ITypeSymbol? t) =>
        t is INamedTypeSymbol { Name: "Task" or "ValueTask" } nt && nt.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks";

    static bool InAnyBranch(MethodCtx ctx, string scope)
    {
        for (var sc = scope; sc.Length > 0; sc = ctx.Scopes.TryGetValue(sc, out var si) ? si.Parent ?? "" : "")
            if (ctx.AnyScopes.Contains(sc)) return true;
        return false;
    }

    /// <summary>var t = SaveAsync(); is allowed only when the statements after it, up to a Task.WhenAny that awaits t, start tasks too.</summary>
    void CheckTaskLocal(LocalDeclarationStatementSyntax ld, VariableDeclaratorSyntax v, ExpressionSyntax init)
    {
        if (!IsTaskStart(init)) throw new TranslationException("a task local must start a call to an async model method or Task.Delay, such as var save = SaveAsync();", init);
        var sym = Sem.GetDeclaredSymbol(v)!;
        if (ld.Parent is BlockSyntax b)
        {
            for (int i = b.Statements.IndexOf(ld) + 1; i < b.Statements.Count; i++)
            {
                var st = b.Statements[i];
                if (st is LocalDeclarationStatementSyntax next && next.Declaration.Variables.All(x => x.Initializer?.Value is { } iv && iv is not AwaitExpressionSyntax && IsTaskStart(iv)))
                    continue;
                var whenAny = st.DescendantNodes().OfType<InvocationExpressionSyntax>().FirstOrDefault(x => x.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "WhenAny" });
                if (whenAny is not null && whenAny.ArgumentList.Arguments.Any(a => SymbolEqualityComparer.Default.Equals(Sem.GetSymbolInfo(a.Expression).Symbol, sym)))
                    return;
                break;
            }
        }
        throw new TranslationException("a task that is not awaited at once is supported only when the Task.WhenAny that awaits it comes right after it", v);
    }

    bool IsTaskStart(ExpressionSyntax e) =>
        e is InvocationExpressionSyntax inv && (InlineTarget(inv) is { IsAsync: true } || IsDelay(inv));

    bool IsDelay(InvocationExpressionSyntax inv) =>
        Sem.GetSymbolInfo(inv).Symbol is IMethodSymbol { Name: "Delay", ContainingType.Name: "Task" };

    void WhenAny(MethodCtx ctx, Path p, AwaitExpressionSyntax aw, InvocationExpressionSyntax inv, string text, string? targetVar, List<Path> outs, List<Ending> done)
    {
        if (p.Branch is not null) throw new TranslationException("Task.WhenAny inside a Task.WhenAll or Task.WhenAny task is not supported yet", aw);
        var tasks = new List<(InvocationExpressionSyntax Call, IMethodSymbol? Callee, string? Local)>();
        var argExprs = inv.ArgumentList.Arguments.Select(a => a.Expression).ToList();
        if (argExprs.Count == 1 && ArrayItems(argExprs[0]) is { } listed) argExprs = listed.ToList();
        foreach (var a in argExprs)
        {
            var call = a as InvocationExpressionSyntax;
            string? local = null;
            if (call is null && Sem.GetSymbolInfo(a).Symbol is ILocalSymbol l && IsTaskType(l.Type)
                && l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: InvocationExpressionSyntax li })
            {
                call = li;
                local = LocalName(ctx, p, l, a);
            }
            if (call is not null && InlineTarget(call) is { IsAsync: true } cm) tasks.Add((call, cm, local));
            else if (call is not null && IsDelay(call)) tasks.Add((call, null, local));
            else throw new TranslationException("each task of Task.WhenAny must be a call to an async model method, Task.Delay, or a local holding one of those", a);
        }
        if (tasks.Count < 2) throw new TranslationException("Task.WhenAny needs at least two tasks", inv);
        _blocking = true;
        var siteKey = $"any:{aw.SpanStart}@{p.CurScope}";
        if (!ctx.ScopeIds.TryGetValue(siteKey, out var anyId)) ctx.ScopeIds[siteKey] = anyId = $"any{ctx.Next("any")}";
        var won = $"{ctx.Name}_{anyId}_first";
        StoreVar(ctx, new StateVar { Name = won, CsName = $"the task of `{text}` that finished first", Type = TlaType.Int, Kind = VarKind.Temp, PerCaller = true, Method = ctx.Sym!.Name, Init = "[c \\in Callers |-> 0]", Comment = $"which task of `{text}` finished first, per caller, or 0" });
        var vars = new List<string>();
        for (int i = 0; i < tasks.Count; i++)
        {
            var v = $"{ctx.Name}_{anyId}_t{i + 1}";
            vars.Add(v);
            var what = tasks[i].Callee?.Name ?? "Task.Delay";
            StoreVar(ctx, new StateVar { Name = v, CsName = $"task {i + 1} ({what})", Type = TlaType.Str, Kind = VarKind.BranchPc, PerCaller = true, Method = ctx.Sym!.Name, Init = "[c \\in Callers |-> \"idle\"]", Comment = $"where task {i + 1} of `{text}` is, per caller: idle, a step, done or thrown:<type>" });
            ctx.NoReset.Add(v);
            ctx.AnyWon[v] = (won, i + 1);
            if (tasks[i].Local is { } tl) { ctx.TaskBranch[tl] = v; p.Env[tl] = (i + 1).ToString(); }
        }
        if (targetVar is not null) ctx.Winners[targetVar] = vars;

        // A caller that comes back here while a task from its last visit still runs waits for that task first.
        var finished = "{" + string.Join(", ", new[] { "idle", "done" }.Concat(_exceptionTypes.Keys.Select(k => "thrown:" + k)).Select(Tla.Str)) + "}";
        foreach (var v in vars) AddCond(p, $"{Read(ctx, p, v)} \\in {finished}");
        p.Env[won] = "0";

        var current = new List<(Path P, List<string> Values)> { (p, new List<string>()) };
        for (int i = 0; i < tasks.Count; i++)
        {
            var next = new List<(Path, List<string>)>();
            foreach (var (q, values) in current)
            {
                if (tasks[i].Callee is null)
                {
                    var dq = q.Clone();
                    dq.Branch = vars[i];
                    var lab = GetLabel(ctx, dq, tasks[i].Call, "delay", "delay", ImmutableStack<Frame>.Empty, tasks[i].Call.ToString());
                    q.Env[vars[i]] = Tla.Str(lab.Name);
                    next.Add((q, values.Append(lab.Name).ToList()));
                    continue;
                }
                var callerFrames = q.Frames;
                var bq = q.Clone();
                bq.Branch = vars[i];
                ctx.AnyScopes.Add(ScopeFor(ctx, tasks[i].Call, bq.CurScope, tasks[i].Callee!, null, i + 1));
                Inline(ctx, bq, tasks[i].Call, tasks[i].Callee!, null, awaited: true, branch: i + 1);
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
            var first = values.FindIndex(v => v == "done" || v.StartsWith("thrown:"));
            if (first >= 0)
            {
                // A task finished without pausing: WhenAny completes at once with it.
                r.Env[won] = (first + 1).ToString();
                if (targetVar is not null) r.Env[targetVar] = (first + 1).ToString();
                outs.Add(r);
            }
            else
            {
                var lab = GetLabel(ctx, r, aw, "any", "any", r.Frames, text, resultVar: targetVar, joinBranches: new() { won });
                done.Add(new Ending(r, lab.Name));
            }
        }
    }

    /// <summary>await t for a task local: a task Task.WhenAny started, or the task it returned.</summary>
    void AwaitTaskLocal(MethodCtx ctx, Path p, AwaitExpressionSyntax aw, string local, string? targetVar, string text, List<Path> outs, List<Ending> done)
    {
        if (targetVar is not null) throw new TranslationException("the result of a task started for Task.WhenAny cannot be used yet; have the task write it to a field", aw);
        if (ctx.Winners.TryGetValue(local, out var winners))
        {
            // The task WhenAny returned has finished; awaiting it rethrows its exception, if any.
            var which = Read(ctx, p, local);
            for (int i = 0; i < winners.Count; i++)
                foreach (var (tname, ttype) in _exceptionTypes)
                {
                    var thrown = $"{which} = {i + 1} /\\ {Read(ctx, p, winners[i])} = {Tla.Str("thrown:" + tname)}";
                    var bad = p.Clone();
                    AddCond(bad, thrown);
                    Throw(bad, ttype, aw, $"{tname} from task {i + 1} of Task.WhenAny, awaited at {_spec.SourceFile}:{Line(aw)}, was not caught");
                    outs.Add(bad);
                    AddCond(p, Negate(thrown));
                }
            outs.Add(p);
            return;
        }
        if (!ctx.TaskBranch.TryGetValue(local, out var bv))
            throw new TranslationException("await a task local only after the Task.WhenAny that started it", aw);
        var at = Read(ctx, p, bv);
        var ok = p.Clone();
        AddCond(ok, $"{at} = \"done\"");
        outs.Add(ok);
        var finished = new List<string> { "\"done\"" };
        foreach (var (tname, ttype) in _exceptionTypes)
        {
            var bad = p.Clone();
            AddCond(bad, $"{at} = {Tla.Str("thrown:" + tname)}");
            Throw(bad, ttype, aw, $"{tname} from `{text}` at {_spec.SourceFile}:{Line(aw)} was not caught");
            outs.Add(bad);
            finished.Add(Tla.Str("thrown:" + tname));
        }
        AddCond(p, $"{at} \\notin {{{string.Join(", ", finished)}}}");
        var join = GetLabel(ctx, p, aw, "join", "join", p.Frames, text, joinBranches: new() { bv });
        done.Add(new Ending(p, join.Name));
    }
}

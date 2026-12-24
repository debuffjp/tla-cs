using System.Text;

namespace TlaCs.Tool;

/// <summary>Prints a TLC counterexample as a sequence of C# calls.</summary>
public static class TracePrinter
{
    public static string Print(TlaWriter.SourceMap map, Violation v)
    {
        var sb = new StringBuilder();
        var check = map.Checks.FirstOrDefault(c => c.Name == v.Name);
        string where = check is not null && check.Line > 0 ? $" ({map.Source}:{check.Line})" : "";
        int steps = Math.Max(0, v.States.Count - 1);
        string what = v.Kind switch
        {
            Verdict.Invariant when check?.CsName.StartsWith("SemaphoreFullException") == true => check.CsName,
            Verdict.Invariant => $"Invariant {check?.CsName ?? v.Name} is broken{where}",
            Verdict.Property => $"Property {check?.CsName ?? v.Name} is broken{where}",
            Verdict.Deadlock => "Every caller is stuck (deadlock)",
            _ => v.Name,
        };
        if (v.Kind == Verdict.Invariant && v.Name == "NoStuckCallers" && v.States.Count > 0)
        {
            var last = v.States[^1];
            var waits = new List<string>();
            for (long c = 1; c <= map.Callers; c++)
            {
                var at = last.Vars.GetValueOrDefault("pc")?.At(c)?.Str;
                if (at is null || at == "idle") continue;
                var lab = map.Labels.FirstOrDefault(l => l.Name == at);
                waits.Add($"caller {c} waits at {(lab is null ? at : lab.Text.StartsWith("await") ? $"`{lab.Text}` (line {lab.Line})" : lab.Text)}");
            }
            what = $"Callers are stuck: {string.Join(", ", waits)}, and nothing can run";
        }
        if (v.Kind == Verdict.Invariant && v.Name == "NoFailures" && v.States.Count > 0)
        {
            var fv = map.Vars.FirstOrDefault(x => x.Kind == "Failure");
            var msg = fv is null ? null : v.States[^1].Vars.GetValueOrDefault(fv.Name)?.Str;
            what = msg is null ? "A Debug.Assert failed or an exception was not caught"
                : msg.StartsWith("Debug.Assert") ? msg + " failed"
                : msg.Contains("[MaxCount]") ? msg
                : "Exception: " + msg;
        }
        sb.AppendLine($"{what} after {steps} step{(steps == 1 ? "" : "s")}:");
        sb.AppendLine();

        var shown = map.Vars.Where(x => x.Kind is "Field" or "Semaphore" or "Lock" or "Failure" or "Local" or "Channel").ToList();
        if (v.States.Count > 0)
        {
            var init = v.States[0];
            var globals = shown.Where(x => !x.PerCaller).Select(x => $"{x.CsName} = {Show(x, init.Vars.GetValueOrDefault(x.Name))}");
            sb.AppendLine("     start      " + string.Join(", ", globals));
        }
        bool anyMadeUp = false;
        for (int i = 1; i < v.States.Count; i++)
        {
            var prev = v.States[i - 1];
            var st = v.States[i];
            var act = map.Actions.FirstOrDefault(a => a.Name == st.Action);
            string caller = "";
            long callerId = 0;
            if (act is not null && act.PerCaller && st.Args.Count > 0 && st.Args[0].Kind == TlaValue.K.Int)
            {
                callerId = st.Args[0].Int;
                caller = $"caller {callerId}";
            }
            string desc = act is null ? st.Action : Describe(act, st);
            var madeUp = act is null ? new List<string>() : MadeUp(act, st);
            string loc = act is null ? "" : $"{map.Source}:{act.Line}";
            sb.AppendLine($"  {i,2}  {caller,-9}  {desc}".PadRight(78) + "  " + loc);

            var notes = new List<string>(madeUp);
            anyMadeUp |= madeUp.Any(m => m.StartsWith("made up:")) || desc.EndsWith("(made up)");
            if (act is not null && act.PerCaller)
            {
                var pcBefore = prev.Vars.GetValueOrDefault(act.PcVar)?.At(callerId)?.Str;
                var pcAfter = st.Vars.GetValueOrDefault(act.PcVar)?.At(callerId)?.Str;
                if (pcAfter is not null)
                {
                    if (pcAfter == "idle") notes.Add("returns");
                    else if (pcAfter == "done") notes.Add("this task finishes");
                    else if (pcAfter.StartsWith("thrown:")) notes.Add($"this task throws {pcAfter[7..]}");
                    else
                    {
                        var lab = map.Labels.FirstOrDefault(l => l.Name == pcAfter);
                        if (lab is not null) notes.Add(lab.Text.StartsWith("await") ? $"waits at `{lab.Text}` (line {lab.Line})" : $"pauses before {lab.Text}");
                    }
                }
            }
            var changes = new List<string>();
            foreach (var x in shown)
            {
                var a = prev.Vars.GetValueOrDefault(x.Name);
                var b = st.Vars.GetValueOrDefault(x.Name);
                if (a is null || b is null) continue;
                if (x.PerCaller)
                {
                    if (x.Kind == "Local") continue; // per-caller locals would crowd the trace; the fields they feed show the effect
                    for (long c = 1; c <= map.Callers; c++)
                    {
                        var ea = a.At(c); var eb = b.At(c);
                        if (ea is not null && eb is not null && !ea.Equals(eb)) changes.Add($"{x.CsName}[caller {c}] {Show(x, ea)} -> {Show(x, eb)}");
                    }
                }
                else if (!a.Equals(b)) changes.Add($"{x.CsName} {Show(x, a)} -> {Show(x, b)}");
            }
            // A split write that writes back the value already there: the other caller's update is lost.
            var wlab = act is null ? null : map.Labels.FirstOrDefault(l => l.Name == act.Name && l.Writes is not null);
            if (wlab is not null && !changes.Any(c => c.StartsWith(wlab.Writes + " ")))
            {
                var fv = shown.FirstOrDefault(x => x.CsName == wlab.Writes);
                if (fv is not null) changes.Add($"{wlab.Writes} stays {Show(fv, st.Vars.GetValueOrDefault(fv.Name))}: it writes back a value read before the other caller's write");
            }
            foreach (var x in map.Vars.Where(x => x.Kind == "Temp"))
            {
                var a = prev.Vars.GetValueOrDefault(x.Name)?.At(callerId);
                var b = st.Vars.GetValueOrDefault(x.Name)?.At(callerId);
                var lab = map.Labels.FirstOrDefault(l => l.Name == st.Vars.GetValueOrDefault("pc")?.At(callerId)?.Str && l.Writes is not null);
                if (b is not null && lab is not null && (a is null || !a.Equals(b) || act?.Kind != "Step"))
                    changes.Insert(0, $"reads {lab.Writes} and computes {Plain(b)} for `{x.CsName}`");
            }
            // Task.WhenAll branches started or finished in this step.
            foreach (var x in map.Vars.Where(x => x.Kind == "BranchPc" && x.Name != act?.PcVar))
            {
                var a = prev.Vars.GetValueOrDefault(x.Name)?.At(callerId)?.Str;
                var b = st.Vars.GetValueOrDefault(x.Name)?.At(callerId)?.Str;
                if (b is null || a == b || b == "idle") continue;
                var lab = map.Labels.FirstOrDefault(l => l.Name == b);
                changes.Add(b == "done" ? $"{x.CsName} finishes" : b.StartsWith("thrown:") ? $"{x.CsName} throws {b[7..]}"
                    : lab is not null ? $"{x.CsName} waits at `{lab.Text}` (line {lab.Line})" : $"{x.CsName} at {b}");
            }
            if (changes.Count > 0) notes.Add(string.Join(", ", changes));
            foreach (var n in notes) sb.AppendLine(new string(' ', 17) + n);
        }
        if (v.States.Count > 1)
        {
            var last = v.States[^1];
            var globals = shown.Where(x => !x.PerCaller).Select(x => $"{x.CsName} = {Show(x, last.Vars.GetValueOrDefault(x.Name))}");
            sb.AppendLine("     end        " + string.Join(", ", globals));
        }
        if (v.Kind == Verdict.Property && v.LoopsTo is not null)
        {
            sb.AppendLine();
            if (v.LoopsTo == -1) sb.AppendLine("  ...and then nothing else ever happens, so it never becomes true.");
            else sb.AppendLine(v.LoopsTo <= 1
                ? "  ...and then the steps above repeat from the start forever, so it never becomes true."
                : $"  ...and then steps {v.LoopsTo} to {steps} repeat forever, so it never becomes true.");
        }
        if (anyMadeUp || map.Vars.Any(x => x.Name.StartsWith("made_")))
        {
            sb.AppendLine();
            sb.AppendLine("  This run uses values tla-cs made up for code it cannot see (marked made up). Check that they can");
            sb.AppendLine("  really happen before you treat it as a bug.");
        }
        return sb.ToString();
    }

    /// <summary>For a real class: the values this step made up for code tla-cs cannot see.</summary>
    static List<string> MadeUp(TlaWriter.MapAction act, TraceState st)
    {
        var list = new List<string>();
        if (act.Invented is null) return list;
        var argVals = st.Args.Skip(act.PerCaller ? 1 : 0).ToList();
        var names = act.Params.Where(p => p != "c").ToList();
        for (int i = 0; i < names.Count && i < argVals.Count; i++)
            if (act.Invented.TryGetValue(names[i], out var text) && !text.StartsWith("the result of"))
            {
                // A cancel is only news when it happens.
                if (text.EndsWith("was already cancelled") || text.EndsWith("is cancelled while it waits")) { if (argVals[i] is { Kind: TlaValue.K.Bool, Bool: true }) list.Add($"{char.ToUpper(text[0])}{text[1..]}"); }
                else list.Add($"made up: {text} is {Item(argVals[i], null)}");
            }
        return list;
    }

    static string Describe(TlaWriter.MapAction act, TraceState st)
    {
        var invented = act.Invented ?? new Dictionary<string, string>();
        var all = act.Params.Where(p => p != "c").ToList();
        var argVals = st.Args.Skip(act.PerCaller ? 1 : 0).Where((_, i) => i >= all.Count || !invented.ContainsKey(all[i]) || invented[all[i]].StartsWith("the result of")).ToList();
        var names = all.Where(n => !invented.ContainsKey(n) || invented[n].StartsWith("the result of")).ToList();
        switch (act.Kind)
        {
            case "Start":
            case "Sync":
            {
                var shownArgs = string.Join(", ", argVals.Select(a => Plain(a)));
                return $"{act.Method}({shownArgs})" + (act.Kind == "Start" ? " starts" : "");
            }
            case "Resume":
            {
                var d = act.Description;
                var thrownAt = names.IndexOf("thrown");
                var thrown = thrownAt >= 0 && thrownAt < argVals.Count ? argVals[thrownAt].Str : "none";
                if (thrown != "none") return d.Replace(" resumes after ", " gets an exception from ") + $": {thrown}";
                var result = argVals.Where((_, i) => i != thrownAt).FirstOrDefault();
                if (result is not null) d += $", gets {Plain(result)}" + (invented.Count > 0 && names.Any(n => invented.ContainsKey(n)) ? " (made up)" : "");
                return d;
            }
            default:
                return act.Description;
        }
    }

    static string Plain(TlaValue v) => v.Kind switch
    {
        TlaValue.K.Bool => v.Bool ? "true" : "false",
        TlaValue.K.Str => v.Str,
        TlaValue.K.Tuple => "[" + string.Join(", ", v.Items.Select(Plain)) + "]",
        _ => v.ToString(),
    };

    /// <summary>One value inside a collection or a string field, as C# would write it.</summary>
    static string Item(TlaValue v, string? enumName) => v.Kind switch
    {
        TlaValue.K.Str when v.Str == "<null>" => "null",
        TlaValue.K.Str when enumName is not null => $"{enumName}.{v.Str}",
        TlaValue.K.Str => "\"" + v.Str + "\"",
        _ => Plain(v),
    };

    static IEnumerable<TlaValue> SeqItems(TlaValue v) => v.Kind switch
    {
        TlaValue.K.Tuple => v.Items,
        TlaValue.K.Func => v.Pairs.OrderBy(p => p.Key.Int).Select(p => p.Val),
        _ => new[] { v },
    };

    /// <summary>TLC prints a function as a tuple when its keys are 1..n, as a record when they are names, and with :> otherwise.</summary>
    static IEnumerable<(TlaValue Key, TlaValue Val)> DictPairs(TlaValue v) => v.Kind switch
    {
        TlaValue.K.Tuple => v.Items.Select((x, i) => (new TlaValue { Kind = TlaValue.K.Int, Int = i + 1 }, x)),
        TlaValue.K.Record => v.Fields.Select(f => (new TlaValue { Kind = TlaValue.K.Str, Str = f.Key }, f.Val)),
        TlaValue.K.Func => v.Pairs,
        _ => Enumerable.Empty<(TlaValue, TlaValue)>(),
    };

    static string Show(TlaWriter.MapVar x, TlaValue? v)
    {
        if (v is null) return "?";
        if (x.Kind == "Lock") return v.Kind == TlaValue.K.Int && v.Int == 0 ? "free" : $"held by caller {Plain(v)}";
        if (x.Kind == "Failure") return v.Str == "none" ? "none" : v.Str;
        if (x.Kind is "Field" or "Local" or "Temp")
            switch (x.Type)
            {
                case "Str": return Item(v, null);
                case "List" or "Queue": return "[" + string.Join(", ", SeqItems(v).Select(i => Item(i, x.EnumName))) + "]";
                case "Set": return v.Items.Count == 0 ? "{}" : "{ " + string.Join(", ", v.Items.Select(i => Item(i, x.EnumName))) + " }";
                case "Dict":
                {
                    var pairs = DictPairs(v).Select(kv => $"[{Item(kv.Key, x.KeyEnum)}] = {Item(kv.Val, x.EnumName)}").ToList();
                    return pairs.Count == 0 ? "{}" : "{ " + string.Join(", ", pairs) + " }";
                }
            }
        if (v.Kind == TlaValue.K.Str && x.EnumName is not null) return $"{x.EnumName}.{v.Str}";
        if (v.Kind == TlaValue.K.Tuple && x.EnumName is not null) return "[" + string.Join(", ", v.Items.Select(i => $"{x.EnumName}.{i.Str}")) + "]";
        return Plain(v);
    }
}

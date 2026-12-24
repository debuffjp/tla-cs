using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TlaCs.Tool;

/// <summary>A value as TLC prints it: an int, bool, string, tuple, function, set or record.</summary>
public sealed class TlaValue
{
    public enum K { Int, Bool, Str, Tuple, Func, Set, Record, Other }
    public K Kind { get; init; }
    public long Int { get; init; }
    public bool Bool { get; init; }
    public string Str { get; init; } = "";
    public List<TlaValue> Items { get; init; } = new();
    public List<(TlaValue Key, TlaValue Val)> Pairs { get; init; } = new();
    public List<(string Key, TlaValue Val)> Fields { get; init; } = new();

    /// <summary>Element i (1-based) of a tuple, or the value at key i of a function.</summary>
    public TlaValue? At(long i)
    {
        if (Kind == K.Tuple && i >= 1 && i <= Items.Count) return Items[(int)i - 1];
        if (Kind == K.Func) return Pairs.FirstOrDefault(p => p.Key.Kind == K.Int && p.Key.Int == i).Val;
        return null;
    }

    public override string ToString() => Kind switch
    {
        K.Int => Int.ToString(),
        K.Bool => Bool ? "TRUE" : "FALSE",
        K.Str => "\"" + Str + "\"",
        K.Tuple => "<<" + string.Join(", ", Items) + ">>",
        K.Set => "{" + string.Join(", ", Items) + "}",
        K.Func => "(" + string.Join(" @@ ", Pairs.Select(p => $"{p.Key} :> {p.Val}")) + ")",
        K.Record => "[" + string.Join(", ", Fields.Select(f => $"{f.Key} |-> {f.Val}")) + "]",
        _ => Str,
    };

    public override bool Equals(object? obj) => obj is TlaValue v && v.ToString() == ToString();
    public override int GetHashCode() => ToString().GetHashCode();

    public static TlaValue Parse(string s)
    {
        int i = 0;
        var v = ParseValue(s, ref i);
        return v;
    }

    static void Ws(string s, ref int i) { while (i < s.Length && char.IsWhiteSpace(s[i])) i++; }

    static TlaValue ParseValue(string s, ref int i)
    {
        Ws(s, ref i);
        if (i >= s.Length) return new TlaValue { Kind = K.Other };
        char ch = s[i];
        if (ch == '"')
        {
            var sb = new StringBuilder(); i++;
            while (i < s.Length && s[i] != '"') { if (s[i] == '\\' && i + 1 < s.Length) i++; sb.Append(s[i]); i++; }
            i++;
            return new TlaValue { Kind = K.Str, Str = sb.ToString() };
        }
        if (ch == '-' || char.IsDigit(ch))
        {
            int st = i; i++;
            while (i < s.Length && char.IsDigit(s[i])) i++;
            return new TlaValue { Kind = K.Int, Int = long.Parse(s[st..i]) };
        }
        if (s.AsSpan(i).StartsWith("TRUE")) { i += 4; return new TlaValue { Kind = K.Bool, Bool = true }; }
        if (s.AsSpan(i).StartsWith("FALSE")) { i += 5; return new TlaValue { Kind = K.Bool, Bool = false }; }
        if (s.AsSpan(i).StartsWith("<<"))
        {
            i += 2; var items = new List<TlaValue>();
            Ws(s, ref i);
            while (i < s.Length && !s.AsSpan(i).StartsWith(">>"))
            {
                items.Add(ParseValue(s, ref i)); Ws(s, ref i);
                if (i < s.Length && s[i] == ',') i++;
                Ws(s, ref i);
            }
            i += 2;
            return new TlaValue { Kind = K.Tuple, Items = items };
        }
        if (ch == '{')
        {
            i++; var items = new List<TlaValue>(); Ws(s, ref i);
            while (i < s.Length && s[i] != '}')
            {
                items.Add(ParseValue(s, ref i)); Ws(s, ref i);
                if (i < s.Length && s[i] == ',') i++;
                Ws(s, ref i);
            }
            i++;
            return new TlaValue { Kind = K.Set, Items = items };
        }
        if (ch == '(')
        {
            i++; var pairs = new List<(TlaValue, TlaValue)>();
            Ws(s, ref i);
            while (i < s.Length && s[i] != ')')
            {
                var k = ParseValue(s, ref i); Ws(s, ref i);
                if (s.AsSpan(i).StartsWith(":>")) i += 2;
                var v = ParseValue(s, ref i); Ws(s, ref i);
                pairs.Add((k, v));
                if (s.AsSpan(i).StartsWith("@@")) i += 2;
                Ws(s, ref i);
            }
            i++;
            return new TlaValue { Kind = K.Func, Pairs = pairs };
        }
        if (ch == '[')
        {
            i++; var fields = new List<(string, TlaValue)>(); Ws(s, ref i);
            while (i < s.Length && s[i] != ']')
            {
                int st = i; while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_')) i++;
                var key = s[st..i]; Ws(s, ref i);
                if (s.AsSpan(i).StartsWith("|->")) i += 3;
                var v = ParseValue(s, ref i); Ws(s, ref i);
                fields.Add((key, v));
                if (i < s.Length && s[i] == ',') i++;
                Ws(s, ref i);
            }
            i++;
            return new TlaValue { Kind = K.Record, Fields = fields };
        }
        int st2 = i; while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] != ',' && s[i] != '>' && s[i] != ')' && s[i] != '}' && s[i] != ']') i++;
        var word = s[st2..i];
        // With SymmetricCallers a caller prints as caller1..caller8; everything downstream wants its number.
        if (word.Length == 7 && word.StartsWith("caller") && word[6] is >= '1' and <= '8') return new TlaValue { Kind = K.Int, Int = word[6] - '0' };
        return new TlaValue { Kind = K.Other, Str = word };
    }
}

public sealed record TraceState(int Number, string Action, List<TlaValue> Args, Dictionary<string, TlaValue> Vars);

public enum Verdict { Pass, Invariant, Property, Deadlock, CheckerError }

public sealed class Violation
{
    public required Verdict Kind { get; init; }
    public string Name { get; init; } = "";
    public List<TraceState> States { get; } = new();
    /// <summary>For liveness: the state number the behaviour loops back to, or -1 for stuttering forever.</summary>
    public int? LoopsTo { get; set; }
}

public sealed class TlcResult
{
    public Verdict Verdict { get; set; } = Verdict.Pass;
    public List<Violation> Violations { get; } = new();
    public string Raw { get; set; } = "";
    public string? Error { get; set; }
    public long DistinctStates { get; set; }
    public int ExitCode { get; set; }
}

/// <summary>Runs Java TLC on an emitted module and parses its output.</summary>
public static class TlcRunner
{
    public static string? FindJava()
    {
        var home = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrEmpty(home))
        {
            var j = Path.Combine(home, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
            if (File.Exists(j)) return j;
        }
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var j = Path.Combine(dir, OperatingSystem.IsWindows() ? "java.exe" : "java");
            if (File.Exists(j)) return j;
        }
        return null;
    }

    public static string? FindJar(string? explicitPath)
    {
        var candidates = new List<string?>
        {
            explicitPath,
            Environment.GetEnvironmentVariable("TLA_CS_TLC_JAR"),
            Path.Combine(AppContext.BaseDirectory, "tla2tools.jar"),
            HomeJar,
        };
        // Walk up from the current directory looking for tools/tla2tools.jar (handy inside the repo).
        for (var d = new DirectoryInfo(Directory.GetCurrentDirectory()); d is not null; d = d.Parent)
            candidates.Add(Path.Combine(d.FullName, "tools", "tla2tools.jar"));
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
    }

    public const string JarVersion = "1.8.0";
    public const string JarUrl = "https://github.com/tlaplus/tlaplus/releases/download/v1.8.0/tla2tools.jar";
    public const string JarSha256 = "146093074e502bcb04763af8c32bb70d29f7ce7bc1a0f1107b139725385dcf89";

    public static string HomeJar => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tla-cs", "tla2tools.jar");

    /// <summary>
    /// Downloads the pinned TLC jar to ~/.tla-cs/ and returns its path, or returns an error. The file is checked
    /// against JarSha256 before it gets its final name, so a partial or changed download is never run.
    /// </summary>
    public static (string? Path, string? Error) DownloadJar()
    {
        var target = HomeJar;
        var part = target + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            string hash;
            using (var from = http.GetStreamAsync(JarUrl).GetAwaiter().GetResult())
            using (var to = File.Create(part))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                for (int n; (n = from.Read(buffer, 0, buffer.Length)) > 0;)
                {
                    sha.AppendData(buffer, 0, n);
                    to.Write(buffer, 0, n);
                }
                hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            }
            if (hash != JarSha256)
                return (null, $"The file at {JarUrl} is not the TLC {JarVersion} jar this version of tla-cs was tested with (SHA-256 {hash}, expected {JarSha256}), so it was not kept. Update tla-cs, or download a jar you trust and pass --jar or set TLA_CS_TLC_JAR.");
            File.Move(part, target, overwrite: true);
            return (target, null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException)
        {
            return (null, $"tla2tools.jar could not be downloaded from {JarUrl} ({e.Message}). Download it yourself and put it in ~/.tla-cs/, or pass --jar or set TLA_CS_TLC_JAR.");
        }
        finally
        {
            try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    static readonly Regex Progress = new(@"([\d,]+) distinct states found");

    /// <summary>Runs TLC; onProgress gets the number of distinct states each time TLC reports progress.</summary>
    public static TlcResult Run(string java, string jar, string tlaPath, int workers, bool continueAfterError, Action<long>? onProgress = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(tlaPath))!;
        var module = Path.GetFileNameWithoutExtension(tlaPath);
        var meta = Path.Combine(Path.GetTempPath(), "tla-cs-" + Guid.NewGuid().ToString("N"));
        var psi = new ProcessStartInfo(java)
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in new[] { "-XX:+UseParallelGC", "-cp", jar, "tlc2.TLC", "-deadlock", "-noGenerateSpecTE", "-workers", workers.ToString(), "-metadir", meta, "-config", module + ".cfg" })
            psi.ArgumentList.Add(a);
        if (continueAfterError) psi.ArgumentList.Add("-continue");
        psi.ArgumentList.Add(module + ".tla");
        var output = new StringBuilder();
        using (var proc = Process.Start(psi)!)
        {
            proc.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                lock (output) output.AppendLine(e.Data);
                if (onProgress is not null && e.Data.StartsWith("Progress(") && Progress.Match(e.Data) is { Success: true } m)
                    onProgress(long.Parse(m.Groups[1].Value.Replace(",", "")));
            };
            proc.ErrorDataReceived += (_, e) => { if (e.Data is not null && !e.Data.StartsWith("Picked up JAVA_TOOL_OPTIONS")) lock (output) output.AppendLine(e.Data); };
            proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
            proc.WaitForExit();
            var r = Parse(output.ToString());
            r.ExitCode = proc.ExitCode;
            try { Directory.Delete(meta, true); } catch { }
            return r;
        }
    }

    static readonly Regex StateHeader = new(@"^State (\d+): <(.*)>\s*$");
    static readonly Regex ActionHead = new(@"^([A-Za-z_][A-Za-z0-9_]*)(\((.*)\))?\s+line \d+");

    public static TlcResult Parse(string text)
    {
        var r = new TlcResult { Raw = text };
        var lines = text.Replace("\r", "").Split('\n');
        Violation? cur = null;
        TraceState? st = null;
        string? pendingVar = null; var pendingVal = new StringBuilder();

        void FlushVar()
        {
            if (st is not null && pendingVar is not null) st.Vars[pendingVar] = TlaValue.Parse(pendingVal.ToString());
            pendingVar = null; pendingVal.Clear();
        }
        void FlushState()
        {
            FlushVar();
            if (st is not null && cur is not null) cur.States.Add(st);
            st = null;
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (line.StartsWith("Error: Invariant ") && line.EndsWith(" is violated."))
            {
                FlushState();
                cur = new Violation { Kind = Verdict.Invariant, Name = line["Error: Invariant ".Length..^" is violated.".Length] };
                r.Violations.Add(cur); continue;
            }
            if (line.StartsWith("Error: Temporal properties were violated") || (line.StartsWith("Error: Temporal property ") && line.Contains("violated")))
            {
                FlushState();
                var m = Regex.Match(line, @"Temporal property (\S+) was violated");
                cur = new Violation { Kind = Verdict.Property, Name = m.Success ? m.Groups[1].Value : "" };
                r.Violations.Add(cur); continue;
            }
            if (line.StartsWith("Error: Deadlock reached"))
            {
                FlushState();
                cur = new Violation { Kind = Verdict.Deadlock, Name = "deadlock" };
                r.Violations.Add(cur); continue;
            }
            var sh = StateHeader.Match(line);
            if (sh.Success && cur is not null)
            {
                FlushState();
                var head = sh.Groups[2].Value;
                string action = "Init"; var args = new List<TlaValue>();
                var am = ActionHead.Match(head);
                if (head.StartsWith("Initial predicate")) action = "Init";
                else if (am.Success)
                {
                    action = am.Groups[1].Value;
                    if (am.Groups[2].Success) args = SplitArgs(am.Groups[3].Value).Select(TlaValue.Parse).ToList();
                }
                else action = head;
                st = new TraceState(int.Parse(sh.Groups[1].Value), action, args, new());
                continue;
            }
            if (cur is not null && Regex.IsMatch(line, @"^State \d+: Stuttering"))
            {
                FlushState(); cur.LoopsTo = -1; continue;
            }
            var back = Regex.Match(line, @"^Back to state (\d+)");
            if (cur is not null && back.Success) { FlushState(); cur.LoopsTo = int.Parse(back.Groups[1].Value); continue; }
            if (st is not null)
            {
                if (line.Length == 0) { FlushState(); continue; }
                var vm = Regex.Match(line, @"^(?:/\\ )?([A-Za-z_][A-Za-z0-9_]*) = (.*)$");
                if (line.StartsWith("/\\ ") || (pendingVar is null && vm.Success))
                {
                    FlushVar();
                    if (vm.Success) { pendingVar = vm.Groups[1].Value; pendingVal.Append(vm.Groups[2].Value); }
                }
                else pendingVal.Append(' ').Append(line.Trim());
                continue;
            }
            var ds = Regex.Match(line, @"(\d+) distinct states found");
            if (ds.Success) r.DistinctStates = long.Parse(ds.Groups[1].Value);
            if (line.Contains("***Parse Error***") || line.Contains("Semantic errors:") || line.StartsWith("Error: The specification") ||
                line.StartsWith("Error: TLC threw an unexpected exception") || line.Contains("was not found") || line.StartsWith("Error: Evaluating") ||
                line.StartsWith("Error: Attempted") || line.StartsWith("Error: In evaluation") ||
                line.StartsWith("Error: The first argument of") || line.StartsWith("Error: The second argument of") || line.StartsWith("Error: TLC expected"))
                r.Error ??= line;
        }
        FlushState();
        // TLC can print a violation header and then fail while computing the next states; that is a fault in the
        // generated spec, never a finding, so report TLC's own reason.
        if (r.Error is { } err && err.StartsWith("Error: TLC threw an unexpected exception"))
        {
            var why = Regex.Match(text, @"The exception was a [^\n]*\n:?\s*(.*?)\n\s*(line \d+, col \d+[^\n]*)", RegexOptions.Singleline);
            r.Violations.Clear();
            r.Verdict = Verdict.CheckerError;
            r.Error = why.Success ? $"TLC could not evaluate the generated spec ({Regex.Replace(why.Groups[1].Value, @"\s+", " ").Trim()} {why.Groups[2].Value.Trim()}); this is a tla-cs bug, please report it" : err;
            return r;
        }
        if (r.Violations.Count > 0) r.Verdict = r.Violations[0].Kind;
        else if (r.Error is not null || !text.Contains("Model checking completed. No error has been found."))
        {
            r.Verdict = Verdict.CheckerError;
            r.Error ??= "TLC did not finish; see its output with --verbose";
        }
        return r;
    }

    static List<string> SplitArgs(string s)
    {
        var parts = new List<string>(); int depth = 0; var sb = new StringBuilder(); bool inStr = false;
        foreach (var ch in s)
        {
            if (ch == '"') inStr = !inStr;
            if (!inStr && (ch == '(' || ch == '[' || ch == '{' || ch == '<')) depth++;
            if (!inStr && (ch == ')' || ch == ']' || ch == '}' || ch == '>')) depth--;
            if (ch == ',' && depth == 0 && !inStr) { parts.Add(sb.ToString().Trim()); sb.Clear(); continue; }
            sb.Append(ch);
        }
        if (sb.Length > 0) parts.Add(sb.ToString().Trim());
        return parts;
    }
}

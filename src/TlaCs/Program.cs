using System.Reflection;
using TlaCs.Tool;

return Cli.Run(args);

static class Cli
{
    public const int Pass = 0, Usage = 2, NoChecker = 3, Deadlock = 11, InvariantBroken = 12, PropertyBroken = 13, CheckerError = 75, TranslationError = 150;

    sealed class Options
    {
        public string Command = "";
        public List<string> Files = new();
        public string? Out;
        public int Workers = 1;
        public bool Continue;
        public string? Jar;
        public bool Verbose;
        public string? Class;
        public int Callers = 2;
        public HashSet<string>? Methods;
        public bool Threads;
    }

    public static int Run(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help") { Help(); return args.Length == 0 ? Usage : Pass; }
        if (args[0] is "--version" or "version") { Console.WriteLine("tla-cs " + Version()); return Pass; }
        var o = new Options { Command = args[0] };
        for (int i = 1; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
            try
            {
                switch (args[i])
                {
                    case "--out": case "-o": o.Out = Next(); break;
                    case "--workers": { var w = Next(); o.Workers = w == "auto" ? Environment.ProcessorCount : int.Parse(w); break; }
                    case "--continue": o.Continue = true; break;
                    case "--jar": o.Jar = Next(); break;
                    case "--verbose": case "-v": o.Verbose = true; break;
                    case "--class": o.Class = Next(); break;
                    case "--callers": o.Callers = int.Parse(Next()); break;
                    case "--threads": o.Threads = true; break;
                    case "--methods": o.Methods = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(); break;
                    default:
                        if (args[i].StartsWith('-')) { Console.Error.WriteLine($"unknown option {args[i]}"); return Usage; }
                        o.Files.Add(args[i]); break;
                }
            }
            catch (Exception e) when (e is ArgumentException or FormatException) { Console.Error.WriteLine(e.Message); return Usage; }
        }
        if (o.Files.Count == 0) { Console.Error.WriteLine("give a model file, such as: dotnet tla check Cache.Model.cs"); return Usage; }
        return o.Command switch
        {
            "check" => Check(o, runChecker: true),
            "translate" => Check(o, runChecker: false),
            "run" => RunEmitted(o, o.Files[0]),
            _ => Unknown(o.Command),
        };
    }

    static int Unknown(string c) { Console.Error.WriteLine($"unknown command {c}; try check, translate or run"); return Usage; }

    static string Version() => typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    static void Help()
    {
        Console.WriteLine($"""
            tla-cs {Version()}: model-check async C# with TLA+

            usage:
              dotnet tla check <Model.cs> [more .cs files]   translate, run TLC and print any failure as C# calls
              dotnet tla translate <Model.cs>                write the .tla, .cfg and source map only
              dotnet tla run <Module.tla>                    run TLC on an already translated module
              dotnet tla check <File.cs|folder|.csproj> --class <Name>
                                                             check a class from your own code as it is, with no model

            options for --class:
              --callers <n>     how many calls run at once (default 2)
              --methods <a,b>   check only these public methods (default: every public and internal one)
              --threads         callers run on separate threads, so they can also interleave between statements
                                that touch a field, not only at await (slower; for server code)

            options:
              --out <dir>       where to write the TLA+ files (default: .tla next to the model)
              --workers <n>     TLC worker threads, or auto (default 1)
              --continue        keep checking after the first failure and report each one
              --jar <path>      tla2tools.jar to use (default: $TLA_CS_TLC_JAR, next to the tool, ~/.tla-cs, or tools/ above the current folder;
                                if none is there, TLC is downloaded to ~/.tla-cs once)
              --verbose         print TLC's own output too

            exit codes: 0 passed, 11 deadlock, 12 invariant broken, 13 property broken,
                        150 the model could not be translated, 75 TLC failed, 3 Java or TLC missing, 2 usage
            """);
    }

    static int Check(Options o, bool runChecker)
    {
        SpecModel spec;
        try
        {
            if (o.Class is null && (o.Methods is not null || o.Callers != 2 || o.Threads)) throw new TranslationException("--methods, --callers and --threads go with --class; in a model, set [TlaModel(Callers = n, Interleave = Interleave.AtSharedAccess)]");
            var loaded = o.Class is not null ? ModelLoader.LoadReal(o.Files, o.Class, o.Callers, o.Methods, o.Threads) : ModelLoader.Load(o.Files);
            spec = Translator.Translate(loaded);
        }
        catch (TranslationException e)
        {
            Console.Error.WriteLine(e.Format());
            return TranslationError;
        }
        var outDir = o.Out ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(o.Files[0]))!, ".tla");
        Directory.CreateDirectory(outDir);
        var tla = Path.Combine(outDir, spec.ModuleName + ".tla");
        WriteIfChanged(tla, TlaWriter.Module(spec));
        WriteIfChanged(Path.Combine(outDir, spec.ModuleName + ".cfg"), TlaWriter.Config(spec));
        WriteIfChanged(Path.Combine(outDir, spec.ModuleName + ".map.json"), TlaWriter.Map(spec));
        int actions = spec.Actions.Count;
        static string N(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";
        Console.WriteLine($"{spec.SourceFile}: {N(spec.Vars.Count, "variable")}, {N(actions, "action")}, {N(spec.Invariants.Count, "invariant")}, {N(spec.Properties.Count, "property").Replace("propertys", "properties")} -> {Rel(tla)}");
        if (spec.Report.Count > 0) Console.WriteLine(string.Join(Environment.NewLine, spec.Report));
        if (!runChecker) return Pass;
        return RunEmitted(o, tla);
    }

    static void WriteIfChanged(string path, string content)
    {
        // The same bytes on every platform, so a golden file made on Windows matches one made on Linux.
        content = content.ReplaceLineEndings("\n");
        if (File.Exists(path) && File.ReadAllText(path) == content) return;
        File.WriteAllText(path, content);
    }

    static string Rel(string p)
    {
        var r = Path.GetRelativePath(Directory.GetCurrentDirectory(), p);
        return r.StartsWith("..") ? p : r;
    }

    static int RunEmitted(Options o, string tla)
    {
        var mapPath = Path.ChangeExtension(tla, null) + ".map.json";
        if (!File.Exists(tla) || !File.Exists(mapPath)) { Console.Error.WriteLine($"{tla} or its source map is missing; run translate first"); return Usage; }
        var map = TlaWriter.ReadMap(File.ReadAllText(mapPath));
        var java = TlcRunner.FindJava();
        if (java is null)
        {
            Console.Error.WriteLine("Java was not found. TLC needs Java 11 or newer: install a JDK (for example Eclipse Temurin) and put java on PATH or set JAVA_HOME.");
            return NoChecker;
        }
        var jar = TlcRunner.FindJar(o.Jar);
        if (jar is null)
        {
            Console.Error.WriteLine($"tla2tools.jar was not found; downloading TLC {TlcRunner.JarVersion} to {TlcRunner.HomeJar} (once)");
            (jar, var error) = TlcRunner.DownloadJar();
            if (jar is null) { Console.Error.WriteLine(error); return NoChecker; }
        }
        jar = Path.GetFullPath(jar);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool hinted = false;
        void Hint(long states)
        {
            if (hinted || states < 1_000_000 || map.Growing.Count == 0) return;
            hinted = true;
            Console.Error.WriteLine($"Still searching after {states:N0} states. If {string.Join(" or ", map.Growing)} can keep growing, the search never ends: give it a [Range(min, max)].");
        }
        var r = TlcRunner.Run(java, jar, tla, Math.Max(1, o.Workers), o.Continue, Hint);
        if (o.Verbose) Console.WriteLine(r.Raw);
        var time = $"{sw.Elapsed.TotalSeconds:0.0}s";
        if (r.Verdict == Verdict.CheckerError)
        {
            Console.Error.WriteLine("TLC failed: " + r.Error);
            if (!o.Verbose) Console.Error.WriteLine("rerun with --verbose to see TLC's output");
            return CheckerError;
        }
        if (r.Violations.Count == 0)
        {
            var checks = map.Checks.Select(c => c.CsName).ToList();
            Console.WriteLine($"All checks passed: {r.DistinctStates} distinct states explored in {time}.");
            if (checks.Count > 0) Console.WriteLine("  checked: " + string.Join("; ", checks));
            // A real class: a pass says what it does not cover.
            if (map.NotCovered is { Count: > 0 } nc)
            {
                Console.WriteLine("  Not covered by this pass:");
                foreach (var n in nc) Console.WriteLine("    - " + n);
            }
            return Pass;
        }
        Console.WriteLine();
        // TLC reports every violating state with -continue; show the shortest trace for each broken check.
        foreach (var v in r.Violations.GroupBy(x => x.Kind + ":" + x.Name).Select(g => g.OrderBy(x => x.States.Count).First()))
            Console.WriteLine(TracePrinter.Print(map, v));
        Console.WriteLine($"({r.DistinctStates} distinct states explored in {time}; TLA+ in {Rel(tla)})");
        return r.Verdict switch { Verdict.Invariant => InvariantBroken, Verdict.Property => PropertyBroken, Verdict.Deadlock => Deadlock, _ => CheckerError };
    }
}

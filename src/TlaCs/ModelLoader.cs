using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace TlaCs.Tool;

/// <summary>Compiles the model files with Roslyn so the translator has a semantic model.</summary>
public static class ModelLoader
{
    public sealed record Loaded(CSharpCompilation Compilation, ClassDeclarationSyntax ModelClass, SemanticModel Semantic, string File)
    {
        /// <summary>A class from the user's own code, read as it is, rather than a [TlaModel] class.</summary>
        public bool Real { get; init; }
        public int Callers { get; init; } = 2;
        public IReadOnlySet<string>? Methods { get; init; }
        public bool Threads { get; init; }
    }

    static readonly string[] Symbols =
    {
        "NETCOREAPP", "NET", "NETCOREAPP3_0_OR_GREATER", "NETCOREAPP3_1_OR_GREATER", "NET5_0_OR_GREATER", "NET6_0_OR_GREATER",
        "NET7_0_OR_GREATER", "NET8_0_OR_GREATER", "NET9_0_OR_GREATER", "NET10_0_OR_GREATER", "NETSTANDARD2_0_OR_GREATER", "NETSTANDARD2_1_OR_GREATER", "RELEASE",
    };

    /// <summary>
    /// Reads a class from the user's code: the files named, and every .cs file under a folder or next to a .csproj,
    /// so types defined elsewhere in the project resolve. The source is only parsed: no build, targets, package
    /// restore or source generators run, so types from packages stay unknown and are treated as outside the class.
    /// </summary>
    public static Loaded LoadReal(IReadOnlyList<string> inputs, string className, int callers, IReadOnlySet<string>? methods, bool threads = false)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest, preprocessorSymbols: Symbols);
        var files = new List<string>();
        foreach (var input in inputs)
        {
            if (Directory.Exists(input) || input.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Directory.Exists(input) ? input : Path.GetDirectoryName(Path.GetFullPath(input))!;
                if (!Directory.Exists(dir)) throw new TranslationException($"folder not found: {dir}");
                files.AddRange(Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
                    .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj" or ".tla")));
            }
            else if (File.Exists(input)) files.Add(input);
            else throw new TranslationException($"file not found: {input}");
        }
        var trees = files.Distinct().Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, path: Path.GetFullPath(f))).ToList();
        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p));
        // Missing package references give compile errors; they are expected, and those types count as outside the class.
        var comp = CSharpCompilation.Create("TlaCsReal", trees, refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var short_ = className.Contains('.') ? className[(className.LastIndexOf('.') + 1)..] : className;
        var found = trees.SelectMany(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => c.Identifier.Text == short_).Select(c => (c, t)))
            .Where(x => !className.Contains('.') || comp.GetSemanticModel(x.t).GetDeclaredSymbol(x.c)?.ToDisplayString() == className)
            .ToList();
        if (found.Count == 0) throw new TranslationException($"no class named {className} in the {files.Count} file{(files.Count == 1 ? "" : "s")} given");
        if (found.Select(x => comp.GetSemanticModel(x.t).GetDeclaredSymbol(x.c)!.ToDisplayString()).Distinct().Count() > 1)
            throw new TranslationException($"more than one class is named {className}; give its full name, such as My.Namespace.{short_}");
        if (found.Count > 1) throw new TranslationException($"{className} is a partial class split over several files; that is not supported yet", found[1].c.Identifier.GetLocation());
        var (cls, tree) = found[0];
        return new Loaded(comp, cls, comp.GetSemanticModel(tree), tree.FilePath) { Real = true, Callers = callers, Methods = methods, Threads = threads };
    }

    public static Loaded Load(IReadOnlyList<string> files)
    {
        var parse = new CSharpParseOptions(LanguageVersion.Latest);
        var trees = new List<SyntaxTree>();
        foreach (var f in files)
        {
            if (!File.Exists(f)) throw new TranslationException($"file not found: {f}");
            trees.Add(CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, path: Path.GetFullPath(f)));
        }
        bool hasAnnotations = trees.Any(t => t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Any(c => c.Identifier.Text == "TlaModelAttribute"));
        if (!hasAnnotations)
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Annotations.cs")!;
            using var r = new StreamReader(s);
            trees.Add(CSharpSyntaxTree.ParseText(r.ReadToEnd(), parse, path: "Annotations.cs"));
        }

        var refs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p));
        var comp = CSharpCompilation.Create("TlaCsModel", trees, refs,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Disable));

        var errors = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count > 0)
        {
            var first = errors[0];
            throw new TranslationException($"the model does not compile: {first.GetMessage()}" + (errors.Count > 1 ? $" (and {errors.Count - 1} more errors)" : ""), first.Location);
        }

        var models = new List<(ClassDeclarationSyntax, SyntaxTree)>();
        foreach (var t in trees)
        {
            var sem = comp.GetSemanticModel(t);
            foreach (var c in t.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var sym = sem.GetDeclaredSymbol(c);
                if (sym is not null && sym.GetAttributes().Any(a => a.AttributeClass?.Name == "TlaModelAttribute"))
                    models.Add((c, t));
            }
        }
        if (models.Count == 0) throw new TranslationException("no class marked [TlaModel] found");
        if (models.Count > 1) throw new TranslationException("more than one [TlaModel] class; check one model at a time", models[1].Item1.Identifier.GetLocation());
        var (cls, tree) = models[0];
        return new Loaded(comp, cls, comp.GetSemanticModel(tree), tree.FilePath);
    }
}

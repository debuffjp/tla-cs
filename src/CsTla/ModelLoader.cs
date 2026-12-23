using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CsTla.Tool;

/// <summary>Compiles the model files with Roslyn so the translator has a semantic model.</summary>
public static class ModelLoader
{
    public sealed record Loaded(CSharpCompilation Compilation, ClassDeclarationSyntax ModelClass, SemanticModel Semantic, string File);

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
        var comp = CSharpCompilation.Create("CsTlaModel", trees, refs,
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

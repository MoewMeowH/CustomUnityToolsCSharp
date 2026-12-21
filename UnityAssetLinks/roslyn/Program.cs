// Extracts type-resolved C# references from a Unity project into TSV files (prototype).
// usage: RefExtract <projectRoot> <outDir> <unityEditorDataDir> <defines;...> [--exclude dir,dir] [dllRoot ...]
// Compiles every .cs under <projectRoot>/Assets (plus the built-in ugui package source) as one compilation,
// so asmdef boundaries are ignored. Package DLLs from Library/ are not available; symbols from them stay unresolved.
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Concurrent;
using System.Reflection.PortableExecutable;

var root = Path.GetFullPath(args[0]);
var outDir = args[1];
var data = args[2];
var defines = args[3].Split(';', StringSplitOptions.RemoveEmptyEntries)
    .Concat(new[] { "UNITY_EDITOR", "UNITY_ANDROID", "UNITY_6000_0_OR_NEWER", "UNITY_2021_3_OR_NEWER", "UNITY_2022_3_OR_NEWER", "UNITY_2023_1_OR_NEWER", "ENABLE_INPUT_SYSTEM", "UNITY_ASSERTIONS" })
    .Distinct().ToArray();
var rest = args.Skip(4).ToList();
var exclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase);  // folder names whose DLLs are not referenced
var ex = rest.IndexOf("--exclude");
if (ex >= 0)
{
    exclude.UnionWith(rest[ex + 1].Split(',', StringSplitOptions.RemoveEmptyEntries));
    rest.RemoveRange(ex, 2);
}
var dllRoots = rest.ToArray();
Directory.CreateDirectory(outDir);
var sw = System.Diagnostics.Stopwatch.StartNew();

var parse = new CSharpParseOptions(LanguageVersion.CSharp9, preprocessorSymbols: defines);
string Rel(string p) => Path.GetRelativePath(root, p).Replace('\\', '/');
bool Skip(string p) => p.Replace('\\', '/').Split('/').Any(exclude.Contains);

var ourFiles = Directory.EnumerateFiles(Path.Combine(root, "Assets"), "*.cs", SearchOption.AllDirectories).ToList();
var ugui = Path.Combine(data, "Resources", "PackageManager", "BuiltInPackages", "com.unity.ugui");
var pkgFiles = Directory.Exists(ugui)
    ? Directory.EnumerateFiles(ugui, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("Tests")).ToList()
    : new List<string>();
var trees = ourFiles.Concat(pkgFiles).AsParallel()
    .Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), parse, f)).ToList();

var refs = new List<MetadataReference>();
var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
void AddDll(string f)
{
    if (!seenNames.Add(Path.GetFileName(f))) return;
    try
    {
        using var s = File.OpenRead(f);
        using var pe = new PEReader(s);
        if (!pe.HasMetadata) return;
    }
    catch { return; }
    refs.Add(MetadataReference.CreateFromFile(f));
}
AddDll(Path.Combine(data, "NetStandard", "ref", "2.1.0", "netstandard.dll"));
var compat = Path.Combine(data, "NetStandard", "compat");  // mscorlib and other facades that Unity DLLs point at
if (Directory.Exists(compat))
    foreach (var f in Directory.EnumerateFiles(compat, "*.dll", SearchOption.AllDirectories)) AddDll(f);
foreach (var f in Directory.EnumerateFiles(Path.Combine(data, "Managed", "UnityEngine"), "*.dll")) AddDll(f);
AddDll(Path.Combine(data, "Managed", "UnityEditor.Graphs.dll"));
foreach (var d in dllRoots)
    foreach (var f in Directory.EnumerateFiles(d, "*.dll", SearchOption.AllDirectories))
        if (!Skip(f)) AddDll(f);

var comp = CSharpCompilation.Create("All", trees, refs,
    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, concurrentBuild: true));
var diag = comp.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
Console.WriteLine($"files {ourFiles.Count} (+{pkgFiles.Count} ugui)  refs {refs.Count}  errors {diag.Count}  {sw.Elapsed.TotalSeconds:F1}s");
foreach (var g in diag.GroupBy(d => d.Id).OrderByDescending(g => g.Count()).Take(8))
    Console.WriteLine($"  {g.Key} x{g.Count()}  e.g. {g.First().GetMessage()}");

var ourSet = new HashSet<string>(ourFiles.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
bool Ours(ISymbol? s) => s != null && s.Locations.Any(l => l.IsInSource && ourSet.Contains(Path.GetFullPath(l.SourceTree!.FilePath)));
string TypeName(ITypeSymbol? t) => t == null ? "" : (t.OriginalDefinition as INamedTypeSymbol)?.Name ?? t.Name;
string Owner(ISymbol s) => s is ITypeSymbol t ? TypeName(t) : TypeName(s.ContainingType);
string Member(ISymbol s) => s is ITypeSymbol ? "" : s is IMethodSymbol m && m.MethodKind == MethodKind.Constructor ? ".ctor" : s.Name;
string Loc(ISymbol s) { var l = s.Locations.FirstOrDefault(x => x.IsInSource); return l == null ? "\t" : $"{Rel(l.SourceTree!.FilePath)}\t{l.GetLineSpan().StartLinePosition.Line + 1}"; }

string Kind(SimpleNameSyntax n, ISymbol sym)
{
    SyntaxNode e = n.Parent is MemberAccessExpressionSyntax ma && ma.Name == n ? ma : n.Parent is MemberBindingExpressionSyntax mb ? mb : n;
    if (n.Parent is QualifiedNameSyntax q && q.Right == n) e = q;
    if (sym is IMethodSymbol)
        return e.Parent is InvocationExpressionSyntax inv && inv.Expression == e ? "call" : "ref";
    if (sym is ITypeSymbol)
    {
        for (SyntaxNode? p = e.Parent; p != null; p = p.Parent)
        {
            if (p is TypeArgumentListSyntax) return "generic-arg";
            if (p is BaseListSyntax) return "inherit";
            if (p is TypeOfExpressionSyntax) return "typeof";
            if (p is AttributeSyntax) return "attribute";
            if (p is ObjectCreationExpressionSyntax) return "new";
            if (p is StatementSyntax || p is MemberDeclarationSyntax) break;
        }
        return "type";
    }
    if (sym is IFieldSymbol || sym is IPropertySymbol || sym is IEventSymbol)
    {
        var p = e.Parent;
        if (p is AssignmentExpressionSyntax a && a.Left == e) return a.IsKind(SyntaxKind.SimpleAssignmentExpression) ? "write" : sym is IEventSymbol ? "subscribe" : "readwrite";
        if (p is PostfixUnaryExpressionSyntax || p is PrefixUnaryExpressionSyntax u && (u.IsKind(SyntaxKind.PreIncrementExpression) || u.IsKind(SyntaxKind.PreDecrementExpression))) return "readwrite";
        if (p is ArgumentSyntax arg && !arg.RefKindKeyword.IsKind(SyntaxKind.None)) return "readwrite";
        return "read";
    }
    return "other";
}

var rows = new ConcurrentBag<string>();
var impl = new ConcurrentBag<string>();
var ser = new ConcurrentBag<string>();
var ourTrees = trees.Where(t => ourSet.Contains(Path.GetFullPath(t.FilePath))).ToList();
Parallel.ForEach(ourTrees, tree =>
{
    var model = comp.GetSemanticModel(tree);
    var path = Rel(tree.FilePath);
    foreach (var n in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
    {
        if (n.Parent is NameColonSyntax || n.Parent is NameEqualsSyntax) continue;
        var info = model.GetSymbolInfo(n);
        var sym = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
        if (sym is IMethodSymbol rm && rm.ReducedFrom != null) sym = rm.ReducedFrom;  // extension call -> declared method
        if (sym == null || !Ours(sym.OriginalDefinition)) continue;
        sym = sym.OriginalDefinition;
        if (sym is ILocalSymbol || sym is IParameterSymbol || sym is IRangeVariableSymbol || sym is ITypeParameterSymbol || sym is INamespaceSymbol) continue;
        var from = model.GetEnclosingSymbol(n.SpanStart);
        while (from != null && from is not IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction and not MethodKind.LocalFunction } && from is not IPropertySymbol && from is not IFieldSymbol && from is not INamedTypeSymbol && from is not IEventSymbol)
            from = from.ContainingSymbol;
        if (from is IMethodSymbol { AssociatedSymbol: { } assoc }) from = assoc;  // property accessor -> property
        var fromType = from is INamedTypeSymbol ft ? ft.Name : from?.ContainingType?.Name ?? "";
        var fromMember = from is INamedTypeSymbol or null ? "" : Member(from);
        var line = n.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
        rows.Add($"{fromType}\t{fromMember}\t{Owner(sym)}\t{Member(sym)}\t{Kind(n, sym)}\t{path}\t{line}");
    }
    foreach (var decl in tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>())
    {
        if (decl is TypeDeclarationSyntax td)
        {
            if (model.GetDeclaredSymbol(td) is not INamedTypeSymbol ts) continue;
            var line = td.Identifier.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            if (ts.BaseType != null && ts.BaseType.SpecialType != SpecialType.System_Object)
                impl.Add($"{ts.Name}\t\t{TypeName(ts.BaseType)}\t\textends\t{path}\t{line}");
            foreach (var i in ts.Interfaces)
                impl.Add($"{ts.Name}\t\t{TypeName(i)}\t\timplements\t{path}\t{line}");
            continue;
        }
        if (decl is MethodDeclarationSyntax or PropertyDeclarationSyntax or EventDeclarationSyntax)
        {
            var s = model.GetDeclaredSymbol(decl);
            if (s == null) continue;
            var line = decl.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            ISymbol? over = s switch { IMethodSymbol m => m.OverriddenMethod, IPropertySymbol p => p.OverriddenProperty, IEventSymbol e => e.OverriddenEvent, _ => null };
            if (over != null) impl.Add($"{s.ContainingType.Name}\t{s.Name}\t{TypeName(over.ContainingType)}\t{over.Name}\toverride\t{path}\t{line}");
            foreach (var it in s.ContainingType.AllInterfaces)
                foreach (var im in it.GetMembers())
                    if (SymbolEqualityComparer.Default.Equals(s.ContainingType.FindImplementationForInterfaceMember(im), s))
                        impl.Add($"{s.ContainingType.Name}\t{s.Name}\t{TypeName(it)}\t{im.Name}\timplements\t{path}\t{line}");
        }
        if (decl is FieldDeclarationSyntax fd)
        {
            foreach (var v in fd.Declaration.Variables)
            {
                if (model.GetDeclaredSymbol(v) is not IFieldSymbol f || f.IsStatic || f.IsConst || f.IsReadOnly) continue;
                var attrs = f.GetAttributes().Select(a => a.AttributeClass?.Name ?? "").ToList();
                var serialized = attrs.Contains("SerializeField") || attrs.Contains("SerializeReference") || (f.DeclaredAccessibility == Accessibility.Public && !attrs.Contains("NonSerializedAttribute") && !attrs.Contains("HideInInspector"));
                if (!serialized) continue;
                var line = v.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
                ser.Add($"{f.ContainingType.Name}\t{f.Name}\t{f.Type.ToDisplayString()}\t{(attrs.Contains("SerializeField") ? "SerializeField" : "public")}\t{path}\t{line}");
            }
        }
    }
});
File.WriteAllLines(Path.Combine(outDir, "code_ref.tsv"), rows);
File.WriteAllLines(Path.Combine(outDir, "code_impl.tsv"), impl);
File.WriteAllLines(Path.Combine(outDir, "ser_decl.tsv"), ser);
Console.WriteLine($"refs {rows.Count}  impl {impl.Count}  serialized fields {ser.Count}  {sw.Elapsed.TotalSeconds:F1}s");
foreach (var g in rows.Select(r => r.Split('\t')[4]).GroupBy(k => k).OrderByDescending(g => g.Count()))
    Console.WriteLine($"  {g.Key} {g.Count()}");

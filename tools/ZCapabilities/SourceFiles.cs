using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>The parsed .cs files of one folder in ordinal path order, without build output.</summary>
static class SourceFiles
{
    // DEBUG as in the build check.ps1 makes: development-only commands are listed too.
    private static readonly CSharpParseOptions _parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Preview).WithDocumentationMode(DocumentationMode.Parse).WithPreprocessorSymbols("DEBUG");

    public static List<(string Path, CompilationUnitSyntax Root)> Parse(string root, string folder) => Directory.EnumerateFiles(Path.Combine(root, folder), "*.cs", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Where(path => !path.Split('/').Any(segment => segment is "bin" or "obj")).Order(StringComparer.Ordinal).Select(path => (path, CSharpSyntaxTree.ParseText(File.ReadAllText(Path.Combine(root, path)), _parseOptions).GetCompilationUnitRoot())).ToList();
}

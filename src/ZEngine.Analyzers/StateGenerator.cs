using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace ZEngine.Analyzers;

/// <summary>
/// Generates, for every partial <c>[State]</c> type with <c>[StateField]</c> members, the code that writes them to and
/// reads them from state text: <c>WriteState</c>, <c>LoadState</c>, <c>ReadState</c> and the hook <c>OnStateRead</c>
/// (docs/模拟状态与回放格式.md 2.1 节). One file per type, no reflection, so JIT and Native AOT behave the same. Problems are
/// reported by <see cref="StateAnalyzer"/>; a type with problems gets nothing.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class StateGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var states = context.SyntaxProvider.ForAttributeWithMetadataName(
            StateModel.StateAttribute,
            static (node, _) => node is TypeDeclarationSyntax,
            static (attributed, cancellation) => StateModel.Read((INamedTypeSymbol)attributed.TargetSymbol, null, cancellation));
        context.RegisterSourceOutput(states, static (output, state) =>
        {
            if (state != null)
                output.AddSource(state.Hint, SourceText.From(state.Code, Encoding.UTF8));
        });
    }
}

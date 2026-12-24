using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

/// <summary>Turns the <c>&lt;summary&gt;</c> of a documented node into one plain-text sentence.</summary>
static class DocText
{
    private const int MaxLength = 160;

    public static string? Summary(SyntaxNode node)
    {
        if (FullSummary(node) is not { } text)
            return null;
        var sentence = FirstSentence(text);
        if (sentence.Length <= MaxLength)
            return sentence;
        return sentence[..(MaxLength - 1)] + "…";
    }

    /// <summary>The whole text of the summary; null when there is none.</summary>
    public static string? FullSummary(SyntaxNode node)
    {
        var doc = node.GetLeadingTrivia().Select(trivia => trivia.GetStructure()).OfType<DocumentationCommentTriviaSyntax>().LastOrDefault();
        var summary = doc?.Content.OfType<XmlElementSyntax>().FirstOrDefault(element => element.StartTag.Name.ToString() == "summary");
        if (summary is null)
            return null;
        var text = Whitespace.Collapse(string.Concat(summary.Content.Select(Render)));
        return text.Length == 0 ? null : text;
    }

    private static string FirstSentence(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '。')
                return text[..(i + 1)];
            if (text[i] == '.' && (i + 1 == text.Length || text[i + 1] == ' '))
                return text[..(i + 1)];
        }
        return text;
    }

    private static string Render(XmlNodeSyntax node) => node switch
    {
        XmlTextSyntax text => TokenText(text.TextTokens),
        XmlCDataSectionSyntax data => TokenText(data.TextTokens),
        XmlElementSyntax element => string.Concat(element.Content.Select(Render)),
        XmlEmptyElementSyntax empty => empty.Attributes.Select(AttributeText).FirstOrDefault(value => value is not null) ?? "",
        _ => ""
    };

    private static string? AttributeText(XmlAttributeSyntax attribute) => attribute switch
    {
        XmlCrefAttributeSyntax cref => StripPrefix(cref.Cref.ToString()),
        XmlNameAttributeSyntax name => name.Identifier.Identifier.Text,
        XmlTextAttributeSyntax text when text.Name.ToString() == "langword" => TokenText(text.TextTokens),
        _ => null
    };

    private static string TokenText(SyntaxTokenList tokens) => string.Concat(tokens.Select(token => token.ValueText));

    private static string StripPrefix(string cref) => cref.Length > 2 && cref[1] == ':' && "TMPFE".Contains(cref[0]) ? cref[2..] : cref;
}

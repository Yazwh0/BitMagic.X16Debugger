using BitMagic.Common;
using BitMagic.X16Debugger.Hovers;
using OmniSharp.Extensions.LanguageServer.Protocol;
using OmniSharp.Extensions.LanguageServer.Protocol.Client.Capabilities;
using OmniSharp.Extensions.LanguageServer.Protocol.Document;
using OmniSharp.Extensions.LanguageServer.Protocol.Models;

namespace BitMagic.X16Debugger.LSP;

/// <summary>
/// Semantic tokens for .bmasm: colours names by what the last good build says they are (a struct, a field, a
/// procedure, a constant...), on top of the TextMate grammar's colours.
/// </summary>
internal class SemanticTokensHandler(DocumentCache documentCache, ServiceManager serviceManager) : SemanticTokensHandlerBase
{
    protected override SemanticTokensRegistrationOptions CreateRegistrationOptions(SemanticTokensCapability capability, ClientCapabilities clientCapabilities) => new()
    {
        DocumentSelector = TextDocumentSelector.ForLanguage("bmasm"),
        Legend = new SemanticTokensLegend
        {
            TokenTypes = new Container<SemanticTokenType>(BmasmTokenTypes.All.Select(i => new SemanticTokenType(i))),
            TokenModifiers = new Container<SemanticTokenModifier>(BmasmTokenTypes.Modifiers.Select(i => new SemanticTokenModifier(i)))
        },
        Full = new SemanticTokensCapabilityRequestFull { Delta = true },
        Range = true
    };

    protected override Task<SemanticTokensDocument> GetSemanticTokensDocument(ITextDocumentIdentifierParams @params, CancellationToken cancellationToken) =>
        Task.FromResult(new SemanticTokensDocument(RegistrationOptions.Legend));

    protected override Task Tokenize(SemanticTokensBuilder builder, ITextDocumentIdentifierParams identifier, CancellationToken cancellationToken)
    {
        var snapshot = serviceManager.HoverSnapshot;
        if (snapshot == null)
            return Task.CompletedTask;

        var path = identifier.TextDocument.Uri.GetFileSystemPath().FixFilename();
        var lines = documentCache.GetFile(path);

        foreach (var token in SemanticTokenScanner.Scan(lines, path, snapshot))
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            if (token.Readonly)
                builder.Push(token.Line, token.Start, token.Length, token.Type, BmasmTokenTypes.Readonly);
            else
                builder.Push(token.Line, token.Start, token.Length, token.Type, Array.Empty<string>());
        }

        return Task.CompletedTask;
    }
}

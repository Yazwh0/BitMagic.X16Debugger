using BitMagic.Common;
using BitMagic.X16Debugger.Builder;
using BitMagic.X16Debugger.Hovers;
using BitMagic.X16Debugger.LSP;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.Hovers;

// Semantic tokens: which words on a line are names, and what the build says each is.
[TestClass]
public class SemanticTokenScannerTests
{
    private const string Source =
@".machine CommanderX16R40
.org $810
.const COUNT = 3
.struct Sprite
    .padvar byte frame
    .padvar Sprite ptr next
.endstruct
    jmp game
.proc game
    .padvar Sprite player
    lda player:frame
    ldy #Sprite:frame
    ldx #COUNT
.loop:
    sta VERA:CTRL
    lda table,x        ; player in a comment
    dex
    bne loop
    rts
.endproc
.table:
    .byte $1f, $20
";

    private string _folder = "";
    private string _path = "";
    private string[] _lines = [];
    private ServiceManager _serviceManager = null!;
    private Emulator _emulator = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _folder = Path.Combine(Path.GetTempPath(), "BitMagicSemanticTokensTest" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
        _path = Path.Combine(_folder, "main.bmasm");
        File.WriteAllText(_path, Source);
        _path = _path.FixFilename();
        _lines = Source.Split('\n').Select(i => i.TrimEnd('\r')).ToArray();

        _emulator = new Emulator();
        _serviceManager = new ServiceManager(_ => _emulator, new FakeEmulatorLogger());

        var projectService = new ProjectService();
        projectService.SetProject(new X16DebugProject { Source = "main.bmasm", BasePath = _folder }, _folder);
        await new ProjectBuilder(projectService, _serviceManager, new FakeEmulatorLogger()).Build();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _emulator.Dispose();
        Directory.Delete(_folder, true);
    }

    private List<BmasmToken> Tokens() => SemanticTokenScanner.Scan(_lines, _path, _serviceManager.HoverSnapshot!);

    // the token for the word on the line containing 'line'
    private BmasmToken? Token(string line, string word, int occurrence = 0)
    {
        var lineNumber = Array.FindIndex(_lines, i => i.Contains(line));
        var column = -1;
        for (var i = 0; i <= occurrence; i++)
            column = _lines[lineNumber].IndexOf(word, column + 1);

        return Tokens().Where(t => t.Line == lineNumber && t.Start == column).Cast<BmasmToken?>().FirstOrDefault();
    }

    [TestMethod]
    [DataRow("    lda player:frame ; x", "player:frame")]
    [DataRow("    lda table,x", "table")]
    [DataRow("    lda (ptr),y", "ptr")]
    [DataRow("    lda #$1f", "")]
    [DataRow("    .byte 0x1f, 'a', \"b c\"", "")]
    [DataRow("    .padvar Sprite player", "Sprite|player")]
    [DataRow(".loop:", "loop")]
    [DataRow(".: bne -", "")]
    [DataRow("    jsr App::counter // comment", "App::counter")]
    [DataRow("    lda #<text ; text", "text")]
    public void Names(string line, string expected)
    {
        Assert.AreEqual(expected, string.Join("|", SemanticTokenScanner.Names(line).Select(i => i.Name)));
    }

    [TestMethod]
    public void Struct_Instance_Field()
    {
        Assert.AreEqual(BmasmTokenTypes.Variable, Token("lda player:frame", "player")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Property, Token("lda player:frame", "frame")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Struct, Token("ldy #Sprite:frame", "Sprite")?.Type);

        var offset = Token("ldy #Sprite:frame", "frame");
        Assert.AreEqual(BmasmTokenTypes.Property, offset?.Type);
        Assert.IsTrue(offset?.Readonly);
    }

    [TestMethod]
    public void Definitions()
    {
        Assert.AreEqual(BmasmTokenTypes.Struct, Token(".padvar Sprite player", "Sprite")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Variable, Token(".padvar Sprite player", "player")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Struct, Token(".padvar Sprite ptr next", "Sprite")?.Type);
    }

    [TestMethod]
    public void Procedures_Labels_Constants()
    {
        Assert.AreEqual(BmasmTokenTypes.Function, Token("jmp game", "game")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Label, Token("bne loop", "loop")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Label, Token(".loop:", "loop")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Label, Token("lda table,x", "table")?.Type);

        var constant = Token("ldx #COUNT", "COUNT");
        Assert.AreEqual(BmasmTokenTypes.Variable, constant?.Type);
        Assert.IsTrue(constant?.Readonly);
    }

    [TestMethod]
    public void MachineRegisters()
    {
        Assert.AreEqual(BmasmTokenTypes.Variable, Token("sta VERA:CTRL", "VERA")?.Type);
        Assert.AreEqual(BmasmTokenTypes.Property, Token("sta VERA:CTRL", "CTRL")?.Type);
    }

    [TestMethod]
    public void OpCodes()
    {
        Assert.AreEqual(BmasmTokenTypes.OpCode, Token("lda player:frame", "lda")?.Type);
        Assert.AreEqual(3, Token("lda player:frame", "lda")?.Length);
        Assert.AreEqual(BmasmTokenTypes.OpCode, Token("dex", "dex")?.Type);
        Assert.IsNull(Token(".byte $1f", "byte"));
    }

    // the grammar doesn't know these, but the build does
    [TestMethod]
    public async Task OpCodes_FollowTheCpu()
    {
        const string source = ".machine CommanderX16\n.cpu WDC65c816\n.org $810\n    rep #$20\n    lda.l @(0x12)\n    xba\n    stp\n";
        File.WriteAllText(_path, source);

        var projectService = new ProjectService();
        projectService.SetProject(new X16DebugProject { SourceOnly = true, Source = "main.bmasm", BasePath = _folder }, _folder);
        await new ProjectBuilder(projectService, _serviceManager, new FakeEmulatorLogger()).Build();

        var tokens = SemanticTokenScanner.Scan(source.Split('\n'), _path, _serviceManager.HoverSnapshot!).Where(i => i.Type == BmasmTokenTypes.OpCode);

        CollectionAssert.AreEqual(new[] { (3, 4, 3), (4, 4, 5), (5, 4, 3), (6, 4, 3) }, tokens.Select(i => (i.Line, i.Start, i.Length)).ToArray());
    }

    [TestMethod]
    public void NotNames()
    {
        // directives, registers, numbers and comments aren't tokens
        Assert.IsNull(Token(".padvar Sprite player", "padvar"));
        Assert.IsNull(Token("lda table,x", "x"));
        Assert.IsNull(Token("lda table,x", "player"));
        Assert.IsNull(Token(".byte $1f", "f"));
    }
}

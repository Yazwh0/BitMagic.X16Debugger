using BitMagic.Common;
using BitMagic.X16Debugger.Builder;
using BitMagic.X16Debugger.Hovers;
using BitMagic.X16Debugger.LSP;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.Hovers;

// Hovering over an opcode, and the sizes of a 65816's registers in the other hovers.
[TestClass]
public class OpCodeHoverTests
{
    private const string Source65816 =
@".org $810
    lda #$12
    clc
    xce
    rep #$30
    lda #$12
    ldx.w #$1234
    jsr draw
    lda.b #@(2 * 3)
    jsr plain
    stp
.proc draw a16 i8 returns a8
    sep #$20
.:  xba
    rts
.endproc
.proc plain
    rts
.endproc
";

    private const string Source65c02 =
@".org $810
    lda $12,x
    beq done
    jsr plain
.done:
    stp
.proc plain
    rts
.endproc
";

    private static async Task<string?> Hover(string source, string? cpu, string line, string at, Func<string, string>? edit = null)
    {
        var folder = Path.Combine(Path.GetTempPath(), "BitMagicHoverTest" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "main.bmasm");
            File.WriteAllText(path, source);

            var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
            var projectService = new ProjectService();
            projectService.SetProject(new X16DebugProject { Source = "main.bmasm", BasePath = folder, Cpu = cpu }, folder);
            await new ProjectBuilder(projectService, serviceManager, new FakeEmulatorLogger()).Build();

            var lines = source.Split('\n').Select(i => i.TrimEnd('\r')).ToArray();
            var number = Array.FindIndex(lines, i => i.Contains(line));
            Assert.AreNotEqual(-1, number, line);
            var text = edit?.Invoke(lines[number]) ?? lines[number];

            return serviceManager.HoverSnapshot!.Hover(path.FixFilename(), number, text, text.IndexOf(at))?.Result.ToMarkdown().Replace("  \n", "\n");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestMethod]
    [DataRow("lda #$12", "lda", "**lda** Load A.\nFlags: N Z\nimmediate, 8 bit, 2 bytes: `A9 12`\nA is 8 bit here")]
    [DataRow("ldx.w", ".w", "**ldx** Load X.\nFlags: N Z\nimmediate, 16 bit, 3 bytes: `A2 34 12`\nX/Y is 16 bit here")]
    [DataRow("rep", "rep", "Makes A 16 bit and X/Y 16 bit")]
    [DataRow("sep", "sep", "Makes A 8 bit")]
    [DataRow("xba", "xba", "**xba** Swap the two halves of A.")]
    [DataRow("lda.b", "lda", "immediate, 8 bit, 2 bytes: `A9 06`")] // from a template
    public async Task On65816(string line, string at, string expected) => StringAssert.Contains(await Hover(Source65816, "WDC65c816", line, at), expected);

    [TestMethod]
    public async Task Immediate_HasItsSize() => Assert.AreEqual("`#$1234` = `$1234` (4660), immediate, 16 bit", await Hover(Source65816, "WDC65c816", "ldx.w", "#$1234"));

    [TestMethod]
    public async Task Procedure_SaysTheSizesItNeeds()
    {
        StringAssert.Contains(await Hover(Source65816, "WDC65c816", "jsr draw", "draw"), "Called with A 16 bit and X/Y 8 bit, returns with A 8 bit and X/Y 8 bit");
        StringAssert.Contains(await Hover(Source65816, "WDC65c816", "jsr plain", "plain"), "Called with A 8 bit and X/Y 8 bit");
    }

    [TestMethod]
    public async Task On65c02()
    {
        Assert.AreEqual("**lda** Load A.\nFlags: N Z\nzero page,X, 2 bytes: `B5 12`", await Hover(Source65c02, null, "lda", "lda"));
        Assert.AreEqual("**beq** Branch if equal, Z is set.\nrelative, 2 bytes: `F0 03`", await Hover(Source65c02, null, "beq", "beq"));
        Assert.IsFalse((await Hover(Source65c02, null, "jsr plain", "plain"))!.Contains("Called with"));
    }

    // what it does is still right for the new opcode, but its bytes aren't
    [TestMethod]
    public async Task EditedSinceTheBuild() =>
        Assert.AreEqual("**ldy** Load Y.\nFlags: N Z", await Hover(Source65c02, null, "lda", "ldy", i => i.Replace("lda", "ldy")));

    [TestMethod]
    public async Task NotAnOpcodeOfThisCpu() => Assert.IsNull(await Hover(Source65c02, null, "lda", "xba", i => i.Replace("lda", "xba")));
}

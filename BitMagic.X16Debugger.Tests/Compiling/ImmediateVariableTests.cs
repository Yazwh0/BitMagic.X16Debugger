using BitMagic.Compiler;
using BitMagic.Compiler.Files;
using BitMagic.X16Debugger.Tests.Variables;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.Compiling;

// A variable used as an immediate, eg 'lda #count', is its address. In zero page that builds, so it's a warning;
// anywhere else it doesn't fit, and the error says why (BitMagic #134)
[TestClass]
public class ImmediateVariableTests
{
    private const string Declarations = @"
.machine CommanderX16R40
.segment ZP $22 $20
    .padvar byte count
    .padvar ushort ptr
.endsegment
.segment BSS $8000 $100
    .padvar byte ram_value
.endsegment
.const SPEED 4
.constvar byte joy_state $30
.segment Main
";

    private static async Task<CompileResult> Compile(string code)
    {
        var project = new Project { Code = new StaticTextFile(Declarations + code, "unittest.bmasm") };
        return await new BitMagic.Compiler.Compiler(project, new(), new FakeEmulatorLogger()).Compile();
    }

    private static string[] Warnings(CompileResult result) => result.Warnings.Where(w => w.Contains("is a variable at")).ToArray();

    [TestMethod]
    [DataRow("lda #count", "count", "$22", "lda")]
    [DataRow("cmp #count", "count", "$22", "cmp")]
    [DataRow("ldx #ptr", "ptr", "$23", "ldx")]
    [DataRow("lda #ptr+1", "ptr", "$23", "lda")]
    [DataRow("lda #joy_state", "joy_state", "$30", "lda")]
    public async Task ZeroPage_Warns(string line, string name, string address, string opCode)
    {
        var result = await Compile($"    {line}\n    stp");

        var warnings = Warnings(result);
        Assert.AreEqual(1, warnings.Length, string.Join("\n", result.Warnings));
        StringAssert.Contains(warnings[0], $"'{name}' is a variable at {address}, so '{line.Split(' ')[1]}' is its address, not its value.");
        StringAssert.Contains(warnings[0], $"Use '{opCode} {name}' for the value, or '#<{name}' if you want the address.");
    }

    [TestMethod]
    [DataRow("lda #<count")]
    [DataRow("lda #>ram_value")]
    [DataRow("ldx #<ptr")]
    [DataRow("lda count")]
    [DataRow("sta ptr")]
    [DataRow("lda #SPEED")]
    [DataRow("lda #DC_SEL_2")]
    [DataRow("lda #4")]
    [DataRow("lda #$22")]
    [DataRow("lda #'c'")]
    [DataRow("lda #<(ram_value+4)")]
    [DataRow("lda #>(ram_value+4)")]
    [DataRow("lda #<joy_state")]
    public async Task NoWarning(string line)
    {
        var result = await Compile($"    {line}\n    stp");

        Assert.AreEqual(0, Warnings(result).Length, string.Join("\n", result.Warnings));
    }

    // declared after it's used, so the line is only finished on a later pass: it still warns, once
    [TestMethod]
    public async Task DeclaredLater_WarnsOnce()
    {
        var result = await Compile(@"
    lda #later
    stp
.segment ZP2 $40 $10
    .padvar byte later
.endsegment");

        var warnings = Warnings(result);
        Assert.AreEqual(1, warnings.Length, string.Join("\n", result.Warnings));
        StringAssert.Contains(warnings[0], "'later' is a variable at $40");
    }

    [TestMethod]
    public async Task OutsideZeroPage_SaysWhy()
    {
        try
        {
            await Compile("    lda #ram_value\n    stp");
        }
        catch (Exception e)
        {
            StringAssert.Contains(e.Message, "'ram_value' is a variable at $8000, so '#ram_value' is its address, which doesn't fit in a byte.");
            StringAssert.Contains(e.Message, "Use 'lda ram_value' for its value, or '#<ram_value' for the address's low byte.");
            return;
        }

        Assert.Fail("Expected the code not to compile.");
    }
}

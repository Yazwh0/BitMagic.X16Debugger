using BitMagic.Compiler;
using BitMagic.Compiler.Files;
using BitMagic.X16Debugger.Tests.Variables;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.Compiling;

// A segment written to a file of its own with no address is compiled for wherever the segment before it ended, so it
// only works loaded there: the compiler warns (BitMagic #132)
[TestClass]
public class SegmentWithoutAddressTests
{
    private static async Task<CompileResult> Compile(string code)
    {
        var project = new Project { Code = new StaticTextFile(code, "unittest.bmasm") };
        return await new BitMagic.Compiler.Compiler(project, new(), new FakeEmulatorLogger()).Compile();
    }

    private static string[] Warnings(CompileResult result) => result.Warnings.Where(w => w.Contains("has no address")).ToArray();

    [TestMethod]
    public async Task OwnFile_NoAddress_Warns()
    {
        var result = await Compile(@"
.machine CommanderX16R40
.org $810
    lda value
    stp
.segment DATA _ _ DATA.BIN
.value:
    .byte $42");

        var warnings = Warnings(result);
        Assert.AreEqual(1, warnings.Length);
        var start = result.State.Segments["DATA"].StartAddress;
        StringAssert.Contains(warnings[0], $"'DATA.BIN' is compiled for ${start:X4}, where 'Main' ended");
        StringAssert.Contains(warnings[0], "Line 6 in file 'unittest.bmasm'");
    }

    [TestMethod]
    public async Task OwnFile_WithAddress_NoWarning()
    {
        var result = await Compile(@"
.machine CommanderX16R40
.org $810
    stp
.segment DATA $6000 _ DATA.BIN
    .byte $42");

        Assert.AreEqual(0, Warnings(result).Length);
    }

    [TestMethod]
    public async Task OwnFile_NoData_NoWarning()
    {
        var result = await Compile(@"
.machine CommanderX16R40
.org $810
    stp
.segment DATA _ _ DATA.BIN");

        Assert.AreEqual(0, Warnings(result).Length);
    }

    [TestMethod]
    public async Task SharedFile_FirstHasAddress_NoWarning()
    {
        var result = await Compile(@"
.machine CommanderX16R40
.org $810
    stp
.segment DATA $6000 _ DATA.BIN
    .byte $42
.segment MORE _ _ DATA.BIN
    .byte $43");

        Assert.AreEqual(0, Warnings(result).Length);
    }
}

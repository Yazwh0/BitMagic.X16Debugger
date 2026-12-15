using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests;

[TestClass]
public class KernalFileStateTests
{
    // a 102 byte file whose header says $0801, loaded with X/Y = $A000
    [TestMethod]
    [DataRow(0, 0xa000, 100, true)]    // to X/Y, header skipped: LOAD "FILE",8 with an address, or a program's own load
    [DataRow(1, 0x0801, 100, true)]    // to the header's address: LOAD "FILE",8,1
    [DataRow(2, 0xa000, 102, false)]   // to X/Y, headerless: the whole file
    [DataRow(15, 0x0801, 100, true)]   // anything else goes by the header, as 1 does
    public void LoadTarget(int secondaryAddress, int address, int length, bool hasHeader)
    {
        var state = new KernalFileState { SecondaryAddress = secondaryAddress, HeaderAddress = 0x0801 };

        var target = state.LoadTarget(0x00, 0xa0, 102);

        Assert.AreEqual(address, target.Address);
        Assert.AreEqual(length, target.Length);
        Assert.AreEqual(hasHeader, target.HasHeader);
    }

    [TestMethod]
    public void A_File_Of_Only_A_Header_Loads_Nothing()
    {
        var state = new KernalFileState { SecondaryAddress = 1, HeaderAddress = 0x0801 };

        Assert.AreEqual(0, state.LoadTarget(0, 0, 2).Length);
    }
}

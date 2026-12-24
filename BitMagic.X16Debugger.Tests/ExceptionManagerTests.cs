using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests;

// The "SD Card Misuse" exception filter turns on the emulator's stop for a command sent to the SD card mid read
// (BitMagic #194)
[TestClass]
public class ExceptionManagerTests
{
    [TestMethod]
    public void SdCardMisuse_IsAFilter_OnByDefault()
    {
        var filter = ExceptionManager.GetExceptionList().Single(i => i.Filter == "SPI");

        Assert.AreEqual("SD Card Misuse", filter.Label);
        Assert.IsTrue(filter.Default);
    }

    [TestMethod]
    public void SdCardMisuse_SetsTheEmulatorsStop()
    {
        using var emulator = new Emulator();
        var manager = new ExceptionManager(emulator, new IdManager());

        var response = manager.SetExceptionBreakpointsRequest(new SetExceptionBreakpointsArguments { Filters = ["EXP", "SPI"] });
        Assert.IsTrue(emulator.SpiMisuseStops);
        Assert.AreEqual(0, response.Breakpoints.Count(i => i.Verified == false));

        manager.SetExceptionBreakpointsRequest(new SetExceptionBreakpointsArguments { Filters = ["EXP"] });
        Assert.IsFalse(emulator.SpiMisuseStops);
    }
}

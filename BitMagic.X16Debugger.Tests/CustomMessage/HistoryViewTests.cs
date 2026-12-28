using BitMagic.X16Debugger.CustomMessage;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.CustomMessage;

// What ran, latest first, with the registers the CPU has, at the size it was using them
[TestClass]
public class HistoryViewTests
{
    private static HistoryRequestResponse Run(string cpu, params byte[] code)
    {
        var serviceManager = new ServiceManager(_ => new Emulator(new EmulatorOptions { Cpu = cpu }), new FakeEmulatorLogger());
        var emulator = serviceManager.Emulator;

        code.CopyTo(emulator.Memory[0x810..]);
        emulator.Pc = 0x810;
        emulator.Cpu.StackPointer = 0x1f0;
        Assert.AreEqual(Emulator.EmulatorResult.DebugOpCode, emulator.Emulate());

        return HistoryRequestHandler.HandleRequest(new HistoryRequestArguments { Message = "history" }, emulator, serviceManager.SourceMapManager, serviceManager.DebugableFileManager);
    }

    [TestMethod]
    public void Wdc65c02()
    {
        var history = Run("WDC65c02", 0xa9, 0x34, 0xdb);    // lda #$34, stp

        CollectionAssert.AreEqual(new[] { "A", "X", "Y", "SP" }, history.RegisterNames);
        Assert.AreEqual("lda #$34", history.HistoryItems[1].OpCode);
        CollectionAssert.AreEqual(new[] { "34", "00", "00", "F0" }, history.HistoryItems[0].Registers);
        Assert.AreEqual((0x34, 0xf0), (history.HistoryItems[0].A, history.HistoryItems[0].Sp));
    }

    [TestMethod]
    public void Wdc65c816()
    {
        var history = Run("WDC65c816",
            0xa9, 0x34,                 // lda #$34
            0x18, 0xfb,                 // clc, xce
            0xc2, 0x30,                 // rep #$30
            0xa9, 0x34, 0x12,           // lda #$1234
            0xa2, 0x78, 0x56,           // ldx #$5678
            0xe2, 0x20,                 // sep #$20
            0x22, 0x23, 0x08, 0x00,     // jsl $000823
            0xdb,                       // stp, at $0822
            0xdb);

        CollectionAssert.AreEqual(new[] { "A", "B", "X", "Y", "SP", "D", "DBR", "PBR", "E" }, history.RegisterNames);

        CollectionAssert.AreEqual(new[] { "stp ", "jsl $000823", "sep #$20", "ldx #$5678", "lda #$1234", "rep #$30", "xce ", "clc ", "lda #$34" },
            history.HistoryItems.Take(9).Select(i => i.OpCode).ToArray());

        CollectionAssert.AreEqual(new[] { "34", "12", "5678", "0000", "01ED", "0000", "00", "00", "0" }, history.HistoryItems[0].Registers);
        CollectionAssert.AreEqual(new[] { "1234", "12", "5678", "0000", "01F0", "0000", "00", "00", "0" }, history.HistoryItems[2].Registers);
        CollectionAssert.AreEqual(new[] { "34", "00", "00", "00", "01F0", "0000", "00", "00", "1" }, history.HistoryItems[7].Registers);
        Assert.AreEqual((0x34, 0x5678), (history.HistoryItems[0].A, history.HistoryItems[0].X));
    }
}

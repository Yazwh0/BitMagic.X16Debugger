using BitMagic.Common.Address;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests;

// The top of the call stack should be the instruction that stopped the CPU. After an STP the Pc has moved past it, and
// after a BRK (when BRK stops the emulator) the Pc is already at the IRQ handler.
[TestClass]
public class StackManagerTests
{
    private const int Start = 0x810;

    private static ServiceManager Run(byte[] code, Emulator.EmulatorResult expected, bool brkCausesStop = false)
    {
        var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
        var emulator = serviceManager.Emulator;

        code.CopyTo(emulator.Memory[Start..]);
        emulator.Pc = Start;
        emulator.Brk_Causes_Stop = brkCausesStop;

        var result = emulator.Emulate();
        Assert.AreEqual(expected, result);

        serviceManager.StackManager.StopReason = result;
        serviceManager.StackManager.GenerateCallStack();

        return serviceManager;
    }

    private static string Reference(int address) => AddressFunctions.GetDebuggerAddressString(address, 0, 0);

    [TestMethod]
    public void Stp_ShowsTheStp()
    {
        var serviceManager = Run([0xea, 0xdb], Emulator.EmulatorResult.DebugOpCode);   // nop, stp
        Assert.AreEqual(Start + 2, serviceManager.Emulator.Pc, "The Pc should have moved past the STP.");

        var top = serviceManager.StackManager.CallStack.First().StackFrame;

        Assert.AreEqual(Reference(Start + 1), top.InstructionPointerReference);
        StringAssert.StartsWith(top.Name, "> STP: ");
    }

    [TestMethod]
    public void Brk_ShowsTheBrk()
    {
        var serviceManager = Run([0xea, 0x00, 0x00], Emulator.EmulatorResult.BrkHit, brkCausesStop: true);   // nop, brk + signature
        Assert.AreNotEqual(Start + 1, serviceManager.Emulator.Pc, "The Pc should be at the IRQ handler.");

        var frames = serviceManager.StackManager.CallStack.Select(i => i.StackFrame).ToList();

        Assert.AreEqual(Reference(Start + 1), frames[0].InstructionPointerReference);
        StringAssert.StartsWith(frames[0].Name, "> BRK: ");
        Assert.AreEqual(1, frames.Count, "The BRK's own frame from the stack shouldn't be repeated.");
    }

    // The 65816's stack can be anywhere. This moves it, then calls something which stops.
    [TestMethod]
    [DataRow(0x01f0, 0x1f0 - 2, 17)]
    [DataRow(0x5000, 0x5000 - 2, 0x100)]
    public void Jsr_WithTheStackMoved(int stack, int stackPointer, int entries)
    {
        var serviceManager = new ServiceManager(_ => new Emulator(new EmulatorOptions { Cpu = "WDC65c816" }), new FakeEmulatorLogger());
        var emulator = serviceManager.Emulator;

        byte[] code = [
            0x18, 0xfb,                                     // clc, xce
            0xc2, 0x30,                                     // rep #$30
            0xa9, (byte)stack, (byte)(stack >> 8), 0x1b,    // lda #stack, tcs
            0x20, 0x00, 0x09];                              // jsr $0900
        code.CopyTo(emulator.Memory[Start..]);
        emulator.Memory[0x900] = 0xdb;
        emulator.Pc = Start;

        Assert.AreEqual(Emulator.EmulatorResult.DebugOpCode, emulator.Emulate());
        Assert.AreEqual((uint)stackPointer, emulator.Cpu.StackPointer);

        serviceManager.StackManager.StopReason = Emulator.EmulatorResult.DebugOpCode;
        serviceManager.StackManager.GenerateCallStack();
        serviceManager.StackManager.Invalidate();

        var frames = serviceManager.StackManager.CallStack.Select(i => i.StackFrame.InstructionPointerReference).ToList();
        CollectionAssert.AreEqual(new[] { Reference(0x900), Reference(Start + 8) }, frames);
        Assert.AreEqual(entries, serviceManager.StackManager.GetStack().Variables.Count);

        // where a step out stops
        Assert.IsNotNull(serviceManager.StackManager.SetBreakpointOnCaller());
        Assert.AreEqual(1, emulator.StackBreakpoints[stack]);
    }

    // Something that's called or interrupted is on the call stack where it happened, and a step out stops where it goes back
    // to. The handlers are at $0900, which stops, then returns.
    [TestMethod]
    [DataRow("WDC65c02", false, new byte[] { 0x20, 0x00, 0x09 }, 0x60, "(00:0812)", 3, 2)]          // jsr, rts
    [DataRow("WDC65c02", false, new byte[] { 0x00, 0x00 }, 0x40, "BRK: (00:0812)", 2, 3)]           // brk, rti
    [DataRow("WDC65c816", false, new byte[] { 0x20, 0x00, 0x09 }, 0x60, "(00:0812)", 3, 2)]
    [DataRow("WDC65c816", false, new byte[] { 0x22, 0x00, 0x09, 0x00 }, 0x6b, "(00:0812)", 4, 3)]   // jsl, rtl
    [DataRow("WDC65c816", false, new byte[] { 0x02, 0x00 }, 0x40, "COP: (00:0812)", 2, 3)]          // cop, rti
    [DataRow("WDC65c816", true, new byte[] { 0x20, 0x00, 0x09 }, 0x60, "(00:0812)", 3, 2)]
    [DataRow("WDC65c816", true, new byte[] { 0x22, 0x00, 0x09, 0x00 }, 0x6b, "(00:0812)", 4, 3)]
    [DataRow("WDC65c816", true, new byte[] { 0x02, 0x00 }, 0x40, "COP: (00:0812)", 2, 4)]
    [DataRow("WDC65c816", true, new byte[] { 0x00, 0x00 }, 0x40, "BRK: (00:0812)", 2, 4)]
    public void CallAndStepOut(string cpu, bool native, byte[] call, int back, string name, int length, int pushed)
    {
        var serviceManager = ForInterrupts(cpu);
        var emulator = serviceManager.Emulator;

        // nop and nop, or clc and xce
        byte[] code = [(byte)(native ? 0x18 : 0xea), (byte)(native ? 0xfb : 0xea), .. call, 0xea, 0xdb];
        code.CopyTo(emulator.Memory[Start..]);
        byte[] handler = [0xdb, (byte)back];
        handler.CopyTo(emulator.Memory[0x900..]);
        emulator.Pc = Start;

        CheckStepOut(serviceManager, name, Start + 2, Start + 2 + length, pushed);
    }

    [TestMethod]
    [DataRow("WDC65c02", false, false, "INT: ", 3)]
    [DataRow("WDC65c02", false, true, "NMI: ", 3)]
    [DataRow("WDC65c816", false, false, "INT: ", 3)]
    [DataRow("WDC65c816", false, true, "NMI: ", 3)]
    [DataRow("WDC65c816", true, false, "INT: ", 4)]
    [DataRow("WDC65c816", true, true, "NMI: ", 4)]
    public void InterruptAndStepOut(string cpu, bool native, bool nmi, string prefix, int pushed)
    {
        var serviceManager = ForInterrupts(cpu);
        var emulator = serviceManager.Emulator;

        byte[] code = [0xea, 0xea, 0xdb];
        code.CopyTo(emulator.Memory[Start..]);
        byte[] handler = [0xdb, 0x40];    // stp, rti
        handler.CopyTo(emulator.Memory[0x900..]);
        emulator.Pc = Start;

        if (emulator.Cpu is Cpu65816 cpu65816)
            cpu65816.Emulation = !native;

        emulator.InterruptDisable = false;
        if (nmi)
            emulator.Nmi = true;
        else
            (emulator.InterruptHit, emulator.InterruptMask) = (InterruptSource.Vsync, InterruptSource.Vsync);

        CheckStepOut(serviceManager, prefix + "(00:0810)", Start, Start, pushed);
    }

    // with the vectors that are used here all going to $0900
    private static ServiceManager ForInterrupts(string cpu)
    {
        var serviceManager = new ServiceManager(_ => new Emulator(new EmulatorOptions { Cpu = cpu }), new FakeEmulatorLogger());

        foreach (var vector in (int[])[0xffe4, 0xffe6, 0xffea, 0xffee, 0xfff4, 0xfffa, 0xfffe])
            (serviceManager.Emulator.RomBank[vector - 0xc000], serviceManager.Emulator.RomBank[vector - 0xc000 + 1]) = (0x00, 0x09);

        return serviceManager;
    }

    private static void CheckStepOut(ServiceManager serviceManager, string name, int from, int returnsTo, int pushed)
    {
        var emulator = serviceManager.Emulator;
        var sp = emulator.Cpu.StackSlot(0);

        Assert.AreEqual(Emulator.EmulatorResult.DebugOpCode, emulator.Emulate());
        Assert.AreEqual(0x901u, emulator.Pc);
        Assert.AreEqual(sp - pushed, emulator.Cpu.StackSlot(0));

        serviceManager.StackManager.StopReason = Emulator.EmulatorResult.DebugOpCode;
        serviceManager.StackManager.GenerateCallStack();

        var frames = serviceManager.StackManager.CallStack.Select(i => i.StackFrame).ToList();
        Assert.AreEqual(2, frames.Count, string.Join(", ", frames.Select(i => i.Name)));
        Assert.AreEqual(Reference(from), frames[1].InstructionPointerReference);
        StringAssert.StartsWith(frames[1].Name, name[..name.IndexOf('(')]);
        StringAssert.Contains(frames[1].Name, name[name.IndexOf('(')..]);

        Assert.IsNotNull(serviceManager.StackManager.SetBreakpointOnCaller());
        Assert.AreEqual(1, emulator.StackBreakpoints[sp]);

        emulator.InterruptHit = InterruptSource.None; // or it's taken again
        Assert.AreEqual(Emulator.EmulatorResult.Breakpoint, emulator.Emulate());
        Assert.AreEqual((uint)returnsTo, emulator.Pc);
        Assert.AreEqual(1u, emulator.State.StackBreakpointHit);
        Assert.AreEqual(sp, emulator.Cpu.StackSlot(0));
    }

    // A JSR in banked RAM should be on the call stack. The CPU copies it into bank 2 and runs it. The JSR goes to $0900,
    // which either stops straight away, so bank 2 is still current (the core copies it back to RamBank when it stops),
    // or switches to bank 3 first.
    [TestMethod]
    [DataRow(false, DisplayName = "JsrInBankedRam_CurrentBank")]
    [DataRow(true, DisplayName = "JsrInBankedRam_OtherBank")]
    public void JsrInBankedRam(bool switchBank)
    {
        var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
        var emulator = serviceManager.Emulator;

        byte[] main = [
            0xa9, 0x02,             // lda #2
            0x85, 0x00,             // sta $00      ; ram bank 2
            0xa2, 0x02,             // ldx #2
            0xbd, 0x80, 0x08,       // lda $0880, x
            0x9d, 0x00, 0xa0,       // sta $a000, x
            0xca,                   // dex
            0x10, 0xf7,             // bpl -9
            0x4c, 0x00, 0xa0,       // jmp $a000
        ];
        main.CopyTo(emulator.Memory[Start..]);

        byte[] banked = [0x20, 0x00, 0x09];     // jsr $0900, copied to $a000
        banked.CopyTo(emulator.Memory[0x880..]);

        byte[] sub = switchBank
            ? [0xa9, 0x03, 0x85, 0x00, 0xdb]    // lda #3, sta $00, stp
            : [0xdb];                           // stp
        sub.CopyTo(emulator.Memory[0x900..]);

        emulator.Pc = Start;
        var result = emulator.Emulate();
        Assert.AreEqual(Emulator.EmulatorResult.DebugOpCode, result);
        Assert.AreEqual(switchBank ? 3 : 2, emulator.Memory[0x00], "RAM bank");

        serviceManager.StackManager.StopReason = result;
        serviceManager.StackManager.GenerateCallStack();

        var frames = serviceManager.StackManager.CallStack.Select(i => i.StackFrame).ToList();

        Assert.AreEqual(2, frames.Count, string.Join(", ", frames.Select(i => i.Name)));
        Assert.AreEqual(AddressFunctions.GetDebuggerAddressString(0xa000, 2, 0), frames[1].InstructionPointerReference);
        Assert.IsFalse(frames[1].Name.StartsWith("BRK"), frames[1].Name);
    }

    // the same stop as Stp_ShowsTheStp, but without knowing why it stopped, so the Pc is shown as it is
    [TestMethod]
    public void NoStopReason_ShowsThePc()
    {
        var serviceManager = Run([0xea, 0xdb], Emulator.EmulatorResult.DebugOpCode);
        serviceManager.StackManager.StopReason = null;
        serviceManager.StackManager.GenerateCallStack();

        var top = serviceManager.StackManager.CallStack.First().StackFrame;

        Assert.AreEqual(Reference(Start + 2), top.InstructionPointerReference);
        Assert.AreEqual("> ", top.Name[..2]);
        Assert.IsFalse(top.Name.StartsWith("> STP: "));
    }
}

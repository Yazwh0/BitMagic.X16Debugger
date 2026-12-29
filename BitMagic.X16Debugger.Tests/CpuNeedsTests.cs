using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.Machines;
using BitMagic.X16Debugger.Extensions;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests;

// The register sizes the kernal and compiled code need, what it says when they're wrong, and the disassembly using them
[TestClass]
public class CpuNeedsTests
{
    private readonly ServiceManager _serviceManager = new(_ => new Emulator(new EmulatorOptions { Cpu = "WDC65c816" }), new FakeEmulatorLogger());
    private Emulator Emulator => _serviceManager.Emulator;
    private Cpu65816 Cpu => (Cpu65816)Emulator.Cpu;
    private IReadOnlyList<CpuSetting> Settings => Emulator.GetCpuDefinition().Settings;

    // calls it from $0813 in native mode, stopping if it isn't as it's needed
    private Emulator.EmulatorResult Call(int address, bool a16, bool x16, Action? setup = null)
    {
        Emulator.SetKernalNeeds(Target.Default.Machine);
        Emulator.StopWhenNotAsNeeded = true;

        (Cpu.Emulation, Cpu.Memory8Bit, Cpu.Index8Bit, Cpu.StackPointer) = (false, !a16, !x16, 0x1f0);
        setup?.Invoke();

        byte[] code = [0xea, 0xea, 0xea, 0x20, (byte)address, (byte)(address >> 8), 0xdb];
        code.CopyTo(Emulator.Memory[0x810..]);
        for (var i = 0; i < 0x4000; i++)
            Emulator.RomBank[i] = 0xdb;
        Emulator.Pc = 0x810;
        return Emulator.Emulate();
    }

    [TestMethod]
    [DataRow(0xffd2, false, false, "")]
    [DataRow(0xffd2, true, false, "The kernal routine at $FFD2 needs A as 8 bit, and it's 16 bit ('sep #$20' sets it).")]
    [DataRow(0xffd2, true, true, "The kernal routine at $FFD2 needs A as 8 bit, and it's 16 bit ('sep #$20' sets it). It needs X/Y as 8 bit, and it's 16 bit ('sep #$10' sets it).")]
    [DataRow(0xfea8, true, true, "")]
    [DataRow(0xfea8, false, true, "The kernal routine at $FEA8 needs A as 16 bit, and it's 8 bit ('rep #$20' sets it).")]
    [DataRow(0xff6e, true, true, "")]
    public void KernalRoutine(int address, bool a16, bool x16, string expected)
    {
        var result = Call(address, a16, x16);

        Assert.AreEqual(expected == "" ? Emulator.EmulatorResult.DebugOpCode : Emulator.EmulatorResult.Breakpoint, result);
        if (expected == "")
            return;

        Assert.AreEqual(Emulator.BreakpointSourceType.Settings, Emulator.BreakpointSource);
        Assert.AreEqual(expected, Emulator.WhyNotAsNeeded(_serviceManager.SourceMapManager));
    }

    [TestMethod]
    public void KernalRoutine_DirectPageAndStack()
    {
        Assert.AreEqual(Emulator.EmulatorResult.Breakpoint, Call(0xffd2, false, false, () => (Cpu.D, Cpu.StackPointer) = (0x2000, 0x5000)));
        Assert.AreEqual("The kernal routine at $FFD2 needs the direct page at $0000, and it's at $2000. It needs the stack between $0100 and $01FF, and it's at $4FFE.",
            Emulator.WhyNotAsNeeded(_serviceManager.SourceMapManager));
    }

    // BASIC's bank passes calls on to the kernal's, with code in RAM
    [TestMethod]
    [DataRow(0x029e, true)]
    [DataRow(0xfda0, true)]
    [DataRow(0x0810, false)]
    public void KernalRoutine_CalledByTheKernal(int from, bool isFine)
    {
        Assert.AreEqual(Emulator.EmulatorResult.Breakpoint, Call(0xffd2, true, false));
        Emulator.StackInfo[Cpu.StackSlot(1)] = (uint)from;
        Assert.AreEqual(isFine, Emulator.WhyNotAsNeeded(_serviceManager.SourceMapManager) == null);
    }

    // it doesn't start with the kernal's bank, and changing it brings them in
    [TestMethod]
    public void KernalRoutine_InAnotherBank()
    {
        Emulator.SetKernalNeeds(Target.Default.Machine);
        foreach (var bank in new[] { 0, 4, 31 })
            Assert.IsTrue(CodeSettings.HasNeeds(Emulator.Breakpoints[AddressFunctions.GetMemoryLocations(bank, 0xffd2).secondAddress]), $"bank {bank}");
        Assert.IsFalse(CodeSettings.HasNeeds(Emulator.Breakpoints[AddressFunctions.GetMemoryLocations(32, 0xffd2).secondAddress]));
    }

    [TestMethod]
    public void BreakpointsKeepWhatsNeeded()
    {
        Emulator.SetKernalNeeds(Target.Default.Machine);
        _serviceManager.BreakpointManager.DebuggerBreakpoints.Add(0xffd5);
        _serviceManager.BreakpointManager.SetDebuggerBreakpoints();

        var flags = Emulator.Breakpoints[AddressFunctions.GetMemoryLocations(0, 0xffd5).secondAddress];
        Assert.AreEqual(DebugConstants.SystemBreakpoint, flags & 0xff);
        Assert.IsTrue(CodeSettings.HasNeeds(flags));
    }

    // code that's been copied there isn't what was compiled
    [TestMethod]
    public void OverwrittenCode_IsForgotten()
    {
        (Cpu.Emulation, Cpu.Memory8Bit, Emulator.Pc) = (false, true, 0x810);
        Emulator.Breakpoints[0x810] = CodeSettings.ForNeeds(CpuSettings.Unknown(Settings).With(Settings[0], 1));

        Assert.IsNull(Emulator.WhyNotAsNeeded(_serviceManager.SourceMapManager));
        Assert.IsFalse(CodeSettings.HasNeeds(Emulator.Breakpoints[0x810]));
    }

    [TestMethod]
    public void AFilter_OnByDefault_SetsTheEmulatorsStop()
    {
        Assert.IsTrue(ExceptionManager.GetExceptionList().Single(i => i.Filter == "CPU").Default);

        var manager = new ExceptionManager(Emulator, new IdManager());
        manager.SetExceptionBreakpointsRequest(new SetExceptionBreakpointsArguments { Filters = ["CPU"] });
        Assert.IsTrue(Emulator.StopWhenNotAsNeeded);
        manager.SetExceptionBreakpointsRequest(new SetExceptionBreakpointsArguments { Filters = [] });
        Assert.IsFalse(Emulator.StopWhenNotAsNeeded);
    }

    // as it ran, though nothing before it in memory says so
    [TestMethod]
    public void Disassembly_HasTheSizesItRanWith()
    {
        byte[] code = [0x18, 0xfb, 0xc2, 0x20, 0x4c, 0x00, 0x09];   // clc, xce, rep #$20, jmp $0900
        code.CopyTo(Emulator.Memory[0x810..]);
        byte[] other = [0xa9, 0x34, 0x12, 0xdb];                    // lda #$1234, stp
        other.CopyTo(Emulator.Memory[0x900..]);
        Emulator.Pc = 0x810;
        Assert.AreEqual(Emulator.EmulatorResult.DebugOpCode, Emulator.Emulate());

        var id = _serviceManager.DisassemblerManager.GetDisassemblyId(0x900, 0, 0);
        var lines = _serviceManager.IdManager.GetObject<BitMagic.Decompiler.DecompileReturn>(id)!;
        lines.GetContent();
        StringAssert.Contains(string.Join("\n", lines.Items.Values.Select(i => i.Instruction)), "lda #$1234");
    }
}

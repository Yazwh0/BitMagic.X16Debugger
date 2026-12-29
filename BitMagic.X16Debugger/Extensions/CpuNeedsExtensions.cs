using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.X16Emulator;

namespace BitMagic.X16Debugger.Extensions;

/// <summary>
/// What the emulator keeps with each address about the CPU's settings, eg a 65816's register sizes: see CodeSettings.
/// </summary>
internal static class CpuNeedsExtensions
{
    private const int KernalStart = 0xc000;
    private const int KernalBanks = 32;     // the banks after these are for cartridges
    private const int KernalRamEnd = 0x400; // below this is its variables, and the code it changes banks with

    /// <summary>
    /// What's known of the settings for the instruction at an index into Emulator.Breakpoints: what they were when it last
    /// ran, or if it hasn't, what it's compiled for.
    /// </summary>
    public static CpuSettings KnownSettings(this Emulator emulator, ICpu cpu, int offset)
    {
        var flags = emulator.Breakpoints[offset];
        return CodeSettings.GetRanWith(cpu.Settings, flags) ?? CodeSettings.GetNeeds(cpu.Settings, flags);
    }

    /// <summary>
    /// Has the core check how the CPU is set at each of the kernal's routines, for a CPU with settings. After loading the ROM.
    /// </summary>
    public static void SetKernalNeeds(this Emulator emulator, IMachine machine)
    {
        var cpu = emulator.GetCpuDefinition();
        if (cpu.Settings.Count == 0)
            return;

        for (var address = KernalStart; address < 0x10000; address++)
        {
            if (machine.GetRoutineSettings(cpu, address) is not { } routine)
                continue;

            // extapi16 only needs one of them, and is the only one that isn't 65C02 code
            var needs = CodeSettings.ForNeeds(routine.Entry, cpu.Settings.All(i => routine.Entry[i] != null));
            if (needs == 0)
                continue;

            // other banks have the kernal's jump table too
            for (var bank = 0; bank < KernalBanks; bank++)
            {
                var (_, offset) = AddressFunctions.GetMemoryLocations(bank, address);
                emulator.Breakpoints[offset] = (emulator.Breakpoints[offset] & ~CodeSettings.NeedsMask) | needs;
            }
        }
    }

    /// <summary>
    /// Why the instruction at the PC won't do what it should with the CPU as it's set, or null if it will.
    /// </summary>
    public static string? WhyNotAsNeeded(this Emulator emulator, SourceMapManager sourceMapManager)
    {
        var pc = (int)emulator.Pc;
        var flags = emulator.Breakpoints[pc];
        if (!CodeSettings.HasNeeds(flags))
            return null;

        var cpu = emulator.GetCpuDefinition();
        var differences = CodeSettings.GetNeeds(cpu.Settings, flags).Differences(CpuSettings.FromFlags(cpu.Settings, emulator.Cpu.Status)).ToList();

        if (pc >= KernalStart && emulator.RomBankAct < KernalBanks)
        {
            // the kernal calling itself knows what it's doing, or it's passing on a call that's already been checked
            if ((emulator.StackInfo[emulator.Cpu.StackSlot(1)] & 0xffff) is >= KernalStart or < KernalRamEnd)
                return null;

            var wrong = differences.Select(i => $"{i.Setting.Name} as {i.Value.Text}, and it's {i.Other.Text} ('{i.Value.Code}' sets it)").ToList();

            if (CodeSettings.NeedsKernal(flags) && emulator.Cpu is Cpu65816 cpu65816)
            {
                if (cpu65816.D != 0)
                    wrong.Add($"the direct page at $0000, and it's at ${cpu65816.D:X4}");
                if (cpu65816.StackPointer >> 8 != 1)
                    wrong.Add($"the stack between $0100 and $01FF, and it's at ${cpu65816.StackPointer:X4}");
            }

            return wrong.Count == 0 ? null : $"The kernal routine at ${pc:X4} needs {string.Join(". It needs ", wrong)}.";
        }

        if (differences.Count == 0)
            return null;

        // something else could have been copied over it since it was loaded
        if (sourceMapManager.GetSourceMap(AddressFunctions.GetDebuggerAddress(pc, emulator)) is not IOutputData { Data.Length: > 0 } line || line.Data[0] != emulator.Memory[pc])
        {
            emulator.Breakpoints[pc] &= ~CodeSettings.NeedsMask;
            return null;
        }

        return string.Join(" ", differences.Select(i => $"This is compiled for {i.Setting.Name} as {i.Value.Text}, but it's {i.Other.Text}. '{i.Value.Code}' sets it."));
    }
}

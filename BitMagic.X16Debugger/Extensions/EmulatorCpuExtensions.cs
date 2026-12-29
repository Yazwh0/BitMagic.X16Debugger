using BitMagic.Common;
using BitMagic.Cpu;
using BitMagic.X16Emulator;

namespace BitMagic.X16Debugger.Extensions;

internal static class EmulatorCpuExtensions
{
    /// <summary>
    /// The description of the emulator's CPU: what each opcode is, how it's written and what it does to the flow.
    /// </summary>
    public static ICpu GetCpuDefinition(this Emulator emulator) => CpuFactory.GetCpu(emulator.Cpu.Name);

    /// <summary>
    /// What the instruction at an address does to the flow of the program, as memory is now.
    /// </summary>
    public static InstructionFlow GetFlowAt(this Emulator emulator, int address)
    {
        Span<byte> data = stackalloc byte[4]; // enough for any opcode
        for (var i = 0; i < data.Length; i++)
            data[i] = emulator.Memory[(address + i) & 0xffff];

        return emulator.GetFlow(data);
    }

    /// <summary>
    /// What the instruction that starts with these bytes does to the flow of the program, on the emulator's CPU.
    /// </summary>
    public static InstructionFlow GetFlow(this Emulator emulator, params ReadOnlySpan<byte> data) =>
        emulator.GetCpuDefinition().GetInstruction(data)?.Flow ?? InstructionFlow.Next;
}

using BitMagic.Common;
using BitMagic.Compiler;

namespace BitMagic.X16Debugger.Extensions;

internal static class CompileStateCpuExtensions
{
    /// <summary>
    /// Why some compiled code won't run on a CPU, or null if it will. Code for another CPU is fine if it only uses what they
    /// both have, eg a loader that finds out which CPU it's on.
    /// </summary>
    public static string? WhyNotOn(this CompileState state, ICpu cpu)
    {
        if (state.Cpu == null || state.Cpu.Name == cpu.Name)
            return null;

        var missing = Lines(state.Segments.Values.SelectMany(i => i.DefaultProcedure.Values)).FirstOrDefault(i => !Has(cpu, i));

        return missing == null ? null :
            $"it's for the {state.Cpu.Name}, and the machine has a {cpu.Name}, which doesn't have '{$"{missing.OpCode.Code.ToLower()} {missing.Params}".Trim()}'";
    }

    // the same bytes have to be the same instruction
    private static bool Has(ICpu cpu, Line line) =>
        cpu.GetInstruction(line.Data) is { Documented: true } instruction &&
        instruction.Code == line.Instruction.Code &&
        instruction.Mode.Format == line.AccessMode.Format &&
        instruction.Length == line.Data.Length;

    private static IEnumerable<Line> Lines(IEnumerable<Procedure> procedures) =>
        procedures.SelectMany(i => i.Data.OfType<Line>().Concat(Lines(i.Procedures)));
}

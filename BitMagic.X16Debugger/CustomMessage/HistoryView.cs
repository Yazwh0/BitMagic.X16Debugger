using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.Decompiler;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Debugger.Extensions;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace BitMagic.X16Debugger.CustomMessage;

public class HistoryRequest : DebugRequestWithResponse<HistoryRequestArguments, HistoryRequestResponse>
{
    public HistoryRequest() : base("getHistory")
    {
    }
}

internal static class HistoryRequestHandler
{
    private const int _pageSize = 1024;

    public static HistoryRequestResponse HandleRequest(HistoryRequestArguments? arguments, Emulator emulator, SourceMapManager sourceMapManager, DebugableFileManager debugableFileManager)
    {
        if (arguments == null)
            return GetHistory(arguments ?? new HistoryRequestArguments(), emulator, sourceMapManager, debugableFileManager, false);

        return arguments.Message switch
        {
            "reset" => Reset(emulator),
            "history" => GetHistory(arguments, emulator, sourceMapManager, debugableFileManager, false),
            "getall" => GetHistory(arguments, emulator, sourceMapManager, debugableFileManager, true),
            _ => new HistoryRequestResponse()
        };
    }

    private static HistoryRequestResponse Reset(Emulator emulator)
    {
        emulator.ResetHistory();

        return new HistoryRequestResponse();
    }

    private static HistoryRequestResponse GetHistory(HistoryRequestArguments arguments, Emulator emulator, SourceMapManager sourceMapManager, DebugableFileManager debugableFileManager, bool getAll)
    {
        var toReturn = new HistoryRequestResponse();

        var cpu = emulator.GetCpuDefinition();
        var history = emulator.History;

        toReturn.RegisterNames = emulator.Cpu.HistoryRegisters(default).Select(i => i.Name).ToList();
        var idx = getAll ? (int)(emulator.HistoryPosition - 1) : (int)(emulator.HistoryPosition - 1) - (arguments.Index * _pageSize);
        idx = idx & (emulator.Options.HistorySize - 1);

        for (var i = 0; i < (getAll ? emulator.Options.HistorySize - 1 : _pageSize); i++)
        {
            if (history[idx].SP == 0 && history[idx].OpCode == 0 && history[idx].PC == 0)
                continue;

            var opCodeDef = cpu.GetInstruction([history[idx].OpCode, (byte)history[idx].Params, (byte)(history[idx].Params >> 8), history[idx].ParamsHigh]) ?? new CpuInstruction([history[idx].OpCode], "???", AccessMode.Implied);
            var opCode = "";
            var debuggerAddress = AddressFunctions.GetDebuggerAddress(history[idx].PC, history[idx].RamBank, history[idx].RomBank);
            IAsmVariable? variable = null;

            var instruction = sourceMapManager.GetSourceMap(debuggerAddress);
            var sourceFile = sourceMapManager.GetSourceFile(debuggerAddress);

            var sourceFilename = "";
            var lineNumber = -1;

            if (instruction != null && sourceFile != null && instruction.CanStep)
            {
                var wrapper = debugableFileManager.GetWrapper(sourceFile);

                if (wrapper != null)
                {
                    var binaryFile = wrapper.Source as IBinaryFile;

                    var (source, ln) = wrapper.FindUltimateSource(history[idx].PC - binaryFile.BaseAddress, debugableFileManager);

                    if (source != null)
                    {
                        sourceFilename = source.Path;
                        lineNumber = ln + 1;
                    }
                }
            }

            var proc = variable != null ? variable.Name : sourceMapManager.GetSymbol(debuggerAddress);

            var raw = opCodeDef.Mode.Text(history[idx].Parameters, history[idx].PC, opCodeDef.OpCode.Count, CpuSettings.FromFlags(cpu.Settings, history[idx].Flags));
            var registers = emulator.Cpu.HistoryRegisters(history[idx]);
            int Register(string name) => (int)registers.First(i => i.Name == name).Value;

            if (!opCodeDef.Mode.HasAddress || opCodeDef.Mode.Parameters.Count != 1)
            {
                opCode = $"{opCodeDef.Code.ToLower()} {raw}";
            }
            else
            {
                debuggerAddress = AddressFunctions.GetDebuggerAddress(history[idx].Params, history[idx].RamBank, history[idx].RomBank);

                var actValue = opCodeDef.Mode.Values(debuggerAddress, history[idx].PC, opCodeDef.OpCode.Count)[0];

                string valueName = "";
                if (instruction != null && instruction.Scope.Variables.TryGetValue(debuggerAddress, instruction.Source, out variable))
                    valueName = variable?.Name ?? sourceMapManager.GetSymbol(actValue);
                else
                    valueName = sourceMapManager.GetSymbol(actValue);

                if (string.IsNullOrEmpty(valueName))
                    opCode = $"{opCodeDef.Code.ToLower()} {raw}";
                else
                    opCode = $"{opCodeDef.Code.ToLower()} {opCodeDef.Mode.Text(valueName)}";
            }

            toReturn.HistoryItems.Add(new HistoryItem(
                proc,
                opCode,
                raw,
                history[idx].RamBank,
                history[idx].RomBank,
                history[idx].PC,
                Register("A"),
                Register("X"),
                Register("Y"),
                Register("SP"),
                emulator.Cpu.FlagsText(history[idx].Flags),
                sourceFilename,
                lineNumber,
                history[idx].Clock,
                registers.Select(i => i.ToString()).ToList()));

            if (idx <= 0)
                idx = emulator.Options.HistorySize;

            idx--;
        }

        toReturn.More = !(history[idx].SP == 0 && history[idx].OpCode == 0 && history[idx].PC == 0);
        toReturn.Index = arguments.Index;

        return toReturn;
    }
}

public class HistoryRequestArguments : DebugRequestArguments
{
    public string Message { get; set; } = "";
    public int Index { get; set; }
}

public class HistoryRequestResponse : ResponseBody
{
    public List<HistoryItem> HistoryItems { get; set; } = new();

    /// <summary>What each of an item's Registers is.</summary>
    public List<string> RegisterNames { get; set; } = new();
    public bool More { get; set; }
    public int Index { get; set; }
}

/// <summary>
/// An instruction that ran. Registers is all of the CPU's, in hex at the size it was using. A, X, Y and Sp are for anything
/// from before that, which expects a 65C02.
/// </summary>
public record class HistoryItem(string Proc, string OpCode, string RawParameter, int RamBank, int RomBank, int Pc, int A, int X, int Y, int Sp, string Flags, string SourceFile, int LineNumber, ulong Clock,
    List<string> Registers);

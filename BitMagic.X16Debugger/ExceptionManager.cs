using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace BitMagic.X16Debugger;

internal class ExceptionManager
{
    private readonly Emulator _emulator;
    private readonly Dictionary<string, Breakpoint> _breakpoints;
    private readonly Dictionary<string, Breakpoint> _setBreakpoints = new();

    public const string CodeException = "Exception raised within code.";  // for a .exception without a message

    public string LastException { get; set; } = "";
    public string LastExceptionMessage { get; set; } = "";

    public ExceptionManager(Emulator emulator, IdManager idManager)
    {
        _emulator = emulator;
        _emulator.Brk_Causes_Stop = false;
        _breakpoints = new Dictionary<string, Breakpoint>()
        {
            { "BRK", new Breakpoint() { Id = idManager.GetId(), Verified = true } },
            { "EXP", new Breakpoint() { Id = idManager.GetId(), Verified = true } },
            { "FIO", new Breakpoint() { Id = idManager.GetId(), Verified = true } },
            { "SPI", new Breakpoint() { Id = idManager.GetId(), Verified = true } },
            { "CPU", new Breakpoint() { Id = idManager.GetId(), Verified = true } }
        };
    }

    public static List<ExceptionBreakpointsFilter> GetExceptionList() => new()
    {
        new ExceptionBreakpointsFilter()
        {
            Filter = "BRK",
            Label = "BRK Hit",
            Description = "Raise exception when a BRK is hit.",
            Default = false,
            SupportsCondition = false,
            ConditionDescription = ""
        },
        new ExceptionBreakpointsFilter()
        {
            Filter = "EXP",
            Label = "Code Exception",
            Description = "Exception raised within code.",
            Default = true,
            SupportsCondition = false,
            ConditionDescription = ""
        },
        new ExceptionBreakpointsFilter()
        {
            Filter = "FIO",
            Label = "File IO Exception",
            Description = "A kernal file IO call (OPEN, CLOSE, CHKIN, CHKOUT, LOAD, SAVE) returned an error code.",
            Default = true,
            SupportsCondition = false,
            ConditionDescription = ""
        },
        new ExceptionBreakpointsFilter()
        {
            Filter = "SPI",
            Label = "SD Card Misuse",
            Description = "A command was sent to the SD card while it was reading a block. The card rejects anything but CMD12 and drops the read.",
            Default = true,
            SupportsCondition = false,
            ConditionDescription = ""
        },
        new ExceptionBreakpointsFilter()
        {
            Filter = "CPU",
            Label = "CPU Settings",
            Description = "Code is about to run with the CPU set differently from how it needs it, eg a 65816's register sizes.",
            Default = true,
            SupportsCondition = false,
            ConditionDescription = ""
        }
    };

    public bool IsSet(string filter) => _setBreakpoints.ContainsKey(filter);

    public SetExceptionBreakpointsResponse SetExceptionBreakpointsRequest(SetExceptionBreakpointsArguments arguments)
    {
        var toReturn = new SetExceptionBreakpointsResponse();

        _setBreakpoints.Clear();

        foreach (var i in arguments.Filters)
        {
            switch (i)
            {
                case "BRK":
                case "EXP":
                case "FIO":
                case "SPI":
                case "CPU":
                    _setBreakpoints.Add(i, _breakpoints[i]);
                    break;
                default:
                    toReturn.Breakpoints.Add(new Breakpoint()
                    {
                        Message = $"Unknown exception {i}",
                        Verified = false
                    });
                    break;
            }
        }

        _emulator.Brk_Causes_Stop = _setBreakpoints.ContainsKey("BRK");
        _emulator.SpiMisuseStops = _setBreakpoints.ContainsKey("SPI");
        _emulator.StopWhenNotAsNeeded = _setBreakpoints.ContainsKey("CPU");

        return toReturn;
    }

    public ExceptionInfoResponse ExceptionInfoRequest(ExceptionInfoArguments _) =>
        LastException switch
        {
            "BRK" => new ExceptionInfoResponse() { Description = "BRK has been hit.", ExceptionId = "BRK" },
            "EXP" => new ExceptionInfoResponse() { Description = LastExceptionMessage, ExceptionId = "EXP" },
            "FIO" => new ExceptionInfoResponse() { Description = string.IsNullOrWhiteSpace(LastExceptionMessage) ? "File IO Exception." : LastExceptionMessage, ExceptionId = "FIO" },
            "CPU" => new ExceptionInfoResponse() { Description = LastExceptionMessage, ExceptionId = "CPU" },
            "SPI" => new ExceptionInfoResponse() { Description = LastExceptionMessage, ExceptionId = "SPI" },
            "MODE" => new ExceptionInfoResponse() { Description = LastExceptionMessage, ExceptionId = "MODE", BreakMode = ExceptionBreakMode.Always },
            _ => new ExceptionInfoResponse() { Description = "Unknown exception", ExceptionId = "UNK" }
        };

}

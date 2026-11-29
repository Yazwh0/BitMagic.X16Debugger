using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace BitMagic.X16Debugger.CustomMessage;

internal class NmiButtonRequest : DebugRequestWithResponse<NmiButtonRequestArguments, NmiButtonRequestResponse>
{
    public NmiButtonRequest() : base("nmiButton")
    {
    }
}

// Presses the NMI button, the same as the window's icon menu. As on the board it goes through the SMC, which holds the
// NMI line for 300ms, so a second press inside that is ignored. If the emulator is stopped the NMI is taken once it runs.
internal static class NmiButtonRequestHandler
{
    public static NmiButtonRequestResponse HandleRequest(Emulator emulator)
    {
        emulator.PressNmiButton();
        return new NmiButtonRequestResponse { Success = true };
    }
}

public class NmiButtonRequestArguments : DebugRequestArguments
{
}

public class NmiButtonRequestResponse : ResponseBody
{
    public bool Success { get; set; }
    public string? Error { get; set; }
}

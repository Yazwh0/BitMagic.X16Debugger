using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace BitMagic.X16Debugger.CustomMessage;

internal class VeraJp1Request : DebugRequestWithResponse<VeraJp1RequestArguments, VeraJp1RequestResponse>
{
    public VeraJp1Request() : base("veraJp1")
    {
    }
}

// VERA's JP1 jumper: closed sends VERA's SPI chip select to its flash rather than the SD card, as when updating VERA from
// the X16. Leave Closed out to just ask how it is.
internal static class VeraJp1RequestHandler
{
    public static VeraJp1RequestResponse HandleRequest(VeraJp1RequestArguments? arguments, Emulator emulator)
    {
        if (arguments?.Closed != null)
            emulator.VeraFlashJp1 = arguments.Closed.Value;

        return new VeraJp1RequestResponse { Success = true, Closed = emulator.VeraFlashJp1, FlashWritten = emulator.VeraFlashWritten };
    }
}

public class VeraJp1RequestArguments : DebugRequestArguments
{
    public bool? Closed { get; set; }
}

public class VeraJp1RequestResponse : ResponseBody
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public bool Closed { get; set; }
    public bool FlashWritten { get; set; }
}

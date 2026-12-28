using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using BitMagic.Common;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using System.Drawing;

namespace BitMagic.X16Debugger.CustomMessage;

public class CpuProfilerRequest : DebugRequestWithResponse<CpuProfilerArguements, CpuProfilerResponse>
{
    public CpuProfilerRequest() : base("getCpuProfile")
    {
    }
}

internal static class CpuProfilerRequestHandler
{
    private static readonly RgbaImage _image = new(800, 525);
    private static readonly List<CpuProfilerLineItem> _cpuProfilerLineItems = new ()
    {
        new ("true", LineType.BuiltIn, "Default", "", "", "")
    };
    private static readonly List<ProfilerPen> _pens = new();

    public static CpuProfilerResponse HandleRequest(CpuProfilerArguements? arguments, Emulator emulator, SourceMapManager sourceMapManager, DebugableFileManager debugableFileManager)
    {
        if (arguments == null) throw new ArgumentNullException(nameof(arguments));

        if (arguments.Items != null && arguments.Items.Count != 0)
            UpdateCpuProfilerRules(arguments.Items);

        return GetCpuHistory(emulator);
    }

    private static void UpdateCpuProfilerRules(List<CpuProfilerLineItem> items)
    {
        _cpuProfilerLineItems.Clear();
        _cpuProfilerLineItems.AddRange(items);
        GeneratePens();
    }

    private static void GeneratePens()
    {
        _pens.Clear();
        foreach (var i in _cpuProfilerLineItems)
        {
            if (string.IsNullOrWhiteSpace(i.Predicate))
                i.Predicate = "true";

            switch (i.LineType)
            {
                case LineType.BuiltIn:
                    switch (i.Definition)
                    {
                        case "PC":
                            _pens.Add(BuildColorFunc(i.Predicate, "new PixelRgba((byte)(PC & 0xff), (byte)((PC & 0xff00) >> 8), (byte)((PC > 0xc000 ? RomBank : (PC > 0xa000 ? RamBank : 0))))"));
                            break;
                        case "Op Code":
                            _pens.Add(BuildColorFunc(i.Predicate, "new PixelRgba((byte)((OpCode & 0x07) << 5), (byte)((OpCode & 0x38) << 2), (byte)(OpCode & 0xc0))"));
                            break;
                        default:
                            _pens.Add(BuildColorFunc(i.Predicate, "new PixelRgba(0, 0, 0)"));
                            break;
                    }
                    break;
                case LineType.Colour:
                    {
                        // Try to parse the CSS colour string (including "#..." and named colours).
                        // Use System.Drawing.ColorTranslator.FromHtml which supports #hex and named colours.
                        // On failure, fall back to black.
                        try
                        {
                            if (string.IsNullOrWhiteSpace(i.Definition))
                                throw new ArgumentException("empty definition");

                            var col = ColorTranslator.FromHtml(i.Definition.Trim());
                            // store numeric components back into the item (they are strings in the model)
                            i.R = col.R.ToString();
                            i.G = col.G.ToString();
                            i.B = col.B.ToString();

                            _pens.Add(BuildColorFunc(i.Predicate, $"new PixelRgba((byte){col.R}, (byte){col.G}, (byte){col.B})"));
                        }
                        catch
                        {
                            // invalid colour - treat as black
                            i.R = "0";
                            i.G = "0";
                            i.B = "0";
                            _pens.Add(BuildColorFunc(i.Predicate, "new PixelRgba(0, 0, 0)"));
                        }
                    }
                    break;
                case LineType.Rgb:
                    if (string.IsNullOrWhiteSpace(i.R))
                        i.R = "0";
                    if (string.IsNullOrWhiteSpace(i.G))
                        i.G = "0";
                    if (string.IsNullOrWhiteSpace(i.B))
                        i.B = "0";
                    _pens.Add(BuildColorFunc(i.Predicate, $"new PixelRgba((byte)({i.R}), (byte)({i.G}), (byte)({i.B}))"));
                    break;
                default:
                    _pens.Add(BuildColorFunc("false", "new PixelRgba(0, 0, 0)"));
                    break;
            }
        }
    }

    public static CpuProfilerResponse GetCpuHistory(Emulator emulator)
    {
        var toReturn = new CpuProfilerResponse();

        var history = emulator.History;

        // the history is a ring buffer whose size is a power of two, so indexes wrap with this
        var mask = history.Length - 1;

        // search backwards looking for a cpu_y switch to 525 -> 0. Capture the index. The latest entry is just before the
        // write position, which wraps to the end of the buffer when the position is 0.
        var idx = (int)((emulator.HistoryPosition - 1) & (ulong)mask);

        var screenEndIdx = -1;
        var screenStartIdx = -1;
        var frameNumber = emulator.State.Frame_Count;
        //Console.WriteLine($"IDX              : {idx}");

        bool searching = true;
        //for (var i = 0; i < idx; i++)
        //{
        //    if (history[i].CpuY == 0 && searching)
        //    {
        //        Console.WriteLine($"Y : {i}");
        //        searching = false;
        //    }
        //    else if (history[i].CpuY != 0 && !searching)
        //        searching = true;
        //}

        var h = history[idx];
        var lastY = h.CpuY;
        for (var searched = 0; ; searched++)
        {
            // the history doesn't hold a whole frame yet, eg just after starting, so there's nothing to draw
            if (searched > mask)
            {
                _image.Pixels.AsSpan().Clear();
                toReturn.Display = Convert.ToBase64String(ImageFile.ToPng(_image));
                return toReturn;
            }

            h = history[idx];
            if (h.CpuY > lastY)
            {
                //   Console.WriteLine($"First Y          : {idx}");
                //while (h.CpuY == 0)
                //{
                //    if (idx <= 0)
                //        idx = emulator.Options.HistorySize;
                //    idx--;
                //}
                //  Console.WriteLine($"After roll back Y : {idx}");

                if (screenEndIdx == -1)
                {
                    screenEndIdx = (idx + 1) & mask;
                }
                else
                {
                    screenStartIdx = (idx + 1) & mask;
                    break;
                }
            }

            lastY = h.CpuY;

            idx = (idx - 1) & mask;
        }

        var frameClock = history[screenStartIdx].Clock;
        h = history[screenStartIdx];
        // get the frame start time
        //var startClock = (ulong)(frameNumber * 8_000_000ul / (2500.0 / 42.0));

        var startClock = (frameClock / 134400) * 134400;

        var startOffset = frameClock - startClock;

        //var penFunc = BuildColorFunc("OpCode == 0xea", "new PixelRgba(255, 255, (byte)((PC & 0xff) * 4))");

        idx = screenStartIdx;
        //ulong clk = 0;
        //ulong lastClock = history[idx - 1].Clock;
        {
            var i = _image;
            i.Pixels.AsSpan().Clear();

            var span = i.GetRow(0);
            var thisRow = 0;
            var x = 0;
            var currentClkPos = 0ul;
            var lastIdxStart = 0;
            var offset = 0ul;
            PixelRgba colour = new PixelRgba(0, 0, 0);

            while (true)
            {
                //
                // h.Clock is the time at the instruction,
                // Instruction time at idx is:
                // history[idx+1].Clock - h.Clock
                //
                h = history[idx];
                if (h.CpuY != thisRow)
                {
                    //var debug = lastIdxStart > idx ? [] : history[lastIdxStart..idx];
                    thisRow = h.CpuY;
                    span = i.GetRow(thisRow);
                    currentClkPos = 0;
                    lastIdxStart = idx;
                    x = 0;
                }

                colour = GetPenColour(h);
                var registers = emulator.Cpu.HistoryRegisters(h);
                foreach (var pen in _pens)
                {
                    var c = pen(h.PC, h.OpCode, h.RomBank, h.RamBank, Register(registers, "A"), Register(registers, "X"), Register(registers, "Y"), h.Params, h.Flags,
                        Register(registers, "SP"), h.CpuY, h.Clock, Register(registers, "D"), Register(registers, "E"));
                    if (c != null)
                    {
                        colour = c.Value;
                        break;
                    }
                }

                var nextIdx = (idx + 1) & mask;

                var thisClk = (history[nextIdx].Clock - h.Clock);

                // long instructions (eg WAI, which only has one history entry) run on into the following rows
                for (var xdraw = Math.Floor(currentClkPos * 3.125); xdraw < Math.Floor((currentClkPos + thisClk) * 3.125); xdraw++)
                {
                    var drawRow = thisRow + x / 800;
                    if (drawRow >= i.Height)
                        break;

                    if (x % 800 == 0)
                        span = i.GetRow(drawRow);

                    span[x % 800] = colour;
                    x++;
                }

                currentClkPos += thisClk;

                //clk += h.Clock - lastClock;

                if (idx == screenEndIdx)
                    break;

                //lastClock = h.Clock;
                idx = nextIdx;

            }

            // visible screen marker, drawn separately as rows covered by a WAI have no history entries of their own
            for (var j = 1; j < 480; j += 2)
            {
                i[640, j] = new PixelRgba(200, 200, 200);
            }
        }

        toReturn.Display = Convert.ToBase64String(ImageFile.ToPng(_image));

        return toReturn;
    }

    // 0 if the CPU doesn't have it
    private static int Register(IReadOnlyList<CpuRegisterValue> registers, string name)
    {
        foreach (var register in registers)
            if (register.Name == name)
                return (int)register.Value;

        return 0;
    }

    public static PixelRgba GetPenColour(EmulatorHistory item)
    {
        return new PixelRgba((byte)(item.PC & 0xff), (byte)((item.PC & 0xff00) >> 8), item.RamBank);
    }

    public static ProfilerPen BuildColorFunc(string predicate, string expression)
    {
        string code =
            "new BitMagic.X16Debugger.CustomMessage.ProfilerPen" +
            $"((PC, OpCode, RomBank, RamBank, A, X, Y, Params, Flags, SP, CpuY, Clock, D, E) => ({predicate}) ? {expression} : null)";

        var scriptOptions = ScriptOptions.Default
            .AddReferences(typeof(PixelRgba).Assembly, typeof(ProfilerPen).Assembly)
            .AddImports(
                "BitMagic.Common",
                "System"
            );
        // Compile the lambda
        try
        {
            var func = CSharpScript
                .EvaluateAsync<ProfilerPen>(code, scriptOptions)
                .GetAwaiter().GetResult();

            return func;
        }
        catch (CompilationErrorException e)
        {
            Console.WriteLine($"Error compiling predicate: {predicate} with expression: {expression}");
            Console.WriteLine(string.Join(Environment.NewLine, e.Diagnostics));
            return (PC, OpCode, RomBank, RamBank, A, X, Y, Params, Flags, SP, CpuY, Clock, D, E) => new PixelRgba(255, 0, 0);
        }
    }
}

/// <summary>
/// The colour for an instruction, or null if it isn't for it. What a rule's expressions can use. The registers are what the
/// CPU was using of them, so up to 16 bits on a 65816, and D and E are 0 on a CPU without them.
/// </summary>
public delegate PixelRgba? ProfilerPen(ushort PC, byte OpCode, byte RomBank, byte RamBank, int A, int X, int Y, ushort Params, byte Flags, int SP, ushort CpuY, ulong Clock, int D, int E);

public class CpuProfilerArguements : DebugRequestArguments
{
    public string Message { get; set; } = "";
    public List<CpuProfilerLineItem>? Items { get; set; } = null;
}

public class CpuProfilerResponse : ResponseBody
{
    public string Display { get; set; } = "";
}

public enum LineType
{
    BuiltIn,
    Colour,
    Rgb
}

public class CpuProfilerLineItem
{
    [Newtonsoft.Json.JsonProperty("predicate")]
    public string Predicate { get; set; } = "";

    [Newtonsoft.Json.JsonProperty("lineType")]
    public LineType LineType { get; set; }

    [Newtonsoft.Json.JsonProperty("definition")]
    public string Definition { get; set; } = "";

    [Newtonsoft.Json.JsonProperty("R")]
    public string R { get; set; } = "";

    [Newtonsoft.Json.JsonProperty("G")]
    public string G { get; set; } = "";

    [Newtonsoft.Json.JsonProperty("B")]
    public string B { get; set; } = "";

    public CpuProfilerLineItem()
    {
    }

    public CpuProfilerLineItem(string predicate, LineType lineType, string definition, string r, string g, string b)
    {
        Predicate = predicate;
        LineType = lineType;
        Definition = definition;
        R = r;
        G = g;
        B = b;
    }
}
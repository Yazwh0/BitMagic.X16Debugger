using BitMagic.Compiler.Exceptions;
using BitMagic.Machines;
using BitMagic.Common;
using BitMagic.Compiler;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.ComponentModel;

namespace BitMagic.X16Debugger;

public class X16DebugProject
{
    /// <summary>
    /// Start the application in stepping mode.
    /// </summary>
    [Category("Startup")]
    [JsonProperty("startStepping")]
    [Description("Start the application in stepping mode.")]
    public bool StartStepping { get; set; } = false;

    /// <summary>
    /// Main source file.
    /// </summary>
    [Category("Program")]
    [EditorHint(EditorKind.File, Filter = ["bmasm"])]
    [JsonProperty("source")]
    [Description("Main source file.")]
    public string Source { get; set; } = "";

    /// <summary>
    /// Directly run the compiled code, or if false compile the source and add it as a file to the SDCard.
    /// </summary>
    [Description("Directly run the compiled code, or if false compile the source and add it as a file to the SDCard.")]
    [Category("Program")]
    [JsonProperty("directRun")]
    public bool DirectRun { get; set; } = false;


    /// <summary>
    /// Run the main application by creating a AUTOBOOT.X16 file. This will not overwrite if the file already exists.
    /// </summary>
    [Category("Program")]
    [JsonProperty("autobootRun")]
    [Description("Run the main application by creating a AUTOBOOT.X16 file. This will not overwrite if the file already exists.")]
    public bool AutobootRun { get; set; } = true;

    /// <summary>
    /// Run the named file by creating a AUTOBOOT.X16 file. This will not overwrite if the file already exists. Will override AutobootRun.
    /// </summary>
    [Category("Program")]
    [JsonProperty("autobootFile")]
    [Description("Run the named file by creating a AUTOBOOT.X16 file. This will not overwrite if the file already exists. Will override AutobootRun.")]
    public string AutobootFile { get; set; } = "";

    /// <summary>
    /// Location to save the .prg and other files from the source file on the host. (Not on the sdcard.)
    /// </summary>
    [Category("Program")]
    [EditorHint(EditorKind.Folder)]
    [JsonProperty("outputFolder")]
    [Description("Location to save the .prg and other files from the source file on the host. (Not on the sdcard.)")]
    public string OutputFolder { get; set; } = "";

    /// <summary>
    /// Start address. If omitted or -1, will start the ROM normally from the vector at $fffc.
    /// </summary>
    [Category("Startup")]
    [EditorHint(EditorKind.Address)]
    [JsonProperty("startAddress")]
    [Description("Start address. If omitted or -1, will start the ROM normally from the vector at $fffc.")]
    public int StartAddress { get; set; } = -1;

    /// <summary>
    /// ROM file to use.
    /// </summary>
    [Category("ROM and Symbols")]
    [EditorHint(EditorKind.File, Filter = ["bin"])]
    [JsonProperty("romFile")]
    [Description("ROM file to use.")]
    public string RomFile { get; set; } = "";

    /// <summary>
    /// Folder for the official X16 Emulator.
    /// The rom.bin file from this directory will be used if not set by RomFile.
    /// Symbols for the ROM banks will also be loaded from here, using the names from RomBankNames + .sym extension.
    /// </summary>
    [Category("ROM and Symbols")]
    [EditorHint(EditorKind.Folder)]
    [JsonProperty("emulatorDirectory")]
    [Description(@"Folder for the official X16 Emulator.
The rom.bin file from this directory will be used if not set by RomFile.
Symbols for the ROM banks will also be loaded from here, using the names from RomBankNames + .sym extension.")]
    public string EmulatorDirectory { get; set; } = "";

    /// <summary>
    /// List of files that can be imported for symbols.
    /// </summary>
    [Category("ROM and Symbols")]
    [JsonProperty("symbols")]
    [Description("List of files that can be imported for symbols.")]
    public SymbolsFile[] Symbols { get; set; } = Array.Empty<SymbolsFile>();

    /// <summary>
    /// Display names for the Rom banks.
    /// </summary>
    [Category("ROM and Symbols")]
    [JsonProperty("romBankNames")]
    [Description("Display names for the Rom banks.")]
    public string[] RomBankNames { get; set; } = new string[] { "Kernal", "Keymap", "Dos", "Fat32", "Basic", "Monitor", "Charset", "Diag", "Graph", "Demo", "Audio", "Util", "Bannex", "X16Edit1", "X16Edit2", "Basload" };

    /// <summary>
    /// Symbol file for Rom banks, if set it overrides the default.
    /// </summary>
    [Category("ROM and Symbols")]
    [EditorHint(EditorKind.File, Filter = ["sym"])]
    [JsonProperty("romBankSymbols")]
    [Description("Symbol file for Rom banks, if set it overrides the default.")]
    public string[] RomBankSymbols { get; set; } = new string[] { };

    /// <summary>
    /// Display names for the Ram banks.
    /// </summary>
    [Category("ROM and Symbols")]
    [JsonProperty("ramBankNames")]
    [Description("Display names for the Ram banks.")]
    public string[] RamBankNames { get; set; } = Array.Empty<string>();

    /// <summary>
    /// The machine everything in the project is for.
    /// </summary>
    [Category("Program")]
    [SchemaEnum(typeof(BitMagic.Machines.Machine))]
    [JsonProperty("machine")]
    [Description("The machine the project is for. Its names, eg VERA:CTRL, can be used in the code and the debugger.")]
    public string Machine { get; set; } = "CommanderX16";

    /// <summary>
    /// The CPU everything in the project is for. The machine's own if it isn't set.
    /// </summary>
    [Category("Program")]
    [SchemaEnum(typeof(BitMagic.Cpu.CpuFactory))]
    [JsonProperty("cpu")]
    [Description("The CPU the project is for, if it isn't the machine's own. The code is compiled for it, and the emulator has it.")]
    public string? Cpu { get; set; }

    /// <summary>
    /// There's no project file, just a source file to build, so it's the source that says what it's for.
    /// </summary>
    [JsonIgnore]
    public bool SourceOnly { get; init; }

    /// <summary>
    /// What the project is for: the machine, and the CPU that's in it. Everything is told this, so it's the only place that
    /// says. Null if there's just a source file.
    /// </summary>
    public Target? GetTarget() => GetTarget(string.IsNullOrWhiteSpace(Cpu) ? [] : [Cpu]);

    /// <summary>
    /// What one of the project's files is for, as it can be compiled for another CPU, or to run on any of a few.
    /// </summary>
    public Target? GetTarget(BitmagicInputFile file) =>
        file.Cpu?.Where(i => !string.IsNullOrWhiteSpace(i)).ToArray() is { Length: > 0 } cpus ? GetTarget(cpus) : GetTarget();

    private Target? GetTarget(string[] cpus)
    {
        // unless the launch says the CPU, see X16Debug
        if (SourceOnly && cpus.Length == 0)
            return null;

        try
        {
            return Target.GetCommon(Machine, cpus);
        }
        catch (ArgumentException e)
        {
            throw new CompilerGeneralException($"In the project file: {e.Message}");
        }
    }

    /// <summary>
    /// Prefill the keyboard buffer with this data. 16bytes max, rest are discarded.
    /// </summary>
    [Category("Startup")]
    [JsonProperty("keyboardBuffer")]
    [Description("Prefill the keyboard buffer with this data. 16bytes max, rest are discarded.")]
    public byte[] KeyboardBuffer { get; set; } = new byte[] { };

    /// <summary>
    /// Prefill the mouse buffer with this data. 8bytes max, rest are discarded.
    /// </summary>
    [Category("Startup")]
    [JsonProperty("mouseBuffer")]
    [Description("Prefill the mouse buffer with this data. 8bytes max, rest are discarded.")]
    public byte[] MouseBuffer { get; set; } = new byte[] { };

    /// <summary>
    /// RTC NvRam Data.
    /// </summary>
    [Category("Startup")]
    [JsonProperty("nvRam")]
    [Description("RTC NvRam Data.")]
    public RtcNvram NvRam { get; set; } = new RtcNvram();

    /// <summary>
    /// SD Card image to start with.
    /// </summary>
    [Category("SD Card")]
    [EditorHint(EditorKind.File, Filter = ["bin", "img", "vhd", "gz", "zip"])]
    [JsonProperty("sdCard")]
    [Description("SD Card image to start with.")]
    public string SdCard { get; set; } = "";

    /// <summary>
    /// SD Card image to write.
    /// </summary>
    [Category("SD Card")]
    [EditorHint(EditorKind.File, Filter = ["bin", "img", "vhd", "gz", "zip"])]
    [JsonProperty("sdCardOutput")]
    [Description("SD Card image to write. Can have .gz or .zip extensions if compressed.")]
    public string SdCardOutput { get; set; } = "";

    /// <summary>
    /// SD Card image to write once the emulation finishes.
    /// </summary>
    [Category("SD Card")]
    [EditorHint(EditorKind.File, Filter = ["bin", "img", "vhd", "gz", "zip"])]
    [JsonProperty("sdCardFinalOutput")]
    [Description("SD Card image to write once the emulation finishes. Can have .gz or .zip extensions if compressed.")]
    public string SdCardFinalOutput { get; set; } = "";

    /// <summary>
    /// Files to add to the root directory of the SDCard. Wildcards accepted.
    /// </summary>
    [Category("SD Card")]
    [JsonProperty("sdCardFiles")]
    [Description("Files to add to the root directory of the SDCard. Wildcards accepted.")]
    public SdCardFile[] SdCardFiles { get; set; } = Array.Empty<SdCardFile>();

    /// <summary>
    /// Cartridge file to load.
    /// </summary>
    [Category("Hardware")]
    [EditorHint(EditorKind.File, Filter = ["crt", "bin"])]
    [JsonProperty("cartridge")]
    [Description("Cartridge file to load.")]
    public string Cartridge { get; set; } = "";

    /// <summary>
    /// Compilation Options.
    /// </summary>
    [Category("Compile")]
    [JsonProperty("compileOptions")]
    [Description("Compilation Options.")]
    public CompileOptions? CompileOptions { get; set; } = null;

    /// <summary>
    /// Value to fill CPU RAM and VRAM with at startup.
    /// </summary>
    [Category("Startup")]
    [JsonProperty("memoryFillValue")]
    [Description("Value to fill CPU RAM and VRAM with at startup.")]
    public byte MemoryFillValue { get; set; } = 0;

    /// <summary>
    /// Base Path, should try to use this for all other paths.
    /// </summary>
    [Category("Program")]
    [EditorHint(EditorKind.Folder)]
    [JsonProperty("basePath")]
    [Description("Base Path, should try to use this for all other paths.")]
    public string BasePath { get; set; } = "";

    /// <summary>
    /// Files to be debugged.
    /// </summary>
    [Category("Program")]
    [JsonProperty("files")]
    [Description("Files to be debugged.")]
    [JsonConverter(typeof(DebugProjectFileConverter))]
    public IDebugProjectFile[] Files { get; set; } = [];

    /// <summary>
    /// Breakpoints to be set at system startup.
    /// </summary>
    [Category("Startup")]
    [JsonProperty("breakpoints")]
    [Description("Breakpoints to be set at system startup.")]
    public int[] Breakpoints { get; set; } = [];

    /// <summary>
    /// Size of the history buffer for the history view. Must be a power of 2.
    /// </summary>
    [Category("Debugging")]
    [JsonProperty("historySize")]
    [Description("Size of the history buffer for the history view. Must be a power of 2.")]
    public int HistorySize { get; set; } = 0x800000;

    /// <summary>
    /// Multiplier to scale the display window.
    /// </summary>
    [Category("Display and Audio")]
    [JsonProperty("windowScale")]
    [Description("Multiplier to scale the display window.")]
    public float WindowScale { get; set; } = 0x01;

    /// <summary>
    /// Screen position of the display window. If not set, the last position is used.
    /// </summary>
    [Category("Display and Audio")]
    [JsonProperty("windowPosition")]
    [Description("Screen position of the display window. If not set, the last position is used.")]
    public WindowPosition? WindowPosition { get; set; } = null;

    /// <summary>
    /// Don't play audio. Emulation is unaffected.
    /// </summary>
    [Category("Display and Audio")]
    [JsonProperty("muteAudio")]
    [Description("Don't play audio. Emulation is unaffected.")]
    public bool MuteAudio { get; set; } = false;

    /// <summary>
    /// Let the emulator window use Ctrl+Menu key combinations, eg Ctrl+Menu+N to press the NMI button.
    /// </summary>
    [Category("Display and Audio")]
    [JsonProperty("hotKeys")]
    [Description("Let the emulator window use Ctrl+Menu key combinations: Ctrl+Menu+N presses the NMI button. Off by default, so every key goes to the X16.")]
    public bool HotKeys { get; set; } = false;

    /// <summary>
    /// Files to be loaded into ROM
    /// </summary>
    [Category("ROM and Symbols")]
    [JsonProperty("romSource")]
    [Description("Files to be loaded into ROM.")]
    public RomSource[] RomSource { get; set; } = [];

    /// <summary>
    /// Enable the wifi card at $9fe0
    /// </summary>
    [Category("Hardware")]
    [JsonProperty("wifi")]
    [Description("Enable the wifi card at $9fe0")]
    public bool Wifi { get; set; } = false;

    /// <summary>
    /// What the RTC starts at: "host" (the host's local date and time), "stopped" (stopped at 2000-01-01, as the chip
    /// is at power on) or a date and time, eg "2026-01-01T12:00:00". Changing it from the X16 never changes the host.
    /// </summary>
    [Category("Startup")]
    [SchemaExamples("host", "stopped")]
    [JsonProperty("rtc")]
    [Description("What the RTC starts at: \"host\" (the host's local date and time, the default), \"stopped\" (stopped at 2000-01-01, as the chip is at power on) or a date and time, eg \"2026-01-01T12:00:00\". Setting the time from the X16 never changes the host's.")]
    public string Rtc { get; set; } = "host";

    /// <summary>
    /// Make VERA behave like the official emulator where it differs from the hardware (the VERA Verilog): VERA FX, and the palette offset in 1bpp bitmaps.
    /// </summary>
    [Category("Hardware")]
    [JsonProperty("fxFixed")]
    [Description("Make VERA behave like the official emulator where it differs from the hardware: 1bpp bitmaps use the palette offset, steep 4bpp lines with the line helper draw properly, accumulating with the multiplier off adds the product, and polygon DATA0 reads with one-byte cycling always move the cache on a byte. Leave this off to see what a real X16 does.")]
    public bool FxFixed { get; set; } = false;

    /// <summary>
    /// VERA's SPI flash at the start, from a file. Only read.
    /// </summary>
    [Category("VERA Flash")]
    [EditorHint(EditorKind.File, Filter = ["bin"])]
    [JsonProperty("veraFlash")]
    [Description("VERA's SPI flash (2MB, which holds its bitstreams) at the start, from a file. The file is only read; use veraFlashOutput to keep what the X16 writes. Without it the flash starts erased.")]
    public string VeraFlash { get; set; } = "";

    /// <summary>
    /// Where to save VERA's SPI flash when the session ends.
    /// </summary>
    [Category("VERA Flash")]
    [EditorHint(EditorKind.File, Filter = ["bin"])]
    [JsonProperty("veraFlashOutput")]
    [Description("Where to save VERA's SPI flash, all 2MB, when the session ends.")]
    public string VeraFlashOutput { get; set; } = "";

    /// <summary>
    /// Start with VERA's JP1 closed.
    /// </summary>
    [Category("VERA Flash")]
    [JsonProperty("veraJp1")]
    [Description("Start with VERA's JP1 jumper closed, which sends VERA's SPI chip select to its flash rather than the SD card, as when updating VERA from the X16. It can be changed while running.")]
    public bool VeraJp1 { get; set; } = false;

    [Category("Recording")]
    [JsonProperty("record")]
    [Description("Video recording to MP4, which needs ffmpeg. Records the whole session with wholeSession, otherwise these are the settings for .capturevideo and the Start Recording command.")]
    public RecordSettings? Record { get; set; }

    [Category("Debugging")]
    [JsonProperty("debugMode")]
    [Description("Debug something other than the 6502 code, eg BASIC: the assembly holding the debug mode, and its settings.")]
    public Modes.DebugModeSettings? DebugMode { get; set; }

    public static X16DebugProject Load(string filename, string workspaceFolder)
    {
        var debugProject = JsonConvert.DeserializeObject<X16DebugProject>(File.ReadAllText(filename));
        if (debugProject == null)
            throw new X16DebugProjectDeserialisationException(filename);

        if (string.IsNullOrWhiteSpace(debugProject.BasePath))
            debugProject.BasePath = workspaceFolder;
        else if (!Path.IsPathRooted(debugProject.BasePath) && !string.IsNullOrWhiteSpace(workspaceFolder))
            // Relative to the workspace folder, not X16D's own working directory (its install
            // folder, or dotnet's), which would make a relative basePath meaningless.
            debugProject.BasePath = Path.GetFullPath(debugProject.BasePath, workspaceFolder);

        return debugProject;
    }
}

public class X16DebugProjectDeserialisationException(string filename) : Exception($"Could not deserialise {filename} into a X16DebugProject.");

public class SdCardFile
{
    [JsonProperty("source")]
    [Description("File on the host to copy to the SD card. Wildcards accepted.")]
    [EditorHint(EditorKind.File)]
    public string Source { get; set; } = "";

    [JsonProperty("dest")]
    [Description("Folder on the SD card to copy to. The root if left out.")]
    public string Dest { get; set; } = "";

    [JsonProperty("allowOverwrite")]
    [Description("Replace the file if it's already on the SD card.")]
    public bool AllowOverwrite { get; set; } = true;
}

public class DebugProjectFileConverter : JsonConverter
{
    // NewtonSoft will not take an instance of the converter. No idea why
    internal static IEmulatorLogger? _logger = null;

    public static void SetLogger(IEmulatorLogger logger)
    { 
        _logger = logger;
    }

    public override bool CanConvert(Type objectType) => typeof(IDebugProjectFile).IsAssignableFrom(objectType);

    public override object? ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer)
    {
        var array = JToken.Load(reader);
        var toReturn = new List<IDebugProjectFile>();

        foreach (var i in array.Children())
        {
            JObject obj = JObject.Load(i.CreateReader());

            var fileType = obj["type"]?.ToString().ToLower();

            IDebugProjectFile? item = fileType switch
            {
                "cc65" => new Cc65InputFile(),
                "bitmagic" => new BitmagicInputFile(),
                _ => null
            };

            if (item == null)
            {
                _logger?.LogError($"Unknown project filetype '{fileType}'");
                continue;
            }

            serializer.Populate(obj.CreateReader(), item);
            toReturn.Add(item);

        }

        return toReturn.ToArray();
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer)
    {
        serializer.Serialize(writer, value); // not used.
    }
}

public interface IDebugProjectFile
{
    [JsonProperty("type")]
    public string Type { get; }
}

public class Cc65InputFile : IDebugProjectFile
{
    [JsonProperty("type")]
    public string Type { get; set; } = "";

    [JsonProperty("outputs")]
    [Description("Output files written by ld65 to debug. Filenames can use wildcards, eg 'DAT/*'.")]
    public Cc65InputFileOutput[] Outputs { get; set; } = [];

    [JsonProperty("debugFile")]
    [EditorHint(EditorKind.File, Filter = ["dbg"])]
    [Description("Debug info file written by ld65 using '--dbgfile' (cl65: '-Wl --dbgfile,<file>'). Sources must be assembled with '-g' to include line information.")]
    public string DebugFile { get; set; } = "";

    [JsonProperty("objectFiles")]
    [EditorHint(EditorKind.File, Filter = ["o"])]
    [Description("Optional. Object files (.o) to check against the output files, to catch out of date builds. Wildcards are supported.")]
    public string[] ObjectFiles { get; set; } = [];

    [JsonProperty("sourcePath")]
    [EditorHint(EditorKind.Folder)]
    [Description("Additional folder to search for source files, relative to the base path.")]
    public string SourcePath { get; set; } = "";

    [JsonProperty("includes")]
    [EditorHint(EditorKind.File)]
    [Description("Additional source files (eg .mac, .inc) to use when a source file in the debug file cannot be found. Matched by filename.")]
    public string[] Includes { get; set; } = [];

    [JsonProperty("filemap")]
    [Description("Replace the start of source file paths in the debug file, eg to map a build machine path to a local one.")]
    public Cc65InputFileMap[] Filemap { get; set; } = [];

    [JsonProperty("basepath")]
    [EditorHint(EditorKind.Folder)]
    [Description("Folder that ld65 and ca65 were run from, relative to the project.")]
    public string BasePath { get; set; } = "";

    [JsonProperty("config")]
    [Description("No longer used, the debug file is used instead.")]
    [SchemaDeprecated("No longer used, the debug file is used instead.")]
    public string Config { get; set; } = "";

    [JsonProperty("defaultOutputFile")]
    [Description("No longer used, the debug file is used instead.")]
    [SchemaDeprecated("No longer used, the debug file is used instead.")]
    public string DefaultOuputFile { get; set; } = "";
}

public class Cc65InputFileOutput
{
    [JsonProperty("filename")]
    [Description("Output file written by ld65, relative to the base path. Wildcards accepted.")]
    [EditorHint(EditorKind.File)]
    public string Filename { get; set; } = "";

    [JsonProperty("startAddress")]
    [EditorHint(EditorKind.Address)]
    [Description("Optional. Load address of the file, if not set it is taken from the debug file.")]
    public int StartAddress { get; set; }

    [JsonProperty("default")]
    [Description("The main output file.")]
    public bool Default { get; set; } = false;

    [JsonProperty("hasHeader")]
    [Description("If the file has a two byte header.")]
    public bool HasHeader { get; set; } = true;

    [JsonProperty("referenceFile")]
    [EditorHint(EditorKind.File)]
    [Description("The source file that will be used to compare the generated data against.")]
    public string ReferenceFile { get; set; } = "";
}

public class Cc65InputFileMap
{
    [JsonProperty("path")]
    [Description("Start of the path in the debug file to replace.")]
    public string Path { get; set; } = "";

    [JsonProperty("replace")]
    [Description("What to replace it with.")]
    public string Replace { get; set; } = "";
}

public class BitmagicInputFile : IDebugProjectFile
{
    [JsonProperty("type")]
    public string Type { get; set; } = "";

    [JsonProperty("filename")]
    [Description("The bmasm source file.")]
    [EditorHint(EditorKind.File, Filter = ["bmasm"])]
    public string Filename { get; set; } = "";

    [JsonProperty("outputFilename")]
    [Description("File to write the main output to, eg 'GAME.PRG' or 'BIN/GAME.PRG'. Defaults to the source name with a .prg extension (eg main.bmasm writes MAIN.PRG). It's written with a 2-byte load address header, unless the name ends .bin.")]
    public string OutputFilename { get; set; } = "";

    [SchemaEnum(typeof(BitMagic.Cpu.CpuFactory))]
    [JsonProperty("cpu")]
    [Description("The CPU this file is compiled for, if it isn't the project's. eg a program that's only loaded if the machine has that CPU. It can be a list, for a file that has to run on any of them, eg a loader. Then it can only use the instructions they all have.")]
    [JsonConverter(typeof(OneOrMoreConverter))]
    public string[]? Cpu { get; set; }
}

/// <summary>
/// A string, or a list of them.
/// </summary>
public class OneOrMoreConverter : JsonConverter<string[]?>
{
    public override string[]? ReadJson(JsonReader reader, Type objectType, string[]? existingValue, bool hasExistingValue, JsonSerializer serializer)
    {
        var token = JToken.Load(reader);

        return token.Type switch
        {
            JTokenType.Null => null,
            JTokenType.Array => token.Select(i => i.ToString()).ToArray(),
            _ => [token.ToString()]
        };
    }

    public override void WriteJson(JsonWriter writer, string[]? value, JsonSerializer serializer)
    {
        if (value is { Length: 1 })
            writer.WriteValue(value[0]);
        else
            serializer.Serialize(writer, value);
    }
}

[JsonObject("rtcNvram")]
public class RecordSettings
{
    [JsonProperty("path")]
    [EditorHint(EditorKind.File, Filter = ["mp4"])]
    [Description("The MP4 to write, relative to the project. {date} is replaced by the date and time, {n} by the next number that isn't taken. .capturevideo can name its own file.")]
    public string Path { get; set; } = RecordingManager.DefaultPath;

    [JsonProperty("wholeSession")]
    [Description("Record from the start of the session to the end.")]
    public bool WholeSession { get; set; } = false;

    [JsonProperty("scale")]
    [Description("Whole number scale for the 640x480 display, nearest neighbour so pixels stay sharp. 2 compresses better than 1.")]
    public int Scale { get; set; } = 2;

    [JsonProperty("lossless")]
    [Description("If the encoder can't keep up, wait for it rather than repeat frames. Every frame is then recorded, but the emulator can slow down.")]
    public bool Lossless { get; set; } = false;

    [JsonProperty("ffmpegPath")]
    [EditorHint(EditorKind.File)]
    [Description("ffmpeg to use. Found on the PATH if not set.")]
    public string FfmpegPath { get; set; } = "";
}

public class RtcNvram
{
    /// <summary>
    /// Filename to load into 0x00 -> 0x60 in the RTCs NVRAM.
    /// Not used if Data has values.
    /// </summary>
    [JsonProperty("file")]
    [EditorHint(EditorKind.File)]
    [Description(@"Filename to load into 0x00 -> 0x60 in the RTCs NVRAM.
 Not used if Data has values.")]
    public string File { get; set; } = "";

    /// <summary>
    /// Data to load into 0x00 -> 0x60 in the RTCs NVRAM.
    /// </summary>
    [Description("Data to load into 0x00 -> 0x60 in the RTCs NVRAM.")]
    [JsonProperty("data")]
    public byte[] Data { get; set; } = new byte[] { };

    /// <summary>
    /// Filename to store the RTCs NVRAM in. This will overwrite.
    /// </summary>
    [JsonProperty("writeFile")]
    [EditorHint(EditorKind.File)]
    [Description("Filename to store the RTCs NVRAM in. This will overwrite.")]
    public string WriteFile { get; set; } = "";
}

[JsonObject("windowPosition")]
public class WindowPosition
{
    /// <summary>
    /// Left edge of the window's client area, in screen pixels.
    /// </summary>
    [JsonProperty("x")]
    [SchemaNoDefault]
    [Description("Left edge of the window's client area, in screen pixels.")]
    public int X { get; set; }

    /// <summary>
    /// Top edge of the window's client area, in screen pixels.
    /// </summary>
    [JsonProperty("y")]
    [SchemaNoDefault]
    [Description("Top edge of the window's client area, in screen pixels.")]
    public int Y { get; set; }
}

[JsonObject("symbolsFile")]
public class SymbolsFile
{
    /// <summary>
    /// File name.
    /// </summary>
    [JsonProperty("symbols", Required = Required.Always)]
    [Description("File name.")]
    [EditorHint(EditorKind.File, Filter = ["sym"])]
    public string Symbols { get; set; } = "";

    /// <summary>
    /// ROM bank that the symbols are for. Omit if not a rombank file. If set any symbols in the ROM area will be discarded.
    /// </summary>
    [JsonProperty("romBank")]
    [Description("ROM bank that the symbols are for. Omit if not a rombank file. If set any symbols in the ROM area will be discarded.")]
    public int? RomBank { get; set; } = null;

    /// <summary>
    /// RAM bank that the symbols are for. Omit if not a rambank file. If set any symbols in the RAM area will be discarded.
    /// </summary>
    [JsonProperty("ramBank")]
    [Description("RAM bank that the symbols are for. Omit if not a rambank file. If set any symbols in the RAM area will be discarded.")]
    public int? RamBank { get; set; } = null;

    /// <summary>
    /// X16 Filename that the symbols are for. Omit if not a X16 binary.
    /// </summary>
    [JsonProperty("filename")]
    [Description("X16 Filename that the symbols are for. Omit if not a X16 binary.")]
    public string Filename { get; set; } = "";

    /// <summary>
    /// Range of memory that is a jump table. Used to create extra symbols.
    /// </summary>
    [JsonProperty("rangeDefinitions")]
    [Description("Range of memory that is a jump table. Used to create extra symbols.")]
    public RangeDefinition[] RangeDefinitions { get; set; } = Array.Empty<RangeDefinition>();
}

[JsonObject("rangeDefinition")]
public class RangeDefinition
{
    /// <summary>
    /// Start address of the jump table.
    /// </summary>
    [JsonProperty("start")]
    [Description("Start address of the jump table, in hex, eg 0xfebd.")]
    [EditorHint(EditorKind.Address)]
    public string Start { get; set; } = "";

    /// <summary>
    /// End address of the jump table.
    /// </summary>
    [JsonProperty("end")]
    [Description("End address of the jump table, in hex, eg 0xff80.")]
    [EditorHint(EditorKind.Address)]
    public string End { get; set; } = "";

    /// <summary>
    /// Type of definition, supported : 'jumptable'
    /// </summary>
    [JsonProperty("type")]
    [Description("Type of definition, supported : 'jumptable'")]
    [SchemaExamples("jumptable")]
    public string Type { get; set; } = "jumptable";
}

[JsonObject("romSource")]
public class RomSource
{
    [JsonProperty("filename")]
    [Description("File to load into ROM.")]
    [EditorHint(EditorKind.File)]
    public string Filename { get; set; } = "";

    [JsonProperty("bank")]
    [Description("ROM bank to load the file into.")]
    public int Bank { get; set; }

    [JsonProperty("address")]
    [Description("Address in the bank to load the file at: a number, or an expression such as \"0xc000\".")]
    [EditorHint(EditorKind.Address)]
    public object Address { get; set; } = "0";
}
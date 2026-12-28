//#define SHOWDAP

using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.Compiler;
using BitMagic.Compiler.Exceptions;
using BitMagic.Compiler.Files;
using BitMagic.Cpu;
using BitMagic.Decompiler;
using BitMagic.Machines;
using BitMagic.TemplateEngine.Compiler;
using BitMagic.X16Debugger.Builder;
using BitMagic.X16Debugger.CustomMessage;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Debugger.Exceptions;
using BitMagic.X16Debugger.Extensions;
using BitMagic.X16Debugger.LSP;
using BitMagic.X16Debugger.Modes;
using BitMagic.X16Debugger.Variables;
using BitMagic.X16Emulator;
using BitMagic.X16Emulator.Display;
using BitMagic.X16Emulator.Snapshot;
using CodingSeb.ExpressionEvaluator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Utilities;
#if SHOWDAP
using Newtonsoft.Json;
#endif
using SysThread = System.Threading.Thread;

namespace BitMagic.X16Debugger;

public partial class X16Debug : DebugAdapterBase
{
    private Emulator _emulator;

    private SysThread? _debugThread;
    private SysThread? _windowThread;

    private SysThread? _externalThread;

    private readonly ServiceManager _serviceManager;
    private readonly Hovers.DebugHover _debugHover;

    // goto target id -> debugger address
    private readonly Dictionary<int, int> _GotoTargets = new();

    private bool _running = true;

    // a launch has started the emulator and window threads, which only EndSession stops
    private bool _sessionLaunched;
    private readonly object _endSessionLock = new();

    private readonly ManualResetEvent _runEvent = new ManualResetEvent(false);
    private readonly object SyncObject = new object();

    // all under SyncObject. DebugLoop is waiting for a continue, so requests can work on the emulator directly
    private bool _parked;
    // run on the debug thread the next time the emulator stops, see RunPendingActions
    private readonly List<Action> _pendingActions = new();
    // the emulator was only stopped for the pending actions, so it carries on once they've run
    private bool _actionStop;
    private bool _userPause;
    // a snapshot was restored, so the change tracker starts again from the restored machine
    private bool _restored;
    // where clicking the Frame Control image runs from, see BeamScrub.cs
    private SavedState? _scrubAnchor;
    // the anchor was put back, so the client is told everything's changed when the run stops rather than before it,
    // otherwise it refreshes at the anchor and again at the stop
    private bool _scrubRestored;

    internal X16DebugProject? _debugProject;
    private IMachine? _machine;
    private readonly string _defaultRomFile;
    public IEmulatorLogger Logger { get; }

    private const int KERNEL_SetNam = 0xffbd;
    private const int KERNEL_Load = 0xffd5;
    private const int KERNEL_SetLfs = 0xffba;
    private const int KERNEL_Open = 0xffc0;
    private const int KERNEL_Close = 0xffc3;
    private const int KERNEL_ChkIn = 0xffc6;
    private const int KERNEL_ChkOut = 0xffc9;
    private const int KERNEL_Save = 0xffd8;

    // Kernal file IO calls that report failure with carry set and the error code in A.
    // The return to the managed caller is hooked so the error can be raised as a FIO exception.
    private static readonly Dictionary<int, string> FileIoCalls = new()
    {
        { KERNEL_Open, "OPEN" },
        { KERNEL_Close, "CLOSE" },
        { KERNEL_ChkIn, "CHKIN" },
        { KERNEL_ChkOut, "CHKOUT" },
        { KERNEL_Load, "LOAD" },
        { KERNEL_Save, "SAVE" },
    };

    private string _pendingFileIoCall = "";
    private string _pendingFileIoDetail = "";

    private KernalFileState _fileState => _serviceManager.KernalFileState;

    // set at launch, used by SetupSdCard
    private string _autobootFile = "";
    private List<string> _sdCardExcludes = new();

    internal readonly string OfficialEmulatorLocation;
    internal readonly string OfficialEmulatorParams;
    private readonly bool _runInOfficialEmulator;

    private EmulatorWindow? _window = null;

    /// <summary>Run without the emulator window (X16D's --headless), for every session in this process.</summary>
    public static bool Headless { get; set; }


    // True on --queryport: view/amend only, never owns the session. See RequireNotAttachOnly().
    private readonly bool _attachOnly;

    // Seeds ServiceManagerFactory up front so an attachOnly connection never has to (it must
    // never create one itself). ServiceManagerFactory/ServiceManager are internal; this is the
    // public seam for callers like X16D's server mode, which needs this before any connection
    // - dapport or queryport - arrives.
    public static void EnsureServiceManagerInitialized(Func<EmulatorOptions?, Emulator> getNewEmulatorInstance, IEmulatorLogger logger)
    {
        if (!ServiceManagerFactory.Initialized())
            ServiceManagerFactory.SetServiceManager(new ServiceManager(getNewEmulatorInstance, logger));
    }

    // This will be started on a second thread, seperate to the emulator
    public X16Debug(Func<EmulatorOptions?, Emulator> getNewEmulatorInstance, Stream stdIn, Stream stdOut, string romFile, string officialEmulatorLocation, bool runInOfficialEmulator = false, string officialEmulatorParams = "", IEmulatorLogger? logger = null, bool attachOnly = false)
    {
        Logger = logger ?? new DebugLogger(this);
        _attachOnly = attachOnly;
        //_serviceManager = new ServiceManager(getNewEmulatorInstance, Logger);

        if (!attachOnly && !ServiceManagerFactory.Initialized())
            ServiceManagerFactory.SetServiceManager(new ServiceManager(getNewEmulatorInstance, Logger));

        _serviceManager = ServiceManagerFactory.GetSeviceMangager();
        _debugHover = new Hovers.DebugHover(_serviceManager);

        _serviceManager.BreakpointManager.BreakpointsUpdated += this.BreakpointManager_BreakpointsUpdated;

        _emulator = _serviceManager.Emulator;
        OfficialEmulatorLocation = officialEmulatorLocation;
        _runInOfficialEmulator = runInOfficialEmulator;
        OfficialEmulatorParams = officialEmulatorParams;

        _defaultRomFile = romFile;

        InitializeProtocolClient(stdIn, stdOut);

#if SHOWDAP
        Protocol.RequestReceived += Protocol_RequestReceived;
        Protocol.RequestCompleted += Protocol_RequestCompleted;
        Protocol.LogMessage += Protocol_LogMessage;
#endif

        Protocol.RegisterRequestType<PaletteRequest, PaletteRequestArguments, PaletteRequestResponse>(delegate (IRequestResponder<PaletteRequestArguments, PaletteRequestResponse> r)
        {
            HandlePaletteRequestAsync(r);
        });
        Protocol.RegisterRequestType<LayerRequest, LayerRequestArguments, LayerRequestResponse>(delegate (IRequestResponder<LayerRequestArguments, LayerRequestResponse> r)
        {
            HandleLayerRequestAsync(r);
        });
        Protocol.RegisterRequestType<ScreenRequest, ScreenRequestArguments, ScreenRequestResponse>(delegate (IRequestResponder<ScreenRequestArguments, ScreenRequestResponse> r)
        {
            HandleScreenRequestAsync(r);
        });
        Protocol.RegisterRequestType<MemoryUseRequest, MemoryUseRequestArguments, MemoryUseRequestResponse>(delegate (IRequestResponder<MemoryUseRequestArguments, MemoryUseRequestResponse> r)
        {
            HandleMemoryUseRequestAsync(r);
        });
        Protocol.RegisterRequestType<MemoryValueTracker, MemoryValueTrackerArguments, MemoryValueTrackerResponse>(delegate (IRequestResponder<MemoryValueTrackerArguments, MemoryValueTrackerResponse> r)
        {
            HandleValueTrackerRequestAsync(r);
        });
        Protocol.RegisterRequestType<HistoryRequest, HistoryRequestArguments, HistoryRequestResponse>(delegate (IRequestResponder<HistoryRequestArguments, HistoryRequestResponse> r)
        {
            HandleHistoryRequestAsync(r);
        });
        Protocol.RegisterRequestType<SpriteRequest, SpriteRequestArguments, SpriteRequestResponse>(delegate (IRequestResponder<SpriteRequestArguments, SpriteRequestResponse> r)
        {
            HandleSpriteRequestAsync(r);
        });
        Protocol.RegisterRequestType<CpuProfilerRequest, CpuProfilerArguements, CpuProfilerResponse>(delegate (IRequestResponder<CpuProfilerArguements, CpuProfilerResponse> r)
        {
            HandlCpuProfilerRequestAsync(r);
        });
        Protocol.RegisterRequestType<MemorySearchRequest, MemorySearchArguments, MemorySearchResponse>(delegate (IRequestResponder<MemorySearchArguments, MemorySearchResponse> r)
        {
            HandleMemorySearchRequestAsync(r);
        });
        Protocol.RegisterRequestType<KeyboardInputRequest, KeyboardInputRequestArguments, KeyboardInputRequestResponse>(delegate (IRequestResponder<KeyboardInputRequestArguments, KeyboardInputRequestResponse> r)
        {
            HandleKeyboardInputRequestAsync(r);
        });
        Protocol.RegisterRequestType<MouseInputRequest, MouseInputRequestArguments, MouseInputRequestResponse>(delegate (IRequestResponder<MouseInputRequestArguments, MouseInputRequestResponse> r)
        {
            HandleMouseInputRequestAsync(r);
        });
        Protocol.RegisterRequestType<NmiButtonRequest, NmiButtonRequestArguments, NmiButtonRequestResponse>(delegate (IRequestResponder<NmiButtonRequestArguments, NmiButtonRequestResponse> r)
        {
            r.SetResponse(NmiButtonRequestHandler.HandleRequest(_emulator));
        });
        Protocol.RegisterRequestType<VeraJp1Request, VeraJp1RequestArguments, VeraJp1RequestResponse>(delegate (IRequestResponder<VeraJp1RequestArguments, VeraJp1RequestResponse> r)
        {
            r.SetResponse(VeraJp1RequestHandler.HandleRequest(r.Arguments, _emulator));
        });
        Protocol.RegisterRequestType<StartAudioRecordingRequest, StartAudioRecordingRequestArguments, StartAudioRecordingRequestResponse>(delegate (IRequestResponder<StartAudioRecordingRequestArguments, StartAudioRecordingRequestResponse> r)
        {
            HandleStartAudioRecordingRequestAsync(r);
        });
        Protocol.RegisterRequestType<StopAudioRecordingRequest, StopAudioRecordingRequestArguments, StopAudioRecordingRequestResponse>(delegate (IRequestResponder<StopAudioRecordingRequestArguments, StopAudioRecordingRequestResponse> r)
        {
            HandleStopAudioRecordingRequestAsync(r);
        });
        Protocol.RegisterRequestType<StartVideoRecordingRequest, StartVideoRecordingRequestArguments, StartVideoRecordingRequestResponse>(delegate (IRequestResponder<StartVideoRecordingRequestArguments, StartVideoRecordingRequestResponse> r)
        {
            r.SetResponse(VideoRecordingRequestHandler.HandleStartRequest(r.Arguments, _serviceManager));
        });
        Protocol.RegisterRequestType<StopVideoRecordingRequest, StopVideoRecordingRequestArguments, StopVideoRecordingRequestResponse>(delegate (IRequestResponder<StopVideoRecordingRequestArguments, StopVideoRecordingRequestResponse> r)
        {
            // responds when the MP4 is written, without holding up other requests
            VideoRecordingRequestHandler.HandleStopRequest(r.Arguments, _serviceManager).ContinueWith(t => r.SetResponse(t.Result), TaskScheduler.Default);
        });
        Protocol.RegisterRequestType<TakeSnapshotRequest, TakeSnapshotRequestArguments, SnapshotRequestResponse>(delegate (IRequestResponder<TakeSnapshotRequestArguments, SnapshotRequestResponse> r)
        {
            HandleTakeSnapshotRequestAsync(r);
        });
        Protocol.RegisterRequestType<GetSnapshotsRequest, GetSnapshotsRequestArguments, GetSnapshotsRequestResponse>(delegate (IRequestResponder<GetSnapshotsRequestArguments, GetSnapshotsRequestResponse> r)
        {
            r.SetResponse(new GetSnapshotsRequestResponse { Snapshots = _serviceManager.SnapshotManager.Snapshots.Select(i => i.ToInfo()).ToList() });
        });
        Protocol.RegisterRequestType<RestoreSnapshotRequest, SnapshotIdRequestArguments, SnapshotRequestResponse>(delegate (IRequestResponder<SnapshotIdRequestArguments, SnapshotRequestResponse> r)
        {
            r.SetResponse(HandleRestoreSnapshotRequest(r.Arguments));
        });
        Protocol.RegisterRequestType<BeamScrubRequest, BeamScrubRequestArguments, BeamScrubRequestResponse>(delegate (IRequestResponder<BeamScrubRequestArguments, BeamScrubRequestResponse> r)
        {
            HandleBeamScrubRequestAsync(r);
        });
        Protocol.RegisterRequestType<SetMuteRequest, SetMuteRequestArguments, SetMuteRequestResponse>(delegate (IRequestResponder<SetMuteRequestArguments, SetMuteRequestResponse> r)
        {
            _emulator.DebuggerMute = r.Arguments.Muted;
            r.SetResponse(new SetMuteRequestResponse { Muted = _emulator.DebuggerMute });
        });
        Protocol.RegisterRequestType<DeleteSnapshotRequest, SnapshotIdRequestArguments, SnapshotRequestResponse>(delegate (IRequestResponder<SnapshotIdRequestArguments, SnapshotRequestResponse> r)
        {
            r.SetResponse(new SnapshotRequestResponse { Success = _serviceManager.SnapshotManager.Delete(r.Arguments.Id) });
        });
        Protocol.RegisterRequestType<SaveSnapshotRequest, SaveSnapshotRequestArguments, SnapshotRequestResponse>(delegate (IRequestResponder<SaveSnapshotRequestArguments, SnapshotRequestResponse> r)
        {
            r.SetResponse(HandleSaveSnapshotRequest(r.Arguments));
        });
        Protocol.RegisterRequestType<LoadSnapshotRequest, LoadSnapshotRequestArguments, SnapshotRequestResponse>(delegate (IRequestResponder<LoadSnapshotRequestArguments, SnapshotRequestResponse> r)
        {
            r.SetResponse(HandleLoadSnapshotRequest(r.Arguments));
        });
        Protocol.RegisterRequestType<RenameSnapshotRequest, RenameSnapshotRequestArguments, SnapshotRequestResponse>(delegate (IRequestResponder<RenameSnapshotRequestArguments, SnapshotRequestResponse> r)
        {
            r.SetResponse(new SnapshotRequestResponse { Success = _serviceManager.SnapshotManager.Rename(r.Arguments.Id, r.Arguments.Name) });
        });
        Protocol.RegisterRequestType<ModeRequest, ModeRequestArguments, ModeRequestResponse>(delegate (IRequestResponder<ModeRequestArguments, ModeRequestResponse> r)
        {
            r.SetResponse(HandleModeRequest(r.Arguments));
        });
    }

#if SHOWDAP
    private void Protocol_LogMessage(object? sender, LogEventArgs e)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write("LOG ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine(JsonConvert.SerializeObject(e));
        Console.ResetColor();
    }

    private void Protocol_RequestCompleted(object? sender, RequestCompletedEventArgs e)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write("CMP ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine(JsonConvert.SerializeObject(e));
        Console.ResetColor();
    }

    private void Protocol_RequestReceived(object? sender, RequestReceivedEventArgs e)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.Write("RCV ");
        Console.ForegroundColor = ConsoleColor.White;
        Console.WriteLine(JsonConvert.SerializeObject(e));
        Console.ResetColor();
    }
#endif

    public SysThread? DebugThread => _debugThread;

    /// <summary>
    /// Runs the adaptor, and returns once debugging is over.
    /// </summary>
    public void Run()
    {
        Protocol.Run();
        Protocol.WaitForReader();
    }

    #region Initialize/Disconnect

    protected override InitializeResponse HandleInitializeRequest(InitializeArguments arguments)
    {
        Protocol.SendEvent(new InitializedEvent());

        return new InitializeResponse()
        {
            SupportsReadMemoryRequest = true,
            SupportsDisassembleRequest = true,
            SupportsWriteMemoryRequest = true,
            SupportsInstructionBreakpoints = true,
            SupportsGotoTargetsRequest = true,
            SupportsLoadedSourcesRequest = true,
            SupportsSetVariable = true,
            SupportsLogPoints = true,
            SupportsConditionalBreakpoints = true,
            SupportsHitConditionalBreakpoints = true,
            //SupportsDataBreakpoints = true,
            SupportsEvaluateForHovers = true,
            SupportsExceptionInfoRequest = true,
            SupportsExceptionOptions = true,
            ExceptionBreakpointFilters = ExceptionManager.GetExceptionList(),
            SupportsFunctionBreakpoints = true
        };
    }

    // Only meaningful on --queryport connections; guards launch/continue/step/setBreakpoints/
    // a terminating disconnect there, since those belong to the owning --dapport connection.
    private void RequireNotAttachOnly(string action)
    {
        if (_attachOnly)
            throw new ProtocolException($"{action} is not supported on an attach connection.");
    }

    protected override AttachResponse HandleAttachRequest(AttachArguments arguments)
    {
        if (!ServiceManagerFactory.IsSessionActive)
            throw new ProtocolException("No debug session is currently running.");

        return new AttachResponse();
    }

    /// <summary>
    /// Finds the debuggable file for a romSource entry. The filename is usually where the file was written, eg
    /// 'app/build/x16/kernal.bin' for a cc65 output named 'build/x16/kernal.bin' with an outputFolder of 'app'.
    /// </summary>
    private DebugWrapper? FindRomSourceFile(string filename)
    {
        var fileManager = _serviceManager.DebugableFileManager;
        var normalised = filename.Replace('\\', '/').TrimStart('.', '/');

        // relative to the output folder
        var outputFolder = (_debugProject?.OutputFolder ?? "").Replace('\\', '/').Trim('.', '/');
        if (!string.IsNullOrEmpty(outputFolder) && normalised.StartsWith(outputFolder + "/", StringComparison.OrdinalIgnoreCase))
        {
            var found = fileManager.GetFile_New(normalised[(outputFolder.Length + 1)..]);
            if (found != null)
                return found;
        }

        return fileManager.GetFile_New(normalised) ??
            fileManager.GetFile_New(Path.GetFileName(normalised)) ??
            fileManager.GetFileByName(normalised);
    }

    protected override LaunchResponse HandleLaunchRequest(LaunchArguments arguments)
    {
        RequireNotAttachOnly("launch");

        // breakpoints that arrive during the launch may belong to the debug mode, so they wait for it
        if (LaunchHasDebugMode(arguments))
            _modeReady.Reset();

        try
        {
            return Launch(arguments);
        }
        finally
        {
            _modeReady.Set();
        }
    }

    private LaunchResponse Launch(LaunchArguments arguments)
    {
        var toCompile = arguments.ConfigurationProperties.GetValueAsString("program");
        var workspaceFolder = arguments.ConfigurationProperties.GetValueAsString("cwd");
        // launch.json's stopOnEntry is ignored, stepping comes from the project file. This is set by tools (eg X16M)
        // that need to control stepping regardless of the project file.
        var stopOnEntryOverride = arguments.ConfigurationProperties.GetValueAsBool("stopOnEntryOverride");
        // Same for audio, X16M mutes by default regardless of the project file.
        var muteAudioOverride = arguments.ConfigurationProperties.GetValueAsBool("muteAudioOverride");

        if (!File.Exists(toCompile))
        {
            throw new ProtocolException($"Launch failed because '{toCompile}' does not exist.");
        }

        if (string.Equals(Path.GetExtension(toCompile), ".json", StringComparison.CurrentCultureIgnoreCase))
        {
            if (!File.Exists(toCompile))
                throw new ProtocolException($"File not found '{toCompile}'.");

            try
            {
                DebugProjectFileConverter.SetLogger(Logger);
                _debugProject = X16DebugProject.Load(toCompile, workspaceFolder);
            }
            catch (Exception e)
            {
                throw new ProtocolException(e.Message);
            }
        }
        else
        {
            _debugProject = new X16DebugProject { SourceOnly = true, Source = toCompile };
        }

        // so there can be a launch for each CPU, with the one project
        var cpuOverride = arguments.ConfigurationProperties.GetValueAsString("cpu");
        if (!string.IsNullOrWhiteSpace(cpuOverride))
        {
            if (!CpuFactory.TryGetCpu(cpuOverride, out var launchCpu))
                throw new ProtocolException($"Unknown CPU '{cpuOverride}' in launch.json. It can be {string.Join(", ", CpuFactory.Names)}.");

            _debugProject.Cpu = launchCpu.Name;
        }

        var stopOnEntry = stopOnEntryOverride ?? _debugProject.StartStepping;

        // a file on its own says what it's for itself
        Target target;
        try
        {
            target = _debugProject.GetTarget() ?? Target.Find(File.ReadLines(toCompile));
        }
        catch (CompilerException e)
        {
            throw new ProtocolException(e.Message);
        }

        // EmulatorOptions
        var emulatiorOptions = new EmulatorOptions() { Cpu = target.Cpu.Name, HistorySize = _debugProject.HistorySize, WindowScale = _debugProject.WindowScale,
            WindowPosition = _debugProject.WindowPosition == null ? null : (_debugProject.WindowPosition.X, _debugProject.WindowPosition.Y),
            MuteAudio = muteAudioOverride ?? _debugProject.MuteAudio, HotKeys = _debugProject.HotKeys };
        _emulator.Reset();
        try
        {
            _emulator.SetOptions(emulatiorOptions);
        }
        catch (ArgumentException e)
        {
            throw new ProtocolException(e.Message);
        }
        _serviceManager.VariableManager.SetupCpuVariables(); // it can be a different CPU now
        _emulator.EnableWifi = _debugProject.Wifi;
        _emulator.FxFixed = _debugProject.FxFixed;
        LoadVeraFlash();
        _emulator.StartRtc(_debugProject.Rtc);

        var recording = _serviceManager.RecordingManager;
        recording.Settings = _debugProject.Record ?? new RecordSettings();
        recording.BasePath = _debugProject.BasePath;
        recording.Logger = Logger;
        recording.SendEvent = e => Protocol.SendEvent(e);

        // Clear Ram
        if (_debugProject.MemoryFillValue != 0)
            _emulator.FillMemory(_debugProject.MemoryFillValue);

        // Load ROM
        var rom = _defaultRomFile;

        var emulatorExists = false;

        if (string.IsNullOrWhiteSpace(_debugProject.EmulatorDirectory))
        {
            _debugProject.EmulatorDirectory = OfficialEmulatorLocation;
        }

        if (!string.IsNullOrWhiteSpace(_debugProject.EmulatorDirectory))
        {
            if (Directory.Exists(_debugProject.EmulatorDirectory))
            {
                Logger.LogLine($"Using emulator directory '{_debugProject.EmulatorDirectory}'.");
                emulatorExists = true;
            }
            else
                Logger.LogLine($"Emulator directory '{_debugProject.EmulatorDirectory}' does not exist.");
        }

        if (emulatorExists && File.Exists(Path.Combine(_debugProject.EmulatorDirectory, "rom.bin")))
        {
            rom = Path.Combine(_debugProject.EmulatorDirectory, "rom.bin");
        }

        if (!string.IsNullOrWhiteSpace(_debugProject.RomFile))
        {
            var foundRom = false;
            if (File.Exists(_debugProject.RomFile))
            {
                rom = _debugProject.RomFile;
                foundRom = true;
            }

            if (!foundRom)
            {
                var thisPath = Path.Combine(_debugProject.BasePath, _debugProject.RomFile);
                if (File.Exists(thisPath))
                {
                    rom = thisPath;
                    foundRom = true;
                }
            }

            if (!foundRom)
                Logger.LogError($"*** Project Rom file not found: {_debugProject.RomFile}");
        }

        if (!File.Exists(rom))
        {
            Logger.LogError($"*** Rom file not found: {rom}");
            throw new Exception($"Rom file not found {rom}");
        }

        Logger.Log($"Loading Rom '{rom}'... ");
        var romData = File.ReadAllBytes(rom);
        for (var i = 0; i < romData.Length; i++)
        {
            _emulator.RomBank[i] = romData[i];
        }
        Logger.LogLine("Done.");
        // end load rom

        // Load Cartridge
        if (!string.IsNullOrWhiteSpace(_debugProject.Cartridge))
        {
            Logger.Log($"Loading Cartridge '{_debugProject.Cartridge}'... ");
            var result = _emulator.LoadCartridge(_debugProject.Cartridge);

            if (result.Result == CartridgeHelperExtension.LoadCartridgeResultCode.Ok)
            {
                Logger.LogLine("Done.");
                if (result.Size > 0)
                {
                    var current = _debugProject.RomBankNames.ToList();
                    while (current.Count < 32)
                        current.Add("");

                    for (var i = current.Count; i < 32 + Math.Round(result.Size / (double)0x4000, MidpointRounding.ToPositiveInfinity); i++)
                    {
                        current.Add($"Cartridge_{i:000}");
                    }
                    _debugProject.RomBankNames = current.ToArray();
                }
            }
            else
            {
                Logger.LogLine("Error.");
                Logger.LogError(result.Result switch
                {
                    CartridgeHelperExtension.LoadCartridgeResultCode.FileNotFound => "*** File not found.",
                    CartridgeHelperExtension.LoadCartridgeResultCode.FileTooBig => "*** File too big.",
                    _ => "*** Unknown error."
                });
            }
        }

        _serviceManager.DisassemblerManager.SetProject(_debugProject);

        if (!File.Exists(_debugProject.Source))
        {
            var testSource = Path.Join(_debugProject.BasePath, _debugProject.Source);
            if (File.Exists(testSource))
                _debugProject.Source = testSource;
        }

        // code brings the machine's names with it
        if (string.IsNullOrWhiteSpace(_debugProject.Source))
        {
            _machine = target.Machine;
            _serviceManager.SourceMapManager.AddSymbolsFromMachine(_machine);
        }

        if (emulatorExists)
        {
            var symbolsList = _debugProject.Symbols.ToList();
            for (var i = 0; i < _debugProject.RomBankNames.Length; i++)
            {
                string filename = "";
                if (_debugProject.RomBankSymbols.Length > i && _debugProject.RomBankSymbols[i] != string.Empty)
                {
                    filename = _debugProject.RomBankSymbols[i];
                    if (filename == " ")
                    {
                        Logger.LogLine($"Blank symbol override, skipping entry for {_debugProject.RomBankNames[i]}.");
                        continue;
                    }
                }

                if (string.IsNullOrEmpty(filename))
                {
                    filename = Path.Combine(_debugProject.EmulatorDirectory, _debugProject.RomBankNames[i].ToLower() + ".sym");
                }
                else if (!File.Exists(filename))
                {
                    filename = Path.Combine(_debugProject.BasePath, filename);
                }

                if (!File.Exists(filename))
                {
                    Logger.LogLine($"Warning: Symbols file '{filename}' doesn't exist.");
                    continue;
                }

                var symbols = _debugProject.Symbols.FirstOrDefault(b => b.RomBank != null && b.RomBank == i);

                if (symbols != null && !string.IsNullOrWhiteSpace(symbols.Filename))
                    continue;

                if (symbols == null)
                {
                    symbols = new SymbolsFile() { RomBank = i };
                    symbolsList.Add(symbols);

                    if (i == 0)
                    {
                        symbols.RangeDefinitions = new[] { new RangeDefinition() { Type = "JumpTable", Start = "0xfebd", End = "0xff80" },
                                                           new RangeDefinition() { Start = "0xff81", End = "0xfff6" }};
                    }
                    else if (i == 2)
                    {
                        symbols.RangeDefinitions = new[] { new RangeDefinition() { Type = "JumpTable", Start = "0xc000", End = "0xc036" } };
                    }
                }

                symbols.Symbols = filename;
            }
            _debugProject.Symbols = symbolsList.ToArray();
        }

        _serviceManager.DirectoryTracker.FindCurVolume(_debugProject.Symbols);

        // Keyboard buffer
        if (_debugProject.KeyboardBuffer != null && _debugProject.KeyboardBuffer.Any())
        {
            _emulator.Smc.SmcKeyboard_ReadNoData = 0;
            foreach (var i in _debugProject.KeyboardBuffer.Take(16))
                _emulator.SmcBuffer.PushKeyboard(i);
        }

        // Mouse buffer
        if (_debugProject.MouseBuffer != null && _debugProject.MouseBuffer.Any())
        {
            _emulator.Smc.SmcKeyboard_ReadNoData = 0;
            foreach (var i in _debugProject.MouseBuffer.Take(8))
                _emulator.SmcBuffer.PushMouseByte(i);
        }

        // RTC NVRAM
        if (_debugProject.NvRam != null)
        {
            byte[]? nvramData = null;
            if (_debugProject.NvRam.Data.Any())
            {
                nvramData = _debugProject.NvRam.Data;
            }
            else if (!string.IsNullOrWhiteSpace(_debugProject.NvRam.File))
            {
                if (File.Exists(_debugProject.NvRam.File))
                {
                    Logger.LogLine($"Loading NVRAM from '{_debugProject.NvRam.File}'.");
                    try
                    {
                        nvramData = File.ReadAllBytes(_debugProject.NvRam.File).Take(0x40).ToArray();
                    }
                    catch (Exception e)
                    {
                        Logger.LogError($"Could not read NVRAM File'.");
                        Logger.LogError(e.Message);
                    }
                }
                else
                {
                    Logger.LogError($"NVRAM File not found '{_debugProject.NvRam.File}'.");
                }
            }

            if (nvramData != null)
            {
                int i = 0;
                while (i < 0x40 && i < nvramData.Length)
                {
                    _emulator.RtcNvram[i] = nvramData[i];
                    i++;
                }
            }
        }

        _serviceManager.BreakpointManager.DebuggerBreakpoints.Add(KERNEL_SetNam);
        _serviceManager.BreakpointManager.DebuggerBreakpoints.Add(KERNEL_SetLfs);
        foreach (var fileIoCall in FileIoCalls.Keys)
            _serviceManager.BreakpointManager.DebuggerBreakpoints.Add(fileIoCall);
        _serviceManager.BreakpointManager.SetDebuggerBreakpoints();
        _emulator.SetKernalNeeds(target.Machine);

        if (!string.IsNullOrWhiteSpace(_debugProject.SdCard))
        {
            var sdcard = Path.GetFullPath(_debugProject.SdCard, _debugProject.BasePath);
            if (File.Exists(sdcard))
            {
                Logger.LogLine($"Loading SD Card '{_debugProject.SdCard}'...");
                var sdCard = new SdCard(sdcard, Logger);
                _emulator.LoadSdCard(sdCard);
            }
            else
            {
                Logger.LogLine($"Cannot find SD Card '{sdcard}'.");
            }
        }

        if (_emulator.SdCard == null)
        {
            var sdCard = new SdCard(16, Logger);
            _emulator.LoadSdCard(sdCard);
        }

        // no compileOptions is the same as an empty one
        _debugProject.CompileOptions ??= new Compiler.CompileOptions();

        var debugReturn = DebugBuilder.BuildDebugProject(_debugProject, workspaceFolder, Protocol, _emulator, _serviceManager, Logger, out var autobootFile);

        if (debugReturn != null)
            return debugReturn;

        // the hover describes the build that's running, even if the language server rebuilds after this
        _debugHover.SetSnapshot(_serviceManager.HoverSnapshot);

        // Compilation succeeded - (re)build the "Globals" scope from what was just
        // compiled. Doesn't depend on the current stack frame (unlike Locals), so this
        // only needs doing once here, not per scopes request.
        _serviceManager.VariableManager.RebuildGlobals(_serviceManager.DebugableFileManager);

        // AUTOBOOT.X16 is written with everything else in SetupSdCard
        _autobootFile = autobootFile;

        // ROM Patching
        var romfiles = new List<string>();
        _sdCardExcludes = romfiles;
        if (_debugProject.RomSource != null)
        {
            var evaluator = new BaseExpressionEvaluator();

            foreach (var i in _debugProject.RomSource)
            {
                var thisFile = Path.GetFileName(i.Filename);
                romfiles.Add(thisFile);
                var debugableFile = FindRomSourceFile(i.Filename);

                if (debugableFile == null)
                {
                    Logger.LogError($"Cannot find '{i.Filename}'.");
                    continue;
                }

                romfiles.Add(debugableFile.Path); // so it isn't also put on the SD card

                int address;
                if (i.Address is int or long)
                {
                    // Newtonsoft reads a number into an object property as a long
                    address = Convert.ToInt32(i.Address);
                }
                else if (i.Address is string v)
                {
                    try
                    {
                        address = evaluator.Evaluate<int>(v);
                    }
                    catch (Exception e)
                    {
                        Logger.LogError($"Cannot parse address '{v}' for '{i.Filename}' ({e.Message})  so skipping.");
                        continue;
                    }
                }
                else
                {
                    Logger.LogError($"Cannot parse address for '{i.Filename}' so skipping.");
                    continue;
                }

                if (address < 0xc000 || address >= 0x10000)
                {
                    Logger.LogError($"Address for '{i.Filename}' {address:X4} is not in the ROM area.");
                    continue;
                }

                Logger.Log($"Loading debugger info for '{i.Filename}' into ROM at 0x{i.Bank:X2}{address:X4}... ");

                var actFilename = FileHelper.GetFilename(i.Filename, _debugProject, workspaceFolder);

                if (actFilename != null)
                {
                    var data = File.ReadAllBytes(actFilename);
                    var baseAddress = i.Bank * 0x4000 + address - 0xc000;

                    for (var idx = 0; idx < data.Length; idx++)
                    {
                        if (_emulator.RomBankAct == i.Bank)
                            _emulator.Memory[address + idx] = data[idx];

                        _emulator.RomBank[baseAddress + idx] = data[idx];
                    }

                    var actualAddress = AddressFunctions.GetDebuggerAddress(address, 0, i.Bank);

                    var currentBank = _emulator.RomBankAct;
                    _emulator.RomBankAct = (uint)i.Bank;
                    var breakpoints = debugableFile.FileLoaded(_emulator, actualAddress, false, _serviceManager.SourceMapManager, _serviceManager.DebugableFileManager);
                    _emulator.RomBankAct = currentBank;

                    Logger.LogLine("Done");

                    foreach (var breakpoint in breakpoints)
                    {
                        Protocol.SendEvent(new BreakpointEvent(BreakpointEvent.ReasonValue.Changed, breakpoint));
                    }
                }
                else
                {
                    Logger.LogError($"Could not find file '{i.Filename}'");
                }
            }
        }

        // ROM Disassembly
        foreach (var symbols in _debugProject!.Symbols)
        {
            if (_debugProject.CompileOptions.DisplaySymbols)
                Logger.Log($"Loading Symbols {symbols.Symbols}... ");
            try
            {
                var bankData = _emulator.RomBank.Slice((symbols.RomBank ?? 0) * 0x4000, 0x4000).ToArray();
                _serviceManager.SourceMapManager.LoadSymbols(symbols);                                                            // cache
                _serviceManager.SourceMapManager.LoadJumpTable(symbols.RangeDefinitions, 0xc000, symbols.RomBank ?? 0, bankData); // dont cache

                // the bank is disassembled when it's first used, see DisassemblerManager.GetRomBank
                if (_debugProject.CompileOptions.DisplaySymbols)
                    Logger.LogLine("Done.");
            }
            catch (SymbolsFileNotFound)
            {
                if (_debugProject.CompileOptions.DisplaySymbols)
                    Logger.LogLine("Not Found.");
                else
                    Logger.LogLine($"Symbols {symbols.Symbols} Not Found.");
            }
            catch (Exception e)
            {
                throw new ProtocolException(e.Message);
            }
        }

        // ROM banks are disassembled when they're first used (a stack frame, the disassembly view, a breakpoint or opening
        // the source), not here. Tell the client about any created after it's been sent the list.
        _serviceManager.DisassemblerManager.RomBankCreated = bank => Protocol.SendEvent(new LoadedSourceEvent()
        {
            Reason = LoadedSourceEvent.ReasonValue.New,
            Source = bank.AsSource()
        });


        // a debug mode, eg BASIC, now everything it might look at is loaded
        LoadDebugMode(arguments);

        if (_runInOfficialEmulator)
        {
            _externalThread = new SysThread(() => { ExternalEmulatorRunner.Run(this); });
            _externalThread.Name = "DebugLoop Thread";
            _externalThread.Priority = ThreadPriority.Highest;
            _externalThread.Start();

            ServiceManagerFactory.IsSessionActive = true;
            return new LaunchResponse();
        }

        _emulator.Stepping = stopOnEntry;
        _emulator.Control = Control.Paused; // wait for main window
        _emulator.FrameControl = FrameControl.Synced;

        if (_debugProject.Record?.WholeSession == true)
        {
            try
            {
                _serviceManager.RecordingManager.StartWholeSession(_emulator);
            }
            catch (Exception e)
            {
                Logger.LogError($"Can't record the session: {e.Message}");
            }
        }

        _running = true;
        _debugThread = new SysThread(DebugLoop);
        _debugThread.Name = "DebugLoop Thread";
        _debugThread.Priority = ThreadPriority.Highest;
        _debugThread.Start();

        // no window, eg for tests or CI: the emulator still renders, it just isn't shown, so nothing else changes
        if (Headless)
        {
            Logger.LogLine("Running without a window.");
            _emulator.Control = Control.Run; // the window does this once it's open
            _serviceManager.RunWhileStopped = RunWhileStopped;
            _serviceManager.RunIfStopped = RunIfStopped;
            ServiceManagerFactory.IsSessionActive = true;
            return new LaunchResponse();
        }

        _window = new EmulatorWindow() { SettingsKey = "x16d" };

        _windowThread = new SysThread(() =>
        {
            try
            {
                _window.Run(_emulator);
                _window.Dispose();
                Console.WriteLine("Emulator Window closed.");
            }
            catch (Exception e)
            {
                Logger.LogError(e.Message);
                throw new ProtocolException(e.Message);
            }
        });
        _windowThread.Name = "Debugger Window";
        _windowThread.Start();

        _serviceManager.RunWhileStopped = RunWhileStopped;
        _serviceManager.RunIfStopped = RunIfStopped;
        ServiceManagerFactory.IsSessionActive = true;
        lock (_endSessionLock)
            _sessionLaunched = true;
        return new LaunchResponse();
    }

    protected override DisconnectResponse HandleDisconnectRequest(DisconnectArguments arguments)
    {
        RequireNotAttachOnly("disconnect");
        EndSession(force: true);
        return new DisconnectResponse();
    }

    /// <summary>
    /// Tears down a launched session if there still is one: what a disconnect does. For when the
    /// client goes away without disconnecting (eg X16M killed), as the emulator and window threads
    /// would otherwise keep the process running with nobody connected.
    /// </summary>
    public void EndSessionIfActive()
    {
        if (_attachOnly)
            return;

        EndSession();
    }

    private void EndSession(bool force = false)
    {
        lock (_endSessionLock)
        {
            if (!_sessionLaunched && !force)
                return;
            _sessionLaunched = false;
        }

        ServiceManagerFactory.IsSessionActive = false;
        _serviceManager.RunWhileStopped = null;
        _serviceManager.RunIfStopped = null;
        _scrubAnchor = null;
        // Stop the window and emulation threads, then WAIT for both to actually exit
        // before Reset(). Reset() disposes the emulator -- freeing its native memory and
        // calling zimodem_host_destroy() -- which is a use-after-free if either thread is
        // still inside Emulate() / _window.Run(), so the teardown has to stay after the
        // joins. Join in parallel with a bounded timeout so a slow (or wedged) shutdown
        // here can't overrun the DAP client's disconnect timeout: if it does, the client
        // TerminateProcess()es us and none of the cleanup below (zimodem, NVRAM) runs.
        _window?.Stop();

        _running = false;
        _emulator.Control = Control.Stop;            // unblock the in-flight blocking Emulate()
        _runEvent.Set();                             // wake DebugLoop if it's parked at a breakpoint

        var joinTimeout = TimeSpan.FromSeconds(5);
        var debugJoin = Task.Run(() => _debugThread?.Join(joinTimeout) ?? true);
        var windowJoin = Task.Run(() => _windowThread?.Join(joinTimeout) ?? true);
        Task.WaitAll(debugJoin, windowJoin);

        if (!debugJoin.Result)
            Logger.LogError($"Debug thread did not stop within {joinTimeout.TotalSeconds:0}s; continuing teardown regardless (native memory may still be in use).");
        if (!windowJoin.Result)
            Logger.LogError($"Window thread did not stop within {joinTimeout.TotalSeconds:0}s; continuing teardown regardless.");

        // finish any video recording, waiting a little as X16D may exit once this returns
        _serviceManager.RecordingManager.StopAndWait(TimeSpan.FromSeconds(20));

        // persist anything that needs it
        // RTC NVRAM
        if (_debugProject != null && _debugProject.NvRam != null && !string.IsNullOrWhiteSpace(_debugProject.NvRam.WriteFile))
        {
            try
            {
                Logger.LogLine($"Saving NVRAM to {_debugProject.NvRam.WriteFile}");
                File.WriteAllBytes(_debugProject.NvRam.WriteFile, _emulator.RtcNvram.ToArray());
            }
            catch (Exception e)
            {
                Logger.LogError("Error Saving NVRAM:");
                Logger.LogError(e.Message);
            }
        }

        // VERA's flash
        if (_debugProject != null && !string.IsNullOrWhiteSpace(_debugProject.VeraFlashOutput))
        {
            try
            {
                var output = Path.GetFullPath(_debugProject.VeraFlashOutput, _debugProject.BasePath);
                Logger.LogLine($"Saving VERA's flash to {output}");
                _emulator.SaveVeraFlash(output);
            }
            catch (Exception e)
            {
                Logger.LogError("Error saving VERA's flash:");
                Logger.LogError(e.Message);
            }
        }

        UnloadDebugMode();
        _emulator = _serviceManager.Reset();

        if (_machine != null)
        {
            _serviceManager.SourceMapManager.AddSymbolsFromMachine(_machine);
        }
    }

    #endregion

    #region Breakpoints

    // a program can be there and not be meant for this machine, so it's only worth saying once it's loaded
    private void WarnIfWrongCpu(DebugWrapper file)
    {
        if (file.CompileState?.WhyNotOn(_emulator.GetCpuDefinition()) is { } reason)
            Logger.LogError($"WARNING: '{file.Path}' won't run: {reason}.");
    }

    protected override SetBreakpointsResponse HandleSetBreakpointsRequest(SetBreakpointsArguments arguments)
    {
        RequireNotAttachOnly("setBreakpoints");
        WaitForDebugMode();
        return _mode?.SetBreakpoints(arguments) ?? _serviceManager.BreakpointManager.HandleSetBreakpointsRequest(arguments);
    }

    protected override SetInstructionBreakpointsResponse HandleSetInstructionBreakpointsRequest(SetInstructionBreakpointsArguments arguments)
    {
        RequireNotAttachOnly("setInstructionBreakpoints");
        return _serviceManager.BreakpointManager.HandleSetInstructionBreakpointsRequest(arguments);
    }

    public void BreakpointManager_BreakpointsUpdated(object? sender, BreakpointsUpdatedEventArgs e)
    {
        if (e.Breakpoints == null)
            return;

        foreach (var breakpoint in e.Breakpoints)
        {
            Protocol.SendEvent(new BreakpointEvent(e.UpdateType switch
            {
                BreakpointsUpdatedEventArgs.BreakpointsUpdatedType.New => BreakpointEvent.ReasonValue.New,
                BreakpointsUpdatedEventArgs.BreakpointsUpdatedType.Changed => BreakpointEvent.ReasonValue.Changed,
                BreakpointsUpdatedEventArgs.BreakpointsUpdatedType.Removed => BreakpointEvent.ReasonValue.Removed,
                _ => BreakpointEvent.ReasonValue.Unknown
            }, breakpoint));
        }
    }

    protected override SetFunctionBreakpointsResponse HandleSetFunctionBreakpointsRequest(SetFunctionBreakpointsArguments arguments)
    {
        RequireNotAttachOnly("setFunctionBreakpoints");
        return _serviceManager.BreakpointManager.HandleFunctionBreakpointsRequest(arguments);
    }

    #endregion

    #region Continue/Stepping

    // Startup
    protected override ConfigurationDoneResponse HandleConfigurationDoneRequest(ConfigurationDoneArguments arguments)
    {
        return new ConfigurationDoneResponse();
    }

    protected override ContinueResponse HandleContinueRequest(ContinueArguments arguments)
    {
        RequireNotAttachOnly("continue");
        _mode?.Continue();
        _emulator.Stepping = false;
        lock (SyncObject)
        {
            _runEvent.Set();
        }

        return new ContinueResponse();
    }

    protected override StepInResponse HandleStepInRequest(StepInArguments arguments)
    {
        RequireNotAttachOnly("stepIn");
        if (ModeStep(DebugModeStep.Into))
            return new StepInResponse();
        _emulator.Stepping = true;
        lock (SyncObject)
        {
            _runEvent.Set();
        }

        return new StepInResponse();
    }

    protected override StepOutResponse HandleStepOutRequest(StepOutArguments arguments)
    {
        RequireNotAttachOnly("stepOut");
        if (ModeStep(DebugModeStep.Out))
            return new StepOutResponse();
        _emulator.Stepping = false;
        _serviceManager.StackManager.SetBreakpointOnCaller();

        lock (SyncObject)
        {
            _runEvent.Set();
        }

        return new StepOutResponse();
    }

    protected override NextResponse HandleNextRequest(NextArguments arguments)
    {
        RequireNotAttachOnly("next");
        if (ModeStep(DebugModeStep.Over))
            return new NextResponse();
        if (_emulator.GetFlowAt(_emulator.Pc) == InstructionFlow.Call)
        {
            _emulator.StackBreakpoints[_emulator.Cpu.StackSlot(0)] = 0x01;

            _emulator.Stepping = false;
            lock (SyncObject)
            {
                _runEvent.Set();
            }
        }
        else // if its not a call, just step
        {
            _emulator.Stepping = true;
            lock (SyncObject)
            {
                _runEvent.Set();
            }
        }

        return new NextResponse();
    }

    protected override GotoResponse HandleGotoRequest(GotoArguments arguments)
    {
        RequireNotAttachOnly("goto");
        var toReturn = new GotoResponse();

        if (!_GotoTargets.ContainsKey(arguments.TargetId))
            return toReturn;

        var debuggerAddress = _GotoTargets[arguments.TargetId];
        var (address, bank) = AddressFunctions.GetAddressBank(debuggerAddress);

        // switch bank if the destination is in a bank that isn't currently selected.
        // the core reloads the banked windows from $00/$01 when it resumes.
        if (address >= 0xc000)
        {
            if (_emulator.RomBankAct != bank)
            {
                Logger.LogLine($"Warning: Jump to cursor switched ROM bank from 0x{_emulator.RomBankAct:X2} to 0x{bank:X2}.");
                _emulator.Memory[1] = (byte)bank;
                _emulator.RomBankAct = (uint)bank;
            }
        }
        else if (address >= 0xa000)
        {
            if (_emulator.RamBankAct != bank)
            {
                Logger.LogLine($"Warning: Jump to cursor switched RAM bank from 0x{_emulator.RamBankAct:X2} to 0x{bank:X2}.");
                _emulator.Memory[0] = (byte)bank;
            }
        }

        _emulator.Pc = (ushort)address;
        _emulator.Stepping = true;

        _GotoTargets.Clear();

        // we dont do anything
        this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Step, "Stepping", 0, null, true));

        return toReturn;
    }

    protected override GotoTargetsResponse HandleGotoTargetsRequest(GotoTargetsArguments arguments)
    {
        var toReturn = new GotoTargetsResponse();

        _GotoTargets.Clear();

        arguments.Source.Path = arguments.Source.Path.FixFilename();

        var wrapper = _serviceManager.DebugableFileManager.GetFileSource(arguments.Source);
        if (wrapper == null)
            return toReturn;

        // same lookup as breakpoints, VSCode lines are 1 based
        foreach (var (debuggerAddress, _) in wrapper.FindUltimateAddresses(arguments.Line - 1, _serviceManager.DebugableFileManager))
        {
            var id = _serviceManager.IdManager.GetId();

            _GotoTargets.Add(id, debuggerAddress);

            toReturn.Targets.Add(new GotoTarget()
            {
                InstructionPointerReference = $"0x{debuggerAddress:X6}",
                Id = id,
                Line = arguments.Line,
                Label = AddressFunctions.GetDebuggerAddressDisplayString(debuggerAddress)
            });
        }

        return toReturn;
    }

    protected override PauseResponse HandlePauseRequest(PauseArguments arguments)
    {
        var toReturn = new PauseResponse();

        // the mode stops by itself, eg at the next BASIC statement
        if (_mode != null && _mode.Step(DebugModeStep.Pause))
            return toReturn;

        lock (SyncObject)
        {
            _userPause = true;
            _emulator.Stepping = true;
        }

        return toReturn;
    }

    #endregion

    #region Exceptions

    protected override SetExceptionBreakpointsResponse HandleSetExceptionBreakpointsRequest(SetExceptionBreakpointsArguments arguments) =>
        _serviceManager.ExceptionManager.SetExceptionBreakpointsRequest(arguments);
    protected override ExceptionInfoResponse HandleExceptionInfoRequest(ExceptionInfoArguments arguments) =>
        _serviceManager.ExceptionManager.ExceptionInfoRequest(arguments);

    #endregion

    #region Debug Loop

    // Run the emulator, handle stops, breakpoints, etc.
    // This is running in _debugThread.
    private void DebugLoop()
    {
        Logger.LogLine("Starting emulator");

        SetupSdCard();

        // tell the app that decompiled files have changed
        foreach (var i in _serviceManager.IdManager.GetObjects<DecompileReturn>(ObjectType.DecompiledData))
        {
            Protocol.SendEvent(new LoadedSourceEvent()
            {
                Reason = LoadedSourceEvent.ReasonValue.Changed,
                Source = new Source()
                {
                    Name = i.Name,
                    Path = i.Path,
                    Origin = i.Origin.ToString(),
                    SourceReference = i.ReferenceId
                }
            });
        }

        // set initial breakpoints
        _serviceManager.BreakpointManager.SetNonSourceBreakpoints(_debugProject.Breakpoints);

        Protocol.SendEvent(new MemoryEvent() { MemoryReference = "main", Offset = 0, Count = 0xffff });

        Snapshot? snapshot = _emulator.Snapshot();
        while (_running)
        {
            _serviceManager.BreakpointManager.BeamRunStarting();
            var returnCode = _emulator.Emulate();
            _serviceManager.StackManager.StopReason = returnCode;

            if (RunPendingActions(returnCode == Emulator.EmulatorResult.Stepping))
                continue;

            // a debug mode's breakpoint it doesn't want to stop at, so straight back in
            if (ModeCarriesOn(returnCode))
                continue;

            if (_scrubRestored)
            {
                _scrubRestored = false;
                SendRestoredEvents();
            }

            var changes = snapshot!.Compare();

            if (changes != null)
                _serviceManager.VariableManager.SetChanges(changes);

            //bool wait = true;
            switch (returnCode)
            {
                case Emulator.EmulatorResult.Stepping:
                    // the emulator doesn't check for these while it's stepping, and won't when it carries on from here
                    if (_emulator.StopWhenNotAsNeeded && HandleNotAsNeeded())
                        break;

                    if (!RunDebugActions(_emulator.Breakpoints[_emulator.Pc]))
                        this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Step, "Stepping", 0, null, true));
                    _emulator.Stepping = true;
                    break;
                case Emulator.EmulatorResult.DebugOpCode:
                    this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Breakpoint, "STP hit", 0, null, true));
                    _emulator.Stepping = true;
                    break;
                case Emulator.EmulatorResult.Breakpoint:
                    if ((_emulator.BreakpointSource & Emulator.BreakpointSourceType.Breakpoint) != 0)
                    {
                        HandleSourceBreakpointHit();
                    }
                    if ((_emulator.BreakpointSource & Emulator.BreakpointSourceType.Stack) != 0)
                    {
                        HandleStackbreakpointHit();
                    }
                    if ((_emulator.BreakpointSource & Emulator.BreakpointSourceType.Vram) != 0)
                    {
                        HandleVramBreakpointHit();
                    }
                    if ((_emulator.BreakpointSource & Emulator.BreakpointSourceType.Vsync) != 0)
                    {
                        HandleVsyncBreakpointHit();
                    }
                    if ((_emulator.BreakpointSource & Emulator.BreakpointSourceType.Beam) != 0)
                    {
                        HandleBeamBreakpointHit();
                    }
                    if ((_emulator.BreakpointSource & Emulator.BreakpointSourceType.Spi) != 0)
                    {
                        HandleSpiMisuse();
                    }
                    if ((_emulator.BreakpointSource & Emulator.BreakpointSourceType.Settings) != 0)
                    {
                        HandleNotAsNeeded();
                    }

                    break;
                case Emulator.EmulatorResult.UnknownOpCode:
                    this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Breakpoint, "Unknown OpCode hit", 0, null, true));
                    _emulator.Stepping = true;
                    break;
                case Emulator.EmulatorResult.BrkHit:
                    _serviceManager.ExceptionManager.LastException = "BRK";
                    this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Exception, "BRK hit", 0, null, true));
                    _emulator.Stepping = true;

                    break;
                default:
                    // create sdcard if requested
                    if (_debugProject != null && !string.IsNullOrWhiteSpace(_debugProject.SdCardFinalOutput) && _emulator.SdCard != null)
                    {
                        var sdcardOutput = Path.GetFullPath(_debugProject.SdCardFinalOutput, _debugProject.BasePath);
                        _emulator.SdCard.Save(sdcardOutput, true);
                    }

                    Logger.LogLine($"Stopping. Result : {returnCode}");
                    this.Protocol.SendEvent(new ExitedEvent((int)returnCode));
                    this.Protocol.SendEvent(new TerminatedEvent());
                    _running = false;

                    return;
            }

            if (_emulator.Stepping)
            {
                _window?.PauseAudio(); // no window when headless

                if (changes != null)
                {
                    var toFlag = new HashSet<string>();

                    foreach (var i in changes.Changes)
                    {
                        if (i is MemoryChange memoryChange)
                        {
                            if (memoryChange.MemoryArea == MemoryAreas.Ram && memoryChange.Address < 0x9f00)
                            {
                                Protocol.SendEvent(new MemoryEvent() { MemoryReference = "main", Offset = memoryChange.Address, Count = 1 });
                                if (memoryChange.Address >= 0x200)
                                    toFlag.Add("MainRam.bmasm");
                            }
                            else if (memoryChange.MemoryArea == MemoryAreas.Vram)
                            {
                                Protocol.SendEvent(new MemoryEvent() { MemoryReference = "vram", Offset = memoryChange.Address, Count = 1 });
                            }
                            else if (memoryChange.MemoryArea == MemoryAreas.BankedRam)
                            {
                                int bank = (memoryChange.Address & 0x1fe000) >> 13;
                                Protocol.SendEvent(new MemoryEvent() { MemoryReference = $"rambank_{bank}", Offset = memoryChange.Address - (bank * 0x2000), Count = 1 });
                                toFlag.Add($"z_Bank_0x{bank:X2}.bmasm");
                            }

                        }
                        else if (i is MemoryRangeChange memoryRangeChange)
                        {
                            if (memoryRangeChange.MemoryArea == MemoryAreas.Ram && memoryRangeChange.Start < 0x9f00)
                            {
                                Protocol.SendEvent(new MemoryEvent() { MemoryReference = "main", Offset = memoryRangeChange.Start, Count = memoryRangeChange.End - memoryRangeChange.Start });
                                if (memoryRangeChange.End >= 0x200)
                                    toFlag.Add("MainRam.bmasm");
                            }
                            else if (memoryRangeChange.MemoryArea == MemoryAreas.Vram)
                            {
                                Protocol.SendEvent(new MemoryEvent() { MemoryReference = "vram", Offset = memoryRangeChange.Start, Count = memoryRangeChange.End - memoryRangeChange.Start });
                            }
                            else if (memoryRangeChange.MemoryArea == MemoryAreas.BankedRam)
                            {
                                int bank = (memoryRangeChange.Start & 0x1fe000) >> 13;
                                Protocol.SendEvent(new MemoryEvent() { MemoryReference = $"rambank_{bank}", Offset = memoryRangeChange.Start - (bank * 0x2000), Count = memoryRangeChange.End - memoryRangeChange.Start });
                                toFlag.Add($"z_Bank_0x{bank:X2}.bmasm");
                            }
                        }
                    }

                    if (toFlag.Any())
                    {
                        foreach (var i in _serviceManager.IdManager.GetObjects<DecompileReturn>(ObjectType.DecompiledData))
                        {
                            if (!toFlag.Contains(i.Name))
                                continue;

                            Protocol.SendEvent(new LoadedSourceEvent()
                            {
                                Reason = LoadedSourceEvent.ReasonValue.Changed,
                                Source = new Source()
                                {
                                    Name = i.Name,
                                    Path = i.Path,
                                    Origin = i.Origin.ToString(),
                                    SourceReference = i.ReferenceId
                                }
                            });
                        }
                    }
                }

                lock (SyncObject)
                {
                    _serviceManager.BreakpointManager.RefreshAddressBreakpoints(); // if a load kept any, check them against the new code
                    _serviceManager.BreakpointManager.ClearScrubTarget(); // one shot, whatever stopped the emulator. Before the actions, as a beamScrub can be one of them
                    RunPendingActions(false); // anything that came in after the emulator stopped
                    _parked = true;
                }

                _runEvent.WaitOne(); // wait for a signal to continue
                lock (SyncObject)
                {
                    _runEvent.Reset();
                    _parked = false;
                    _userPause = false;

                    if (_restored)
                    {
                        snapshot!.Snap();
                        _restored = false;
                    }
                }

                _serviceManager.StackManager.Invalidate();
                _window?.ContinueAudio();
            }
        }
    }

    // Runs the actions waiting for the emulator to stop. Returns true if the emulator only stopped for them, so the
    // loop should carry on running rather than report a stop. Only a Stepping result can be ours, any other reason
    // to stop is reported as normal.
    private bool RunPendingActions(bool stepping)
    {
        lock (SyncObject)
        {
            if (_pendingActions.Count == 0)
                return false;

            foreach (var action in _pendingActions)
                action();

            _pendingActions.Clear();

            var carryOn = stepping && _actionStop && !_userPause;
            _actionStop = false;

            if (carryOn)
                _emulator.Stepping = false;

            return carryOn;
        }
    }

    // Runs action on the emulator while it's stopped, now if it already is, otherwise it's stopped at the next
    // instruction and carries on afterwards without VSCode seeing a stop.
    private void RunWhileStopped(Action action)
    {
        lock (SyncObject)
        {
            if (_parked || _debugThread == null)
            {
                action();
                return;
            }

            // if something else has already asked to stop, then that's the stop and it's left alone
            if (!_emulator.Stepping)
                _actionStop = true;

            _pendingActions.Add(action);
            _emulator.Stepping = true;
        }
    }

    // Runs action if the emulator is stopped. The debug loop takes the lock before it carries on, so it waits for this.
    private bool RunIfStopped(Action action)
    {
        lock (SyncObject)
        {
            if (!_parked)
                return false;

            action();
            return true;
        }
    }

    internal void SetupSdCard()
    {
        if (_emulator.SdCard == null) throw new Exception("SDCard is null!");

        new SdCardWriter(_emulator.SdCard, _serviceManager.DebugableFileManager, Logger)
            .Write(_debugProject!.SdCardFiles, _debugProject.BasePath, _sdCardExcludes, _autobootFile);

        // create sdcard if requested
        if (!string.IsNullOrWhiteSpace(_debugProject.SdCardOutput) && _emulator.SdCard != null)
        {
            var sdcardOutput = Path.GetFullPath(_debugProject.SdCardOutput, _debugProject.BasePath);
            _debugProject.SdCardOutput = sdcardOutput; // so if we run the official emulator we dont need to seek
            _emulator.SdCard.Save(sdcardOutput, true);
        }
    }

    private void HandleVramBreakpointHit()
    {
        // need to find the breakpoints that have been hit
        var isData0 = _emulator.State.MemoryRead == 0x9f23 || _emulator.State.MemoryWrite == 0x9f23;
        var isData1 = _emulator.State.MemoryRead == 0x9f24 || _emulator.State.MemoryWrite == 0x9f24;

        if (!isData0 && !isData1)
            return;

        var port = isData0 ? 0x9f23 : 0x9f24;
        var address = isData0 ? _emulator.Vera.Data0_Address : _emulator.Vera.Data1_Address;

        // A read-modify-write (eg inc) steps the port before it writes, so the core checked an address a step or two
        // on. Find it from the breakpoint table, the same way the core did.
        if (_emulator.State.MemoryRead == port && _emulator.State.MemoryWrite == port)
        {
            var step = isData0 ? _emulator.Vera.Data0_Step : _emulator.Vera.Data1_Step;
            var written = address;

            for (var i = 1; i <= 3; i++)
            {
                var candidate = (address + step * i) & 0x1ffff;
                if ((_emulator.VramBreakpoints[candidate] & (byte)Emulator.VeraState.VeraBreakpointType.Write) != 0)
                {
                    written = candidate;
                    break;
                }
            }

            address = written;
        }

        // the end of a range is exclusive
        var breakpoints = _serviceManager.BreakpointManager.VramReadWriteBreakpoints.Where(i => address >= i.Address && address < i.Address + i.Length);

        var stopEvent = new StoppedEvent(StoppedEvent.ReasonValue.Breakpoint, "VRAM Breakpoint hit", 0, null, true);

        stopEvent.HitBreakpointIds = new();

        // need to parse them all incase there are log points
        foreach (var breakpoint in breakpoints)
        {
            if (BreakpointActive(breakpoint.BreakpointState))
            {
                if (breakpoint.BreakpointState.Breakpoint.Id.HasValue)
                    stopEvent.HitBreakpointIds.Add(breakpoint.BreakpointState.Breakpoint.Id.Value);

                _emulator.Stepping = true;
            }
        }

        if (_emulator.Stepping)
        {
            this.Protocol.SendEvent(stopEvent);
        }
    }

    private void HandleVsyncBreakpointHit()
    {
        var stopEvent = new StoppedEvent(StoppedEvent.ReasonValue.Breakpoint, "VSYNC Breakpoint hit", 0, null, true);

        stopEvent.HitBreakpointIds = new();
        _emulator.Stepping = true;

        var currentFrame = _emulator.Vera.Frame_Count;
        // need to parse them all incase there are log points
        foreach (var breakpoint in _serviceManager.BreakpointManager.VsyncBreakpoinst.Where(i => i.FrameNumber == currentFrame || i.FrameNumber == 0))
        {
            if (BreakpointActive(breakpoint.BreakpointState))
            {
                if (breakpoint.BreakpointState.Breakpoint.Id.HasValue)
                    stopEvent.HitBreakpointIds.Add(breakpoint.BreakpointState.Breakpoint.Id.Value);

                _emulator.Stepping = true;
            }
        }

        // get next breakpoint and set it, otherwise disable
        var next = _serviceManager.BreakpointManager.VsyncBreakpoinst.Where(i => i.FrameNumber == 0 || i.FrameNumber > currentFrame).OrderBy(i => i.FrameNumber).FirstOrDefault();

        if (next != null)
        {
            if (next.FrameNumber == 0)
                _emulator.Vera.Frame_Count_Breakpoint = currentFrame + 1;
            else
                _emulator.Vera.Frame_Count_Breakpoint = next.FrameNumber;
        }
        else
        {
            _emulator.Vera.Frame_Count_Breakpoint = 0xffffffff;
        }

        if (_emulator.Stepping)
        {
            this.Protocol.SendEvent(stopEvent);
        }
    }

    // A command sent to the SD card while it was reading a block. The emulator only flags it when the "SD Card Misuse"
    // exception is on (ExceptionManager), so it always stops (BitMagic #194).
    private void HandleSpiMisuse()
    {
        var command = _emulator.SpiMisuseCommand;
        var message = $"CMD{command} was sent to the SD card while it was reading a block. The card rejects it (R1 $04, " +
            "illegal command) and drops the read. Only CMD12 can stop a read: finish the block and its CRC first, or send CMD12.";

        Logger.LogError(message);

        _serviceManager.ExceptionManager.LastException = "SPI";
        _serviceManager.ExceptionManager.LastExceptionMessage = message;
        this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Exception, message, 0, null, true));
        _emulator.Stepping = true;
    }

    // The CPU isn't set how the next instruction needs, eg it's for a 16 bit accumulator and it's 8 bit. False if it isn't a
    // problem after all, so it can carry on.
    private bool HandleNotAsNeeded()
    {
        if (_emulator.WhyNotAsNeeded(_serviceManager.SourceMapManager) is not { } message)
            return false;

        Logger.LogError(message);

        _serviceManager.ExceptionManager.LastException = "CPU";
        _serviceManager.ExceptionManager.LastExceptionMessage = message;
        this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Exception, message, 0, null, true));
        _emulator.Stepping = true;
        return true;
    }

    private void HandleBeamBreakpointHit()
    {
        var stopEvent = new StoppedEvent(StoppedEvent.ReasonValue.Breakpoint, "Beam Breakpoint hit", 0, null, true);

        stopEvent.HitBreakpointIds = new();

        // where the Frame Control image was clicked, it isn't one of VSCode's so it has no id
        if (_serviceManager.BreakpointManager.ScrubTargetHit())
            _emulator.Stepping = true;

        // need to parse them all incase there are log points, one instruction can pass several
        foreach (var breakpoint in _serviceManager.BreakpointManager.GetBeamBreakpointsHit())
        {
            if (BreakpointActive(breakpoint.BreakpointState))
            {
                if (breakpoint.BreakpointState.Breakpoint.Id.HasValue)
                    stopEvent.HitBreakpointIds.Add(breakpoint.BreakpointState.Breakpoint.Id.Value);

                _emulator.Stepping = true;
            }
        }

        if (_emulator.Stepping)
        {
            this.Protocol.SendEvent(stopEvent);
        }
    }

    // .capturevideo, on the debug loop thread with the emulator stopped for the action
    private void HandleCaptureVideo(CaptureVideoAction capture)
    {
        var recording = _serviceManager.RecordingManager;

        if (recording.WholeSession)
        {
            Logger.LogLine($".capturevideo {capture.Command.ToString().ToLower()} ignored, the whole session is being recorded.");
            return;
        }

        try
        {
            switch (capture.Command)
            {
                case CaptureVideoCommand.Start:
                case CaptureVideoCommand.Call:
                    if (recording.Current != null)
                    {
                        Logger.LogLine($".capturevideo {capture.Command.ToString().ToLower()} ignored, already recording to '{recording.Current.Path}'.");
                        return;
                    }

                    if (capture.Command == CaptureVideoCommand.Call)
                        recording.StartForCall(_emulator, capture.Filename);
                    else
                        recording.Start(_emulator, capture.Filename);
                    return;

                case CaptureVideoCommand.Stop:
                    recording.Stop();
                    return;
            }
        }
        catch (Exception e)
        {
            Logger.LogError($".capturevideo {capture.Command.ToString().ToLower()} failed: {e.Message}");
        }
    }

    private void HandleStackbreakpointHit()
    {
        // the routine a '.capturevideo call' was in has returned. A step over or out can share its stack slot, so check
        // whatever the breakpoint was for.
        _serviceManager.RecordingManager.CallReturned(_emulator);

        if (_emulator.State.StackBreakpointHit == RecordingManager.CallReturn)
        {
            _emulator.Stepping = false;
            return;
        }

        // LoadCheck is the generic file IO check, set for every call in FileIoCalls.
        if (_emulator.State.StackBreakpointHit == DebugConstants.LoadCheck)
        {
            var call = string.IsNullOrEmpty(_pendingFileIoCall) ? "File IO call" : _pendingFileIoCall;
            var detail = _pendingFileIoDetail;
            _pendingFileIoCall = "";
            _pendingFileIoDetail = "";

            if (_emulator.Carry && _emulator.A != 0 && _serviceManager.ExceptionManager.IsSet("FIO"))
            {
                var stopMessage = $"{call} returned error code 0x{_emulator.A:X2} : {BasicErrors.GetErrorString(_emulator.A)} {detail}".TrimEnd();
                Logger.LogError(stopMessage);

                _serviceManager.ExceptionManager.LastException = "FIO";
                _serviceManager.ExceptionManager.LastExceptionMessage = stopMessage;
                this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Exception, stopMessage, 0, null, true));
                _emulator.Stepping = true;
                return;
            }
            _emulator.Stepping = false;
            return;
        }

        if ((_emulator.State.StackBreakpointHit ^ DebugConstants.SystemBreakpoint) == 0) // this is just a debugger breakpoint, so continue
        {
            _emulator.Stepping = false;
        }
        else
        {
            this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Step, "Stepping", 0, null, true));
            _emulator.Stepping = true;
        }
    }

    // Should this be moved to the breakpoint manager??
    private void HandleSourceBreakpointHit()
    {
        // one of the debug mode's, and nothing of the user's at the same place
        if (HandleModeBreakpoint() && (_emulator.Breakpoints[_emulator.Pc] & DebugConstants.Breakpoint) == 0)
            return;

        var (breakpointState, breakpointType) = _serviceManager.BreakpointManager.GetCurrentBreakpoint(_emulator.Pc, _emulator.Memory[0x00], _emulator.Memory[0x01]);

        // stopped for a .exception, which says more than a breakpoint on the same line would
        if (RunDebugActions(breakpointType))
            return;

        if ((breakpointType & DebugConstants.SystemBreakpoint) != 0)
            HandleDebuggerBreakpoint();

        // if this is just a debugger breakpoint or a debug action continue
        if ((breakpointType & (DebugConstants.SystemBreakpoint | DebugConstants.DebugAction)) != 0 &&
            (breakpointType & DebugConstants.Breakpoint) == 0)
            return;

        if (breakpointState == null || BreakpointActive(breakpointState))
        {
            var stopEvent = new StoppedEvent(StoppedEvent.ReasonValue.Breakpoint, "Breakpoint hit", 0, null, true);

            if (breakpointState != null && breakpointState.Breakpoint != null && breakpointState.Breakpoint.Id != null)
            {
                stopEvent.HitBreakpointIds = new List<int>() { breakpointState.Breakpoint.Id.Value };
            }

            this.Protocol.SendEvent(stopEvent);

            _emulator.Stepping = true;
        }
    }

    private bool BreakpointActive(BreakpointState breakpointState)
    {
        if (breakpointState.SourceBreakpoint == null)
            return true;

        var condition = true;
        if (!string.IsNullOrWhiteSpace(breakpointState.SourceBreakpoint.Condition))
        {
            condition = _serviceManager.ExpressionManager.ConditionMet(breakpointState.SourceBreakpoint.Condition);
        }

        if (condition && !string.IsNullOrWhiteSpace(breakpointState.SourceBreakpoint.HitCondition))
        {
            condition = _serviceManager.ExpressionManager.ConditionMet($"{breakpointState.HitCount} {breakpointState.SourceBreakpoint.HitCondition}");
        }

        if (!string.IsNullOrEmpty(breakpointState.SourceBreakpoint.LogMessage))
        {
            if (condition)
            {
                var message = _serviceManager.ExpressionManager.FormatMessage(breakpointState.SourceBreakpoint.LogMessage);
                if (!string.IsNullOrEmpty(message)) // only send actual messages, allows for simpler conditional logpoints
                    Logger.LogLine(message);
            }
            return false;   // dont stop for logpoints
        }
        else if (!condition)
        {
            return false;
        }

        return true;
    }

    private static readonly byte[] InvalidBytes = "\"*+,/:;<=>?[\\]|"u8.ToArray();
    private static bool Contains(byte[] array, byte val) => Array.IndexOf(array, val) >= 0;

    /// <summary>
    /// Runs the directives on the current line: .log, .exception, .debugload and .capturevideo. True if a .exception has
    /// stopped the program.
    /// </summary>
    private bool RunDebugActions(uint breakpointType)
    {
        if ((breakpointType & DebugConstants.DebugAction) == 0)
            return false;

        // look for the action
        var actionId = breakpointType >> DebugConstants.DebugActionShift & DebugConstants.DebugActionMask;

        var action = _serviceManager.DebugActionManager.GetAction(actionId);

        if (action == null)
        {
            Logger.LogLine($"Error: Could not find actionId {actionId}.");
            return false;
        }

        var stepping = _emulator.Stepping;
        var raised = false;

        while (action != null)
        {
            if (action is DebugLoadAction debugLocalAction)
            {
                // the filename is normally from the root of the SD card, but can be relative to the DOS current directory
                var debugableFile = _serviceManager.DebugableFileManager.GetFile_New(debugLocalAction.Filename)
                    ?? _serviceManager.DebugableFileManager.GetFileOnSdCard(_serviceManager.DirectoryTracker.Resolve(debugLocalAction.Filename));
                if (debugableFile != null)
                {
                    Logger.Log($"Loading requested debugger info for '{debugLocalAction.Filename}' at ${debugLocalAction.Address:X4}... ");

                    var actualAddress = AddressFunctions.GetDebuggerAddress(debugLocalAction.Address, _emulator);

                    var breakpoints = debugableFile.FileLoaded(_emulator, actualAddress, _fileState.SecondaryAddress < 2, _serviceManager.SourceMapManager, _serviceManager.DebugableFileManager);
                    Logger.LogLine("Done");
                    WarnIfWrongCpu(debugableFile);

                    foreach (var breakpoint in breakpoints)
                    {
                        Protocol.SendEvent(new BreakpointEvent(BreakpointEvent.ReasonValue.Changed, breakpoint));
                    }
                }
                else
                {
                    Logger.LogLine($"Could not find debugger info for '{debugLocalAction.Filename}'.");
                }
            }
            else if (action is ExceptionAction exception)
            {
                if (_serviceManager.ExceptionManager.IsSet("EXP"))
                {
                    var message = ExceptionManager.CodeException;

                    if (exception.Message != null)
                    {
                        message = _serviceManager.ExpressionManager.FormatMessage(exception.Message);
                        Logger.LogError(message);
                    }

                    _serviceManager.ExceptionManager.LastException = "EXP";
                    _serviceManager.ExceptionManager.LastExceptionMessage = message;
                    this.Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Exception, message, 0, null, true));
                    raised = true;
                }
            }
            else if (action is LogAction log)
            {
                Logger.LogLine(_serviceManager.ExpressionManager.FormatMessage(log.Message));
            }
            else if (action is CaptureVideoAction capture)
            {
                HandleCaptureVideo(capture);
            }

            // every action on the line runs, eg a .debugload and a .capturevideo
            action = action.NextAction;
        }

        _emulator.Stepping = stepping || raised;
        return raised;
    }

    private void HandleDebuggerBreakpoint()
    {
        if (FileIoCalls.TryGetValue(_emulator.Pc, out var fileIoCall) && _serviceManager.ExceptionManager.IsSet("FIO"))
        {
            // inject a stop in the stack so we can hook the return and check for an error.
            // only one call can be pending; nested calls share the managed caller's stack slot, so the last one names the error.
            if (_serviceManager.StackManager.SetBreakpointOnManagedCaller((byte)DebugConstants.LoadCheck) != null)
            {
                _pendingFileIoCall = fileIoCall;
                _pendingFileIoDetail = _emulator.Pc switch
                {
                    KERNEL_Open or KERNEL_Load or KERNEL_Save => $"'{_fileState.Path}'",
                    _ => $"(logical file {_emulator.X})"
                };
            }
        }

        if (_emulator.Pc == KERNEL_SetNam) // setnam
        {
            var filenameAddress = _emulator.X + (_emulator.Y << 8);
            var len = _emulator.A;

            var x = new MemoryWrapper(() => _emulator.Memory.ToArray());
            var filename = x[filenameAddress].FixedString(len);
            _fileState.SetNam = filename;

            // resolve against the DOS current directory, so _fileState.Path is the full path on the SD card
            if (string.IsNullOrWhiteSpace(filename) || filename.All(i => i == 0))
            {
                // set first file.
                var directory = _serviceManager.DirectoryTracker.Refresh();
                var firstFile = _emulator.SdCard!.FileSystem.GetFiles(X16Path.ToSdCardPath(directory)).FirstOrDefault();
                _fileState.Path = firstFile == null ? "" : X16Path.FromSdCardPath(firstFile);
            }
            else
            {
                _fileState.Path = _serviceManager.DirectoryTracker.Resolve(filename);
            }

            _fileState.HeaderAddress = 0;
            _fileState.FileExists = false;
            _fileState.FileTooShort = false;

            var actFilename = X16Path.GetFilename(_fileState.Path);
            var path = X16Path.ToSdCardPath(_fileState.Path);

            if (actFilename.Length == 0 || actFilename.Any(i => i < 0x20 || Contains(InvalidBytes, (byte)i)))
            {
                _fileState.FileExists = false;
            }
            else
            {
                if (_emulator.SdCard!.FileSystem.FileExists(path))
                {
                    // read only: a writable stream would write the directory entry back through DiscUtils' cached
                    // copy, undoing whatever the X16's own DOS has changed since
                    using var data = _emulator.SdCard.FileSystem.OpenFile(path, FileMode.Open, FileAccess.Read);

                    if (data.Length < 2)
                    {
                        // ReadByte returns -1 at the end of the stream, which would produce a garbage header address.
                        _fileState.FileTooShort = true;
                    }
                    else
                    {
                        _fileState.HeaderAddress = data.ReadByte();
                        _fileState.HeaderAddress += data.ReadByte() << 8;
                    }

                    data.Close();
                    _fileState.FileExists = true;
                }
            }

            if (_fileState.FileTooShort)
                Logger.LogLine($"SETNAM called with '{filename}', found '{_fileState.Path}' but it is less than 2 bytes so has no header.");
            else if (_fileState.FileExists)
                Logger.LogLine($"SETNAM called with '{filename}', found '{_fileState.Path}' with header ${_fileState.HeaderAddress:X4}.");
            else
                Logger.LogLine($"SETNAM called with '{filename}', no file found at '{_fileState.Path}'.");

            return;
        }

        if (_emulator.Pc == KERNEL_Load) // load
        {
            if (!_fileState.FileExists)
            {
                Logger.LogLine($"LOAD called but file does not exist.");
                return;
            }

            if (_fileState.FileTooShort)
            {
                Logger.LogLine($"LOAD called but '{_fileState.Path}' is less than 2 bytes, so there is nothing to load. Not clearing breakpoints.");
                return;
            }

            if (_emulator.A != 0) // 1+ is verify, we dont care about that
            {
                Logger.LogLine($"LOAD called but in verify mode.");
                return;
            }

            var sdCardFileLength = _emulator.SdCard!.FileSystem.GetFileLength(X16Path.ToSdCardPath(_fileState.Path));
            var (loadAddress, loadLength, hasHeader) = _fileState.LoadTarget(_emulator.X, _emulator.Y, sdCardFileLength);
            if (_fileState.SecondaryAddress == 0 || _fileState.SecondaryAddress == 2)
                Logger.LogLine($"LOAD called with '{_fileState.Path}' loading to ${loadAddress:X4} (parameters)");
            else
                Logger.LogLine($"LOAD called with '{_fileState.Path}' loading to ${loadAddress:X4} (file header)");

            // the debug mode hears about every load, whether or not it's one of the project's files
            NotifyModeOfLoad(new DebugModeFileLoad(_fileState.Path, AddressFunctions.GetDebuggerAddress(loadAddress, _emulator), loadLength, hasHeader));

            var debugableFile = _serviceManager.DebugableFileManager.GetFileOnSdCard(_fileState.Path);
            if (debugableFile != null)
            {
                Logger.Log($"Loading debugger info for '{_fileState.Path}'... ");

                var actualAddress = AddressFunctions.GetDebuggerAddress(loadAddress, _emulator);

                var breakpoints = debugableFile.FileLoaded(_emulator, actualAddress, hasHeader, _serviceManager.SourceMapManager, _serviceManager.DebugableFileManager);
                Logger.LogLine("Done");
                WarnIfWrongCpu(debugableFile);

                foreach (var breakpoint in breakpoints)
                {
                    Protocol.SendEvent(new BreakpointEvent(BreakpointEvent.ReasonValue.Changed, breakpoint));
                }
            }
            else
            {
                var fileLength = loadLength;

                if (fileLength > 0)
                {
                    int toClear = fileLength;
                    if (loadAddress >= 0xa000 && loadAddress - 0xa000 + fileLength > 0x2000)
                    {
                        Logger.LogLine("Warning: LOAD called into Banked RAM, but the file is too large.");
                        toClear = 0x2000 - (loadAddress - 0xa000);
                    }

                    if (loadAddress >= 0xc000)
                    {
                        Logger.LogLine("Warning: LOAD called into ROM.");
                        toClear = 0;
                    }

                    if (loadAddress < 0xa000 && loadAddress + fileLength > 0x9f00)
                    {
                        Logger.LogLine("Warning: LOAD called into normal RAM, but will load past 0x9f00.");
                        toClear = 0x9f00 - loadAddress;
                    }

                    if (toClear != 0)
                    {
                        Logger.LogLine($"Clearing breakpoints from ${loadAddress:X4} to ${loadAddress + fileLength:X4}. (actual: ${toClear:X4})");
                        _serviceManager.BreakpointManager.ClearBreakpoints(loadAddress, toClear);
                    }
                }
            }

            return;
        }

        if (_emulator.Pc == KERNEL_SetLfs)
        {
            Logger.LogLine($"SETLFS A: {_emulator.A}, X: {_emulator.X}, Y: {_emulator.Y}");
            _fileState.LogicalFile = _emulator.A;
            _fileState.Device = _emulator.X;
            _fileState.SecondaryAddress = _emulator.Y;

            return;
        }
    }

    #endregion

    #region Inspection

    protected override ThreadsResponse HandleThreadsRequest(ThreadsArguments arguments)
        => new ThreadsResponse(new List<Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages.Thread>
            {
                new Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages.Thread()
                {
                    Id = 0,
                    Name = "CX16",
                }
            });

    #endregion

    #region Memory

    protected override ReadMemoryResponse HandleReadMemoryRequest(ReadMemoryArguments arguments)
    {
        var toReturn = new ReadMemoryResponse();

        // Throwing for an unrecognised reference previously took down the whole
        // request-processing loop for the rest of the debug session, not just this one
        // request - report it as fully unreadable instead so it degrades gracefully.
        var data = MemorySpaceResolver.Resolve(arguments.MemoryReference, _emulator, out var recognized);
        if (!recognized)
            Logger.LogError($"Unknown memory reference '{arguments.MemoryReference}' requested via readMemory.");

        toReturn.Address = $"0x{arguments.Offset:X4}";
        var requestEnd = arguments.Count + arguments.Offset ?? 0;
        var unreadCount = 0;
        if (requestEnd > data.Length)
        {
            requestEnd = data.Length;
            unreadCount = arguments.Count - requestEnd;
        }

        toReturn.UnreadableBytes = unreadCount;

        if (arguments.Offset >= 0 && arguments.Offset <= data.Length)
        {
            toReturn.Data = Convert.ToBase64String(data.Slice(arguments.Offset ?? 0, requestEnd - arguments.Offset ?? 0));
        }

        return toReturn;
    }

    protected override WriteMemoryResponse HandleWriteMemoryRequest(WriteMemoryArguments arguments)
    {
        // Was a hand-duplicated switch covering only "main"/"vram"/"sdcard"/"nvram" - silently
        // missing "sdcardblock" and every "rambank_<N>"/"rombank_<N>" bank that
        // HandleReadMemoryRequest and searchMemory already support via this same resolver.
        var data = MemorySpaceResolver.Resolve(arguments.MemoryReference, _emulator, out var recognized);
        if (!recognized)
            Logger.LogError($"Unknown memory reference '{arguments.MemoryReference}' requested via writeMemory.");

        var toReturn = new WriteMemoryResponse();

        if (data.Length == 0)
        {
            toReturn.BytesWritten = 0;
            toReturn.Offset = arguments.Offset;
            return toReturn;
        }

        toReturn.BytesWritten = MemorySpaceResolver.Write(data, arguments.Offset ?? 0, Convert.FromBase64String(arguments.Data));
        _emulator.DisplayChanged(); // it might be VRAM, and the emulator only draws when something has changed
        toReturn.Offset = arguments.Offset;

        return toReturn;
    }

    #endregion

    #region DebugInfo

    protected override StackTraceResponse HandleStackTraceRequest(StackTraceArguments arguments)
    {
        var fromMode = _mode?.StackTrace(arguments);
        if (fromMode != null)
            return fromMode;

        var toReturn = new StackTraceResponse();

        _serviceManager.StackManager.GenerateCallStack();
        toReturn.StackFrames.AddRange(_serviceManager.StackManager.CallStack.Select(i => i.StackFrame));
        return toReturn;
    }

    protected override ScopesResponse HandleScopesRequest(ScopesArguments arguments)
    {
        var fromMode = _mode?.Scopes(arguments);
        if (fromMode != null)
            return fromMode;

        var toReturn = new ScopesResponse();

        var current = _serviceManager.StackManager.CallStack.FirstOrDefault(i => i.StackFrame.Id == arguments.FrameId);

        _serviceManager.VariableManager.SetScope(current);

        var scopes = _serviceManager.ScopeManager.AllScopes;

        toReturn.Scopes.AddRange(scopes);

        return toReturn;
    }

    protected override VariablesResponse HandleVariablesRequest(VariablesArguments arguments)
    {
        var fromMode = _mode?.Variables(arguments);
        if (fromMode != null)
            return fromMode;

        var toReturn = new VariablesResponse();

        var scope = _serviceManager.ScopeManager.GetScope(arguments.VariablesReference);

        if (scope != null)
        {
            toReturn.Variables.AddRange(scope.Variables.Select(i => i.GetVariable()));

            return toReturn;
        }

        var variable = _serviceManager.VariableManager.Get(arguments.VariablesReference);

        if (variable == null)
            return toReturn;

        var children = variable as VariableChildren;
        if (children != null)
        {
            toReturn.Variables.AddRange(children.Children.Select(i => i.GetVariable()));

            return toReturn;
        }

        var index = variable as VariableIndex;
        if (index != null)
        {
            toReturn.Variables.AddRange(index.GetChildren().Skip(arguments.Start ?? 0).Take(arguments.Count ?? int.MaxValue));

            return toReturn;
        }

        return toReturn;
    }

    protected override SetVariableResponse HandleSetVariableRequest(SetVariableArguments arguments)
    {
        var fromMode = _mode?.SetVariable(arguments);
        if (fromMode != null)
            return fromMode;

        static SetVariableResponse ToResponse(Variable v) => new()
        {
            Value = v.Value,
            Type = v.Type,
            VariablesReference = v.VariablesReference,
            NamedVariables = v.NamedVariables,
            IndexedVariables = v.IndexedVariables
        };

        var scope = _serviceManager.ScopeManager.GetScope(arguments.VariablesReference);

        if (scope != null)
        {
            var scopeItem = scope.Variables.FirstOrDefault(i => i.Name == arguments.Name);
            if (scopeItem == null)
                return new SetVariableResponse();

            scopeItem.SetVariable(arguments);
            return ToResponse(scopeItem.GetVariable());
        }

        var variable = _serviceManager.VariableManager.Get(arguments.VariablesReference);

        if (variable is VariableChildren children)
        {
            var child = children.Children.FirstOrDefault(i => i.Name == arguments.Name);
            if (child == null)
                return new SetVariableResponse();

            children.SetVariable(arguments);
            return ToResponse(child.GetVariable());
        }

        if (variable is VariableIndex index)
        {
            index.SetVariable(arguments);
            var updated = index.GetChildren().FirstOrDefault(i => i.Name == arguments.Name);
            return updated == null ? new SetVariableResponse() : ToResponse(updated);
        }

        return new SetVariableResponse();
    }

    protected override EvaluateResponse HandleEvaluateRequest(EvaluateArguments arguments)
    {
        var fromMode = _mode?.Evaluate(arguments);
        if (fromMode != null)
            return fromMode;

        if (arguments.Context == EvaluateArguments.ContextValue.Hover)
        {
            var hover = _debugHover.Evaluate(arguments);
            if (hover != null)
                return hover;

            // no position, or the file has changed: evaluate what's hovered, and show nothing if it can't be
            try
            {
                return new EvaluateResponse { Result = _serviceManager.ExpressionManager.Evaluate(arguments.Expression) };
            }
            catch (Exception e)
            {
                throw new ProtocolException(e.Message);
            }
        }

        return _serviceManager.ExpressionManager.Evaluate(arguments);
    }

    #endregion

    #region Loaded Source

    protected override LoadedSourcesResponse HandleLoadedSourcesRequest(LoadedSourcesArguments arguments)
    {
        var toReturn = new LoadedSourcesResponse();

        toReturn.Sources.AddRange(_serviceManager.IdManager.GetObjects<ISourceFile>(ObjectType.DecompiledData)
            .Where(i => !i.ActualFile)
            .Select(i => new Source
            {
                Name = i.Name,
                Path = i.Path,
                SourceReference = i.ReferenceId,
                Origin = i.Origin.ToString(),
            }));

        return toReturn;
    }

    protected override SourceResponse HandleSourceRequest(SourceArguments arguments)
    {
        var fromMode = _mode?.Source(arguments);
        if (fromMode != null)
            return fromMode;

        var toReturn = new SourceResponse();

        var data = _serviceManager.IdManager.GetObject<ISourceFile>(arguments.SourceReference);

        if (data == null)
            return toReturn;

        data.UpdateContent().GetAwaiter().GetResult(); // will only update if requird.

        toReturn.Content = string.Join(Environment.NewLine, data.Content);
        return toReturn;
    }

    #endregion

    #region Disassemble

    protected override DisassembleResponse HandleDisassembleRequest(DisassembleArguments arguments)
        => _serviceManager.DisassemblerManager.HandleDisassembleRequest(arguments);

    #endregion

    // VERA's flash and JP1, from the project. The flash file is only read: it's saved to veraFlashOutput when the session
    // ends.
    private void LoadVeraFlash()
    {
        _emulator.VeraFlash.Fill(0xff);
        _emulator.VeraFlashJp1 = _debugProject!.VeraJp1;

        if (string.IsNullOrWhiteSpace(_debugProject.VeraFlash))
            return;

        var filename = Path.GetFullPath(_debugProject.VeraFlash, _debugProject.BasePath);
        if (!File.Exists(filename))
        {
            Logger.LogError($"Cannot find VERA's flash '{filename}', so it starts erased.");
            return;
        }

        Logger.LogLine($"Loading VERA's flash from '{filename}'.");
        _emulator.LoadVeraFlash(filename);
    }

    #region Custom X16 Messages

    protected override ResponseBody HandleProtocolRequest(string requestType, object requestArgs) =>
        requestType switch
        {
            "bm_palette" => HandlePaletteRequest(),
            "getLayers" => LayerRequestHandler.HandleRequest(requestArgs as LayerRequestArguments, _emulator),
            "getScreen" => ScreenRequestHandler.HandleRequest(requestArgs as ScreenRequestArguments, _emulator, _serviceManager.RunIfStopped),
            "getMemoryUse" => MemoryUseHandler.HandleRequest(requestArgs as MemoryUseRequestArguments, _emulator),
            "getMemoryValueLocations" => MemoryValueTrackerHandler.HandleRequest(requestArgs as MemoryValueTrackerArguments, _emulator),
            "getHistory" => HistoryRequestHandler.HandleRequest(requestArgs as HistoryRequestArguments, _emulator, _serviceManager.SourceMapManager, _serviceManager.DebugableFileManager),
            //            "SetFunctionBreakpointsRequest" => _serviceManager.BreakpointManager.SetFunctionBreakpointsRequest(requestArgs as SetFunctionBreakpointsArguments),
            "spriteView" => SpriteRequestHandler.HandleRequest(requestArgs as SpriteRequestArguments, _emulator),
            "getCpuProfile" => CpuProfilerRequestHandler.HandleRequest(requestArgs as CpuProfilerArguements, _emulator, _serviceManager.SourceMapManager, _serviceManager.DebugableFileManager),
            "searchMemory" => MemorySearchHandler.HandleRequest(requestArgs as MemorySearchArguments, _emulator),
            "keyboardInput" => KeyboardInputRequestHandler.HandleRequest(requestArgs as KeyboardInputRequestArguments, _emulator),
            "mouseInput" => MouseInputRequestHandler.HandleRequest(requestArgs as MouseInputRequestArguments, _emulator),
            "nmiButton" => NmiButtonRequestHandler.HandleRequest(_emulator),
            "veraJp1" => VeraJp1RequestHandler.HandleRequest(requestArgs as VeraJp1RequestArguments, _emulator),
            "startAudioRecording" => AudioRecordingRequestHandler.HandleStartRequest(requestArgs as StartAudioRecordingRequestArguments, _serviceManager, _debugProject?.BasePath),
            "stopAudioRecording" => AudioRecordingRequestHandler.HandleStopRequest(_serviceManager),
            "startVideoRecording" => VideoRecordingRequestHandler.HandleStartRequest(requestArgs as StartVideoRecordingRequestArguments, _serviceManager),
            "stopVideoRecording" => VideoRecordingRequestHandler.HandleStopRequest(requestArgs as StopVideoRecordingRequestArguments, _serviceManager).GetAwaiter().GetResult(),
            _ => base.HandleProtocolRequest(requestType, requestArgs)
        };

    internal virtual void HandlePaletteRequestAsync(IRequestResponder<PaletteRequestArguments, PaletteRequestResponse> responder)
    {
        responder.SetResponse(HandlePaletteRequest());
    }

    internal virtual void HandleLayerRequestAsync(IRequestResponder<LayerRequestArguments, LayerRequestResponse> responder)
    {
        responder.SetResponse(LayerRequestHandler.HandleRequest(responder.Arguments, _emulator));
    }

    internal virtual void HandleScreenRequestAsync(IRequestResponder<ScreenRequestArguments, ScreenRequestResponse> responder)
    {
        responder.SetResponse(ScreenRequestHandler.HandleRequest(responder.Arguments, _emulator, _serviceManager.RunIfStopped));
    }

    internal virtual void HandleMemoryUseRequestAsync(IRequestResponder<MemoryUseRequestArguments, MemoryUseRequestResponse> responder)
    {
        responder.SetResponse(MemoryUseHandler.HandleRequest(responder.Arguments, _emulator));
    }

    internal virtual void HandleValueTrackerRequestAsync(IRequestResponder<MemoryValueTrackerArguments, MemoryValueTrackerResponse> responder)
    {
        responder.SetResponse(MemoryValueTrackerHandler.HandleRequest(responder.Arguments, _emulator));
    }

    internal virtual void HandleHistoryRequestAsync(IRequestResponder<HistoryRequestArguments, HistoryRequestResponse> responder)
    {
        responder.SetResponse(HistoryRequestHandler.HandleRequest(responder.Arguments, _emulator, _serviceManager.SourceMapManager, _serviceManager.DebugableFileManager));
    }

    internal virtual void HandleMemorySearchRequestAsync(IRequestResponder<MemorySearchArguments, MemorySearchResponse> responder)
    {
        responder.SetResponse(MemorySearchHandler.HandleRequest(responder.Arguments, _emulator));
    }

    // the response is sent once the snapshot's been taken, which can be after the emulator reaches the next instruction.
    // taking one doesn't change the program, so like reading memory an attach-only connection can do it, through the
    // connection that launched the session as that's the one running the emulator.
    internal virtual void HandleTakeSnapshotRequestAsync(IRequestResponder<TakeSnapshotRequestArguments, SnapshotRequestResponse> responder)
    {
        var runWhileStopped = _serviceManager.RunWhileStopped;

        if (runWhileStopped == null || !ServiceManagerFactory.IsSessionActive)
        {
            responder.SetResponse(new SnapshotRequestResponse { Success = false, Error = "No program is running in BitMagic's emulator." });
            return;
        }

        runWhileStopped(() =>
        {
            try
            {
                var entry = _serviceManager.SnapshotManager.Take();
                responder.SetResponse(new SnapshotRequestResponse { Success = true, Snapshot = entry.ToInfo() });
            }
            catch (Exception e)
            {
                Logger.LogError($"Snapshot failed: {e.Message}");
                responder.SetResponse(new SnapshotRequestResponse { Success = false, Error = e.Message });
            }
        });
    }

    private SnapshotRequestResponse HandleSaveSnapshotRequest(SaveSnapshotRequestArguments arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments.Path))
            return new SnapshotRequestResponse { Success = false, Error = "No file to save to." };

        try
        {
            var error = _serviceManager.SnapshotManager.Save(arguments.Id, arguments.Path, arguments.IncludeHistory);

            if (error != null)
                return new SnapshotRequestResponse { Success = false, Error = error };

            Logger.LogLine($"Saved snapshot #{arguments.Id} to {arguments.Path}");
            return new SnapshotRequestResponse { Success = true, Snapshot = _serviceManager.SnapshotManager.Get(arguments.Id)?.ToInfo() };
        }
        catch (Exception e)
        {
            Logger.LogError($"Saving the snapshot failed: {e.Message}");
            return new SnapshotRequestResponse { Success = false, Error = e.Message };
        }
    }

    private SnapshotRequestResponse HandleLoadSnapshotRequest(LoadSnapshotRequestArguments arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments.Path))
            return new SnapshotRequestResponse { Success = false, Error = "No file to load." };

        if (!ServiceManagerFactory.IsSessionActive)
            return new SnapshotRequestResponse { Success = false, Error = "No program is running in BitMagic's emulator." };

        try
        {
            var entry = _serviceManager.SnapshotManager.Load(arguments.Path, out var warning);

            Logger.LogLine($"Loaded snapshot #{entry.Id} {entry.Name} from {arguments.Path}");
            if (warning != null)
                Logger.LogLine(warning);

            return new SnapshotRequestResponse { Success = true, Snapshot = entry.ToInfo(), Warning = warning };
        }
        catch (Exception e)
        {
            Logger.LogError($"Loading the snapshot failed: {e.Message}");
            return new SnapshotRequestResponse { Success = false, Error = e.Message };
        }
    }

    private SnapshotRequestResponse HandleRestoreSnapshotRequest(SnapshotIdRequestArguments arguments)
    {
        if (_attachOnly)
            return new SnapshotRequestResponse { Success = false, Error = "Snapshots can only be restored by the session that launched the program." };

        var entry = _serviceManager.SnapshotManager.Get(arguments.Id);

        if (entry == null)
            return new SnapshotRequestResponse { Success = false, Error = $"Snapshot {arguments.Id} doesn't exist." };

        lock (SyncObject)
        {
            if (!_parked)
                return new SnapshotRequestResponse { Success = false, Running = true, Error = "The emulator needs to be paused to restore a snapshot." };

            RestoreState(entry.State);
            _scrubAnchor = null; // clicking the frame starts again from here
        }

        Logger.LogLine($"Restored snapshot #{entry.Id} {entry.Name}");

        SendRestoredEvents();
        Protocol.SendEvent(new StoppedEvent(StoppedEvent.ReasonValue.Goto, $"Restored snapshot #{entry.Id}", 0, null, true));

        return new SnapshotRequestResponse
        {
            Success = true,
            Snapshot = entry.ToInfo(),
            ModemActive = _emulator.EnableWifi && _emulator.Uart.ZiModem.Connected
        };
    }

    // only call while parked, under the lock
    private void RestoreState(SavedState state)
    {
        _emulator.RestoreState(state);
        _serviceManager.BreakpointManager.RearmVsyncBreakpoint();
        _serviceManager.StackManager.Invalidate();
        _serviceManager.StackManager.StopReason = null;  // the restored state didn't stop on an STP or BRK
        _restored = true;
    }

    // the restored machine is different everywhere, so refresh all of memory rather than work out the changes
    private void SendRestoredEvents()
    {
        Protocol.SendEvent(new MemoryEvent() { MemoryReference = "main", Offset = 0, Count = 0xffff });
        Protocol.SendEvent(new MemoryEvent() { MemoryReference = "vram", Offset = 0, Count = 0x20000 });

        foreach (var i in _serviceManager.IdManager.GetObjects<DecompileReturn>(ObjectType.DecompiledData))
        {
            Protocol.SendEvent(new LoadedSourceEvent()
            {
                Reason = LoadedSourceEvent.ReasonValue.Changed,
                Source = new Source()
                {
                    Name = i.Name,
                    Path = i.Path,
                    Origin = i.Origin.ToString(),
                    SourceReference = i.ReferenceId
                }
            });
        }
    }

    // see BeamScrub.cs. Puts back the anchor, or takes a new one, ready for the client to run to its beam breakpoint.
    // the client sends this as soon as it sees a stop, which can be before the debug loop has parked, so it's run once
    // the emulator is parked rather than refused
    internal virtual void HandleBeamScrubRequestAsync(IRequestResponder<BeamScrubRequestArguments, BeamScrubRequestResponse> responder)
    {
        var arguments = responder.Arguments;

        if (_attachOnly)
        {
            responder.SetResponse(new BeamScrubRequestResponse { Success = false, Error = "Only the session that launched the program can do this." });
            return;
        }

        if (arguments.X is < 0 or >= Emulator.BeamWidth || arguments.Y is < 0 or >= Emulator.BeamHeight)
        {
            responder.SetResponse(new BeamScrubRequestResponse { Success = false, Error = $"Beam position out of range, x must be 0-{Emulator.BeamWidth - 1} and y 0-{Emulator.BeamHeight - 1}." });
            return;
        }

        RunWhileStopped(() =>
        {
            var restored = !arguments.Reset && _scrubAnchor != null;

            if (restored)
            {
                RestoreState(_scrubAnchor!);
                _emulator.RenderReady = false; // the window would show the anchor before the run, it's redrawn at the stop
                _scrubRestored = true;
            }
            else
                _scrubAnchor = _emulator.SaveState();

            if (arguments.X != null && arguments.Y != null)
                _serviceManager.BreakpointManager.SetScrubTarget(arguments.X.Value, arguments.Y.Value);

            Logger.LogLine($"Frame Control: running from {(restored ? "the anchor" : "a new anchor")} at frame {_emulator.Vera.Frame_Count}, beam {_emulator.Vera.Beam_X}, {_emulator.Vera.Beam_Y} to {arguments.X}, {arguments.Y}");

            responder.SetResponse(new BeamScrubRequestResponse { Success = true, Restored = restored });
        });
    }

    internal virtual void HandlCpuProfilerRequestAsync(IRequestResponder<CpuProfilerArguements, CpuProfilerResponse> responder)
    {
        responder.SetResponse(CpuProfilerRequestHandler.HandleRequest(responder.Arguments, _emulator, _serviceManager.SourceMapManager, _serviceManager.DebugableFileManager));
    }

    internal virtual void HandleSpriteRequestAsync(IRequestResponder<SpriteRequestArguments, SpriteRequestResponse> responder)
    {
        responder.SetResponse(SpriteRequestHandler.HandleRequest(responder.Arguments, _emulator));
    }

    internal virtual void HandleKeyboardInputRequestAsync(IRequestResponder<KeyboardInputRequestArguments, KeyboardInputRequestResponse> responder)
    {
        responder.SetResponse(KeyboardInputRequestHandler.HandleRequest(responder.Arguments, _emulator));
    }

    internal virtual void HandleMouseInputRequestAsync(IRequestResponder<MouseInputRequestArguments, MouseInputRequestResponse> responder)
    {
        responder.SetResponse(MouseInputRequestHandler.HandleRequest(responder.Arguments, _emulator));
    }

    internal virtual void HandleStartAudioRecordingRequestAsync(IRequestResponder<StartAudioRecordingRequestArguments, StartAudioRecordingRequestResponse> responder)
    {
        responder.SetResponse(AudioRecordingRequestHandler.HandleStartRequest(responder.Arguments, _serviceManager, _debugProject?.BasePath));
    }

    internal virtual void HandleStopAudioRecordingRequestAsync(IRequestResponder<StopAudioRecordingRequestArguments, StopAudioRecordingRequestResponse> responder)
    {
        responder.SetResponse(AudioRecordingRequestHandler.HandleStopRequest(_serviceManager));
    }
    //protected override DataBreakpointInfoResponse HandleDataBreakpointInfoRequest(DataBreakpointInfoArguments arguments)
    //{
    //    return new DataBreakpointInfoResponse();
    //}

    //protected override SetDataBreakpointsResponse HandleSetDataBreakpointsRequest(SetDataBreakpointsArguments arguments)
    //{
    //    return new SetDataBreakpointsResponse();
    //}

    private PaletteRequestResponse HandlePaletteRequest()
    {
        var toReturn = new PaletteRequestResponse() { DisplayPalette = _emulator.Palette.ToArray() };

        var vramPalette = _emulator.Vera.Vram.Slice(0x1fa00, 256 * 2);
        var palette = new List<VeraPaletteItem>();
        for (var i = 0; i < 256; i++)
        {
            palette.Add(new VeraPaletteItem()
            {
                R = (byte)(vramPalette[i * 2 + 1] & 0x0f),
                G = (byte)((vramPalette[i * 2] & 0xf0) >> 4),
                B = (byte)(vramPalette[i * 2] & 0x0f)
            });
        }
        toReturn.Palette = palette.ToArray();
        return toReturn;
    }

    #endregion
}

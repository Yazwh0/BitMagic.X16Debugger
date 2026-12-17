using BitMagic.Common;
using BitMagic.Compiler;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Debugger.Scopes;
using BitMagic.X16Debugger.Variables;
using BitMagic.X16Emulator;
using System.Drawing;

namespace BitMagic.X16Debugger;

internal static class ServiceManagerFactory
{
    private static ServiceManager? _serviceManager;

    public static void SetServiceManager(ServiceManager serviceManager)
    {
        _serviceManager = serviceManager;
    }

    public static bool Initialized() => _serviceManager != null;

    public static ServiceManager GetSeviceMangager() => _serviceManager ?? throw new Exception("ServiceManager not set in Factory");

    // Whether the owning connection currently has a live launched session (Initialized()
    // alone just means a ServiceManager exists, not that it's in active use).
    public static bool IsSessionActive { get; set; }
}

// Not quite DI, but a place to hold all the managers and initialise in the correct order.
internal class ServiceManager
{
    private readonly Func<EmulatorOptions?, Emulator> _getNewEmulatorInstance;
    private readonly IEmulatorLogger _logger;
    public Emulator Emulator { get; private set; }

    public BreakpointManager BreakpointManager { get; private set; }
    public ScopeManager ScopeManager { get; private set; }
    public SourceMapManager SourceMapManager { get; private set; }
    public VariableManager VariableManager { get; private set; }
    public StackManager StackManager { get; private set; }
    public SnapshotManager SnapshotManager { get; private set; }
    public SpriteManager SpriteManager { get; private set; }
    public PaletteManager PaletteManager { get; private set; }
    public PsgManager PsgManager { get; private set; }
    public DisassemblerManager DisassemblerManager { get; private set; }
    public ExpressionManager ExpressionManager { get; private set; }
    public CodeGeneratorManager CodeGeneratorManager { get; private set; }
    public DebugableFileManager DebugableFileManager { get; private set; }
    public BitmagicBuilder BitmagicBuilder { get; private set; }

    // the last build that succeeded, for the hover; replaced whole, so readers never see a build in progress
    private volatile Hovers.HoverSnapshot? _hoverSnapshot;
    public Hovers.HoverSnapshot? HoverSnapshot { get => _hoverSnapshot; internal set => _hoverSnapshot = value; }
    public ExceptionManager ExceptionManager { get; private set; }
    public DebugActionManager DebugActionManager { get; private set; }
    public IdManager IdManager { get; private set; }
    public X16DirectoryTracker DirectoryTracker { get; private set; }
    public KernalFileState KernalFileState { get; private set; }

    // Held for the duration of any build against this ServiceManager. In server mode the LSP and
    // DAP share one instance, so without this a debug launch can build over the top of an LSP build.
    public SemaphoreSlim BuildLock { get; } = new(1, 1);

    // Shared across connections, so an attach-only connection (eg X16M) can record a session
    // someone else owns.
    private readonly object _audioRecorderLock = new();
    public AudioRecorder? AudioRecorder { get; private set; }

    // Video recording, also shared across connections. Lives as long as this does, so a recording still being written
    // when a session ends carries on.
    public RecordingManager RecordingManager { get; } = new();

    // Set by the connection that launched the session while it's running the emulator, so an attach-only
    // connection can have something done while the emulator's stopped (eg take a snapshot).
    public Action<Action>? RunWhileStopped { get; set; }

    // The same, but only runs the action if the emulator is stopped now, returning false otherwise. The emulator can't
    // carry on until it's done.
    public Func<Action, bool>? RunIfStopped { get; set; }

#pragma warning disable CS8618
    public ServiceManager(Func<EmulatorOptions?, Emulator> GetNewEmulatorInstance, IEmulatorLogger logger)
#pragma warning restore CS8618
    {
        _getNewEmulatorInstance = GetNewEmulatorInstance;
        _logger = logger;
        Reset();
    }

    public Emulator Reset()
    {
        // The recorder reads the emulator's native audio buffer, so it must stop before that's freed.
        StopAudioRecording();
        RecordingManager.Stop(); // takes no more frames; the MP4 is finished in the background, it has its own copies

        var old = Emulator;
        Emulator = _getNewEmulatorInstance(null);

        IdManager = new();
        DebugActionManager = new();

        DebugableFileManager = new(IdManager);
        DirectoryTracker = new(Emulator, _logger);
        KernalFileState = new();

        SourceMapManager = new(Emulator, _logger);
        ScopeManager = new(IdManager);
        ExceptionManager = new(Emulator, IdManager);

        CodeGeneratorManager = new(IdManager);
        DisassemblerManager = new(SourceMapManager, Emulator, IdManager);
        BreakpointManager = new(Emulator, IdManager, DisassemblerManager, DebugableFileManager);
        DebugableFileManager.SetBreakpointManager(BreakpointManager);
        DisassemblerManager.SetBreakpointManager(BreakpointManager);
        StackManager = new(Emulator, IdManager, SourceMapManager, DisassemblerManager, DebugableFileManager);
        SnapshotManager = new(Emulator, StackManager);
        SpriteManager = new(Emulator);
        PaletteManager = new(Emulator);
        PsgManager = new(Emulator);
        VariableManager = new(IdManager, Emulator, ScopeManager, PaletteManager, SpriteManager, StackManager, PsgManager);
        ExpressionManager = new(VariableManager, Emulator);
        BitmagicBuilder = new(DebugableFileManager, CodeGeneratorManager, DebugActionManager, _logger);

        VariableManager.SetExpressionManager(ExpressionManager);
        VariableManager.SetKernalState(DirectoryTracker, KernalFileState);
        BreakpointManager.SetExpressionManager(ExpressionManager);

        try
        {
            old?.Dispose();
        }
        catch (Exception e)
        {
            _logger.LogError($"Error disposing {e}");
        }


        //var colours = Emulator.DebugSpriteColours;

        //var xidx = 1;
        //foreach (var c in GetGradients(0x800000ff, 0x8000ffff, 21))
        //{
        //    colours[xidx++] = c;
        //}
        //foreach (var c in GetGradients(0x8000ffff, 0x8000ff00, 21))
        //{
        //    colours[xidx++] = c;
        //}
        //foreach (var c in GetGradients(0x8000ff00, 0x80ffff00, 21))
        //{
        //    colours[xidx++] = c;
        //}
        //foreach (var c in GetGradients(0x80ffff00, 0x80ff0000, 22))
        //{
        //    colours[xidx++] = c;
        //}
        //foreach (var c in GetGradients(0x80ff0000, 0x80ff00ff, 21))
        //{
        //    colours[xidx++] = c;
        //}
        //foreach (var c in GetGradients(0x80ff00ff, 0x800000ff, 22))
        //{
        //    colours[xidx++] = c;
        //}

        //for (var i = 0; i < 128; i++)
        //{
        //    var c = colours[i];

        //    Console.WriteLine($"0x{c:X8}, ");
        //}

        return Emulator;
    }

    public AudioRecorder StartAudioRecording(string path)
    {
        lock (_audioRecorderLock)
        {
            if (AudioRecorder != null)
                throw new InvalidOperationException($"Already recording audio to '{AudioRecorder.Path}'.");

            AudioRecorder = new AudioRecorder(Emulator, path);
            return AudioRecorder;
        }
    }

    // Returns the stopped recorder (for its stats), or null if nothing was recording.
    public AudioRecorder? StopAudioRecording()
    {
        lock (_audioRecorderLock)
        {
            var recorder = AudioRecorder;
            AudioRecorder = null;
            recorder?.Stop();
            return recorder;
        }
    }

    private static IEnumerable<uint> GetGradients(uint start_val, uint end_val, int steps)
    {
        var start = Color.FromArgb((int)start_val);
        var end = Color.FromArgb((int)end_val);

        int stepA = ((end.A - start.A) / (steps - 1));
        int stepR = ((end.R - start.R) / (steps - 1));
        int stepG = ((end.G - start.G) / (steps - 1));
        int stepB = ((end.B - start.B) / (steps - 1));

        for (int i = 0; i < steps; i++)
        {
            yield return (uint)Color.FromArgb(start.A + (stepA * i),
                                        start.R + (stepR * i),
                                        start.G + (stepG * i),
                                        start.B + (stepB * i)).ToArgb();
        }
    }
}

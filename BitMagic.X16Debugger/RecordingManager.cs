using BitMagic.Common;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json;

namespace BitMagic.X16Debugger;

// Sent when a video recording starts or stops, so the extension can show it.
internal sealed class VideoRecordingEvent : DebugEvent
{
    public VideoRecordingEvent() : base("bm_videoRecording") { }

    [JsonProperty("recording")]
    public bool Recording { get; set; }

    [JsonProperty("path")]
    public string Path { get; set; } = "";

    // sent again once the MP4 has been written, with Error if it failed, some time after recording stops
    [JsonProperty("finished", NullValueHandling = NullValueHandling.Ignore)]
    public bool? Finished { get; set; }

    [JsonProperty("error", NullValueHandling = NullValueHandling.Ignore)]
    public string? Error { get; set; }

    [JsonProperty("seconds", NullValueHandling = NullValueHandling.Ignore)]
    public double? Seconds { get; set; }
}

/// <summary>
/// Video recording for a session: started and stopped by .capturevideo, the launch config's wholeSession, DAP requests
/// and the MCP. One recording at a time. Stopping returns at once; the MP4 is finished in the background and the result
/// is written to the debug console.
/// </summary>
internal sealed class RecordingManager
{
    public const string DefaultPath = "recordings/capture-{n}.mp4";

    // marks the stack slot of a '.capturevideo call', see StartForCall. Uses the read/write bits, like LoadCheck, as
    // it's only ever on the stack. Has the system breakpoint bit, so anything not expecting it carries on.
    public const byte CallReturn = 0b0010_0010;

    private readonly object _lock = new();
    private readonly List<Task> _finishing = new();
    private VideoRecorder? _recorder;
    private int? _callSlot;
    private bool _wholeSession;

    // recording the whole session (record.wholeSession), which .capturevideo leaves alone
    public bool WholeSession
    {
        get
        {
            lock (_lock)
                return _recorder != null && _wholeSession;
        }
    }

    public RecordSettings Settings { get; set; } = new();
    public string BasePath { get; set; } = "";
    public IEmulatorLogger? Logger { get; set; }
    public Action<DebugEvent>? SendEvent { get; set; }

    public VideoRecorder? Current
    {
        get
        {
            lock (_lock)
                return _recorder;
        }
    }

    public VideoRecorder StartWholeSession(Emulator emulator)
    {
        lock (_lock)
        {
            var recorder = Start(emulator);
            _wholeSession = true;
            return recorder;
        }
    }

    public VideoRecorder Start(Emulator emulator, string? path = null, int? scale = null, bool? lossless = null)
    {
        lock (_lock)
        {
            if (_recorder != null)
                throw new InvalidOperationException($"Already recording to '{_recorder.Path}'.");

            var fullPath = ResolvePath(string.IsNullOrWhiteSpace(path) ? Settings.Path : path);
            var directory = System.IO.Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            _recorder = new VideoRecorder(emulator, fullPath, new VideoRecorderOptions
            {
                Scale = scale ?? Settings.Scale,
                Lossless = lossless ?? Settings.Lossless,
                FfmpegPath = string.IsNullOrWhiteSpace(Settings.FfmpegPath) ? null : Settings.FfmpegPath
            });
            _callSlot = null;
            _wholeSession = false;

            Logger?.LogLine($"Recording video to '{fullPath}'.");
            SendEvent?.Invoke(new VideoRecordingEvent { Recording = true, Path = fullPath });
            return _recorder;
        }
    }

    /// <summary>
    /// Stops the recording, if there is one. Frames stop straight away; the returned task completes when the MP4 is
    /// written.
    /// </summary>
    public Task<VideoRecordingResult>? Stop()
    {
        VideoRecorder recorder;

        lock (_lock)
        {
            if (_recorder == null)
                return null;

            recorder = _recorder;
            _recorder = null;
            _callSlot = null;
            _wholeSession = false;
        }

        var completion = recorder.Stop();
        SendEvent?.Invoke(new VideoRecordingEvent { Recording = false, Path = recorder.Path });

        var report = completion.ContinueWith(t => Report(t.Result), TaskScheduler.Default);
        lock (_finishing)
        {
            _finishing.RemoveAll(i => i.IsCompleted);
            _finishing.Add(report);
        }

        return completion;
    }

    /// <summary>
    /// '.capturevideo call': start recording, and stop when the routine whose first instruction this is returns. The
    /// JSR left the stack pointer two below where its RTS takes it, so that's the slot to watch.
    /// </summary>
    public void StartForCall(Emulator emulator, string? path)
    {
        Start(emulator, path);

        var slot = (emulator.StackPointer + 2) & 0xff;
        lock (_lock)
            _callSlot = slot;

        // a step over the JSR may already be waiting on this slot; that fires on the same RTS, and CallReturned is
        // checked for every stack breakpoint, so leave it be
        if (emulator.StackBreakpoints[slot] == 0)
            emulator.StackBreakpoints[slot] = CallReturn;
    }

    /// <summary>A CallReturn stack breakpoint was hit: stop if it's the one for the current recording.</summary>
    public void CallReturned(Emulator emulator)
    {
        lock (_lock)
        {
            if (_callSlot == null || _callSlot != (emulator.StackPointer & 0xff))
                return;
        }

        Stop();
    }

    /// <summary>At the end of a session: stop, and wait a while for the MP4 so it's finished before X16D might exit.</summary>
    public void StopAndWait(TimeSpan timeout)
    {
        Stop();

        Task[] finishing;
        lock (_finishing)
            finishing = _finishing.ToArray();

        if (finishing.Length != 0 && !Task.WaitAll(finishing, timeout))
            Logger?.LogError($"The video recording is still being written after {timeout.TotalSeconds:0}s, it may not be finished.");
    }

    private void Report(VideoRecordingResult result)
    {
        // the session may have ended by now, so there might be no one to tell
        try
        {
            SendEvent?.Invoke(new VideoRecordingEvent { Recording = false, Path = result.Path, Finished = true, Error = result.Success ? null : result.Error, Seconds = result.Seconds });
        }
        catch
        {
        }

        if (!result.Success)
        {
            Logger?.LogError($"Video recording failed: {result.Error}");
            return;
        }

        var repeated = result.RepeatedFrames == 0 ? "" :
            $", {result.RepeatedFrames} repeated as the encoder couldn't keep up (set record.lossless to wait for it)";
        Logger?.LogLine($"Saved video '{result.Path}', {result.Seconds:0.0}s, {result.Frames} frames{repeated}.");
    }

    // relative to the project, with {date} and {n} filled in
    public string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            path = DefaultPath;

        path = path.Replace("{date}", DateTime.Now.ToString("yyyyMMdd-HHmmss"));

        string Full(string p) => System.IO.Path.GetFullPath(p, string.IsNullOrWhiteSpace(BasePath) ? Environment.CurrentDirectory : BasePath);

        if (!path.Contains("{n}"))
            return Full(path);

        for (var n = 1; ; n++)
        {
            var candidate = Full(path.Replace("{n}", n.ToString()));
            // an earlier recording that's still being finished only has its temporary files so far
            if (!File.Exists(candidate) && !File.Exists(candidate + ".video.mkv"))
                return candidate;
        }
    }
}

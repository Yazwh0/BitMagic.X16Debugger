using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace BitMagic.X16Debugger.CustomMessage;

internal class StartVideoRecordingRequest : DebugRequestWithResponse<StartVideoRecordingRequestArguments, StartVideoRecordingRequestResponse>
{
    public StartVideoRecordingRequest() : base("startVideoRecording")
    {
    }
}

internal class StopVideoRecordingRequest : DebugRequestWithResponse<StopVideoRecordingRequestArguments, StopVideoRecordingRequestResponse>
{
    public StopVideoRecordingRequest() : base("stopVideoRecording")
    {
    }
}

// Records the display and audio to an MP4 (see RecordingManager and BitMagic.X16Emulator/VideoRecorder.cs). Like audio
// recording this observes the session rather than controls it, so attach-only connections can use it.
internal static class VideoRecordingRequestHandler
{
    public static StartVideoRecordingRequestResponse HandleStartRequest(StartVideoRecordingRequestArguments? arguments, ServiceManager serviceManager)
    {
        if (!ServiceManagerFactory.IsSessionActive)
            return new StartVideoRecordingRequestResponse { Success = false, Error = "No active debug session." };

        try
        {
            var recorder = serviceManager.RecordingManager.Start(serviceManager.Emulator, arguments?.Path, arguments?.Scale, arguments?.Lossless);
            return new StartVideoRecordingRequestResponse { Success = true, Path = recorder.Path };
        }
        catch (Exception e)
        {
            return new StartVideoRecordingRequestResponse { Success = false, Error = e.Message };
        }
    }

    // Waits for the MP4 to be written unless Wait is false; the extension doesn't, as the result goes to the console.
    public static Task<StopVideoRecordingRequestResponse> HandleStopRequest(StopVideoRecordingRequestArguments? arguments, ServiceManager serviceManager)
    {
        var recorder = serviceManager.RecordingManager.Current;
        var completion = serviceManager.RecordingManager.Stop();

        if (completion == null || recorder == null)
            return Task.FromResult(new StopVideoRecordingRequestResponse { Success = false, Error = "Not recording video." });

        if (arguments?.Wait == false)
            return Task.FromResult(new StopVideoRecordingRequestResponse { Success = true, Path = recorder.Path, Frames = recorder.Frames, Seconds = recorder.Seconds, Finishing = true });

        return completion.WaitAsync(TimeSpan.FromMinutes(5)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
                return new StopVideoRecordingRequestResponse { Success = false, Path = recorder.Path, Error = "The MP4 is taking a long time to write, it's still going.", Finishing = true };

            var result = t.Result;
            return new StopVideoRecordingRequestResponse
            {
                Success = result.Success,
                Error = result.Error,
                Path = result.Path,
                Frames = result.Frames,
                RepeatedFrames = result.RepeatedFrames,
                Seconds = result.Seconds
            };
        }, TaskScheduler.Default);
    }
}

public class StartVideoRecordingRequestArguments : DebugRequestArguments
{
    // MP4 to write, relative to the project. Defaults to the launch config's record.path.
    public string? Path { get; set; }
    public int? Scale { get; set; }
    public bool? Lossless { get; set; }
}

public class StartVideoRecordingRequestResponse : ResponseBody
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? Path { get; set; }
}

public class StopVideoRecordingRequestArguments : DebugRequestArguments
{
    // wait for the MP4 to be written before responding, the default
    public bool? Wait { get; set; }
}

public class StopVideoRecordingRequestResponse : ResponseBody
{
    public bool Success { get; set; }
    public string? Error { get; set; }
    public string? Path { get; set; }
    public long Frames { get; set; }
    public long RepeatedFrames { get; set; }
    public double Seconds { get; set; }

    // the MP4 is still being written, the debug console says when it's done
    public bool Finishing { get; set; }
}

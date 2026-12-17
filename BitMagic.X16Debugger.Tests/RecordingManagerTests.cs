using System.Diagnostics;
using BitMagic.Common;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests;

[TestClass]
public class RecordingManagerTests
{
    private string _folder = "";

    [TestInitialize]
    public void Setup()
    {
        _folder = Path.Combine(Path.GetTempPath(), $"bm_recording_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Directory.Delete(_folder, true);
    }

    private static bool HaveFfmpeg()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("ffmpeg", "-version") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            p!.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    [TestMethod]
    public void Path_Is_Relative_To_The_Project()
    {
        var manager = new RecordingManager { BasePath = _folder };

        Assert.AreEqual(Path.Combine(_folder, "videos", "intro.mp4"), manager.ResolvePath("videos/intro.mp4"));
    }

    // {n} skips files that exist, and recordings still being written, which only have their temporary video so far
    [TestMethod]
    public void Number_Is_The_First_Free()
    {
        var manager = new RecordingManager { BasePath = _folder };
        File.WriteAllText(Path.Combine(_folder, "capture-1.mp4"), "");
        File.WriteAllText(Path.Combine(_folder, "capture-2.mp4.video.mkv"), "");

        Assert.AreEqual(Path.Combine(_folder, "capture-3.mp4"), manager.ResolvePath("capture-{n}.mp4"));
    }

    [TestMethod]
    public void Date_Is_Filled_In()
    {
        var manager = new RecordingManager { BasePath = _folder };

        StringAssert.Matches(Path.GetFileName(manager.ResolvePath("session-{date}.mp4")), new System.Text.RegularExpressions.Regex(@"^session-\d{8}-\d{6}\.mp4$"));
    }

    [TestMethod]
    public void Default_Path()
    {
        var manager = new RecordingManager { BasePath = _folder };

        Assert.AreEqual(Path.Combine(_folder, "recordings", "capture-1.mp4"), manager.ResolvePath(""));
    }

    // $810: jsr $820, stp. $820 loops for about four frames then returns.
    private static readonly byte[] Code =
    [
        0x20, 0x20, 0x08,   // $810 jsr $0820
        0xdb,               // $813 stp
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0xa0, 0x00,         // $820 ldy #0
        0xa2, 0x00,         // $822 ldx #0
        0xca,               // $824 dex
        0xea,               // $825 nop
        0xea,               // $826 nop
        0xd0, 0xfb,         // $827 bne $824
        0x88,               // $829 dey
        0xd0, 0xf6,         // $82a bne $822
        0x60                // $82c rts
    ];

    private static Emulator AtRoutineStart(ServiceManager serviceManager)
    {
        var emulator = serviceManager.Emulator;
        Code.CopyTo(emulator.Memory[0x810..]);
        emulator.Pc = 0x810;
        emulator.Breakpoints[0x820] = DebugConstants.Breakpoint;

        Assert.AreEqual(Emulator.EmulatorResult.Breakpoint, emulator.Emulate());
        Assert.AreEqual(0x820, emulator.Pc);
        emulator.Breakpoints[0x820] = 0;

        return emulator;
    }

    [TestMethod]
    public async Task Call_Records_Until_The_Routine_Returns()
    {
        if (!HaveFfmpeg())
            Assert.Inconclusive("ffmpeg isn't on the PATH.");

        var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
        var manager = serviceManager.RecordingManager;
        manager.BasePath = _folder;
        manager.Settings = new RecordSettings { Scale = 1, Lossless = true };

        var emulator = AtRoutineStart(serviceManager);
        manager.StartForCall(emulator, "call.mp4");

        var slot = (emulator.StackPointer + 2) & 0xff;
        Assert.AreEqual(RecordingManager.CallReturn, emulator.StackBreakpoints[slot]);

        // runs to the rts, which hits the stack breakpoint
        Assert.AreEqual(Emulator.EmulatorResult.Breakpoint, emulator.Emulate());
        Assert.AreEqual(RecordingManager.CallReturn, emulator.State.StackBreakpointHit);
        Assert.AreEqual(0x813, emulator.Pc);

        var recorder = manager.Current!;
        manager.CallReturned(emulator);
        Assert.IsNull(manager.Current, "The recording should have stopped.");

        var result = await recorder.Completion.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.IsTrue(result.Success, result.Error);
        Assert.IsTrue(result.Frames >= 2 && result.Frames <= 6, $"About four frames should be recorded, not {result.Frames}.");
        Assert.IsTrue(File.Exists(Path.Combine(_folder, "call.mp4")));
    }

    // a step over the jsr is already waiting on the slot: it's left alone, and its hit still stops the recording
    [TestMethod]
    public void Call_Shares_A_Slot_With_A_Step()
    {
        if (!HaveFfmpeg())
            Assert.Inconclusive("ffmpeg isn't on the PATH.");

        var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
        var manager = serviceManager.RecordingManager;
        manager.BasePath = _folder;
        manager.Settings = new RecordSettings { Scale = 1 };

        var emulator = AtRoutineStart(serviceManager);
        var slot = (emulator.StackPointer + 2) & 0xff;
        emulator.StackBreakpoints[slot] = 0x01;

        manager.StartForCall(emulator, "step.mp4");
        Assert.AreEqual(0x01, emulator.StackBreakpoints[slot]);

        Assert.AreEqual(Emulator.EmulatorResult.Breakpoint, emulator.Emulate());
        manager.CallReturned(emulator);
        Assert.IsNull(manager.Current);
        manager.StopAndWait(TimeSpan.FromSeconds(30)); // finishes the file in the background
    }

    [TestMethod]
    public void Call_Returned_Elsewhere_Carries_On()
    {
        if (!HaveFfmpeg())
            Assert.Inconclusive("ffmpeg isn't on the PATH.");

        var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
        var manager = serviceManager.RecordingManager;
        manager.BasePath = _folder;

        var emulator = AtRoutineStart(serviceManager);
        manager.StartForCall(emulator, "other.mp4");

        // a stack breakpoint for some other routine, deeper in the stack
        emulator.StackPointer = (ushort)(emulator.StackPointer - 4);
        manager.CallReturned(emulator);

        Assert.IsNotNull(manager.Current, "Only the routine's own return should stop it.");
        manager.StopAndWait(TimeSpan.FromSeconds(30));
        Assert.IsNull(manager.Current);
    }

    [TestMethod]
    public void Whole_Session_Is_Marked()
    {
        if (!HaveFfmpeg())
            Assert.Inconclusive("ffmpeg isn't on the PATH.");

        var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
        var manager = serviceManager.RecordingManager;
        manager.BasePath = _folder;

        manager.StartWholeSession(serviceManager.Emulator);
        Assert.IsTrue(manager.WholeSession);

        Assert.ThrowsException<InvalidOperationException>(() => manager.Start(serviceManager.Emulator, "second.mp4"));

        manager.StopAndWait(TimeSpan.FromSeconds(30));
        Assert.IsFalse(manager.WholeSession);
    }
}

using BitMagic.Common;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.DebugableFiles;

// A file loaded somewhere other than where it was compiled for gets a warning, and its debug info goes where it's loaded.
// The warning is against where it was compiled for, which loading it doesn't change (BitMagic #132).
[TestClass]
public class SourceMapRelocateTests
{
    private sealed class RecordingLogger : IEmulatorLogger
    {
        public List<string> Lines { get; } = new();
        public void Log(string message) { }
        public void LogLine(string message) { if (message != "") Lines.Add(message); }
        public void LogError(string message) { }
        public void LogError(string message, ISourceFile source, int lineNumber) { }
    }

    private static (SourceMapManager Manager, RecordingLogger Logger, Cc65BinaryFile File, Emulator Emulator) Create()
    {
        var emulator = new Emulator();
        var logger = new RecordingLogger();
        var file = new Cc65BinaryFile("DATA.BIN", 0x0837, 4) { Data = new byte[4] };
        return (new SourceMapManager(emulator, logger), logger, file, emulator);
    }

    [TestMethod]
    public void WhereCompiled_NoWarning()
    {
        var (manager, logger, file, emulator) = Create();
        using var _ = emulator;

        manager.ConstructNewSourceMap(file, false, 0x0837);

        Assert.AreEqual(0, logger.Lines.Count);
        Assert.AreEqual(0x0837, file.BaseAddress);
    }

    [TestMethod]
    public void Elsewhere_WarnsEachTime()
    {
        var (manager, logger, file, emulator) = Create();
        using var _ = emulator;

        manager.ConstructNewSourceMap(file, false, 0x6000);
        manager.ConstructNewSourceMap(file, false, 0x6000);

        Assert.AreEqual(2, logger.Lines.Count);
        StringAssert.Contains(logger.Lines[1], "Expected 0x000837, Actual 0x006000");
        Assert.AreEqual(0x6000, file.BaseAddress);
        Assert.AreEqual(0x0837, file.CompiledAddress);
    }

    [TestMethod]
    public void BackWhereCompiled_NoWarning()
    {
        var (manager, logger, file, emulator) = Create();
        using var _ = emulator;

        manager.ConstructNewSourceMap(file, false, 0x6000);
        manager.ConstructNewSourceMap(file, false, 0x0837);

        Assert.AreEqual(1, logger.Lines.Count);
        Assert.AreEqual(0x0837, file.BaseAddress);
    }
}

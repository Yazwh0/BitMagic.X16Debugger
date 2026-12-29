using BitMagic.Compiler.Exceptions;
using BitMagic.Cpu;
using BitMagic.X16Debugger.Builder;
using BitMagic.X16Debugger.Extensions;
using BitMagic.X16Debugger.LSP;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.DebugableFiles;

// The project's "machine" and "cpu" are what everything's built for, and a file can have a "cpu" of its own
[TestClass]
public class ProjectTargetTests
{
    private string _folder = "";
    private readonly FakeEmulatorLogger _logger = new();
    private readonly ServiceManager _serviceManager;

    public ProjectTargetTests() => _serviceManager = new(_ => new Emulator(), _logger);

    [TestInitialize]
    public void Setup()
    {
        _folder = Path.Combine(Path.GetTempPath(), "BitMagicTargetTest" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, true);

    private void Write(string name, string content) => File.WriteAllText(Path.Combine(_folder, name), content);

    private async Task Build(string json)
    {
        Write("project.json", json);
        await Build(X16DebugProject.Load(Path.Combine(_folder, "project.json"), _folder));
    }

    private async Task Build(X16DebugProject project)
    {
        var projectService = new ProjectService();
        projectService.SetProject(project, _folder);
        await new ProjectBuilder(projectService, _serviceManager, _logger).Build();
    }

    private async Task<string> BuildError(string json)
    {
        try
        {
            await Build(json);
        }
        catch (CompilerException e)
        {
            return e.Message;
        }

        Assert.Fail("It built.");
        return "";
    }

    private string CpuOf(string output) => _serviceManager.DebugableFileManager.GetFile_New(output)!.CompileState!.Cpu.Name;

    // the template engine has to know too: it's what decides 'xba' is code and not C#
    [TestMethod]
    public async Task TheProjectsCpu_ReachesTheSource()
    {
        Write("main.bmasm", "    xba\n    lda.l VERA:CTRL\n");
        await Build("{ \"source\": \"main.bmasm\", \"cpu\": \"WDC65c816\" }");
        Assert.AreEqual("WDC65c816", CpuOf("MAIN.PRG"));
    }

    // the C# isn't in what's compiled, so its lines aren't the ones in the file
    [TestMethod]
    public async Task Warnings_AreOnTheLineInTheFile()
    {
        Write("main.bmasm", "    var size = 16;\n\n    for (var i = 0; i < 3; i++)\n    {\n    nop\n    }\n    jsr wide\n    stp\n.proc wide a16\n    rts\n.endproc\n");
        await Build("{ \"source\": \"main.bmasm\", \"cpu\": \"WDC65c816\" }");

        var warning = _logger.Lines.First(i => i.Contains("'wide' needs A to be 16 bit"));
        StringAssert.Contains(warning, "On line 7 in file 'main.bmasm'.");
    }

    [TestMethod]
    public async Task WithoutACpu_ItsTheMachines()
    {
        Write("main.bmasm", "    stz VERA:CTRL\n");
        await Build("{ \"source\": \"main.bmasm\", \"machine\": \"CommanderX16R42\" }");
        Assert.AreEqual("WDC65c02", CpuOf("MAIN.PRG"));
    }

    [TestMethod]
    public async Task TheSourceCantDisagreeWithTheProject()
    {
        Write("main.bmasm", ".cpu WDC65c816\n    rep #$20\n");
        StringAssert.Contains(await BuildError("{ \"source\": \"main.bmasm\" }"), "Put \"cpu\": \"WDC65c816\" in the project file.");
    }

    [TestMethod]
    public async Task AFileOnItsOwn_SaysItself()
    {
        Write("main.bmasm", ".machine CommanderX16\n.cpu WDC65c816\n    xba\n");
        await Build(new X16DebugProject { SourceOnly = true, Source = "main.bmasm", BasePath = _folder });
        Assert.AreEqual("WDC65c816", CpuOf("MAIN.PRG"));
    }

    [TestMethod]
    [DataRow("\"machine\": \"C64\"", "Unknown machine 'C64'")]
    [DataRow("\"cpu\": \"Z80\"", "Unknown CPU 'Z80'")]
    public async Task AnUnknownName_SaysSo(string setting, string expected)
    {
        Write("main.bmasm", "    nop\n");
        StringAssert.Contains(await BuildError($"{{ \"source\": \"main.bmasm\", {setting} }}"), expected);
    }

    [TestMethod]
    public async Task AFileForMoreThanOneCpu()
    {
        Write("loader.bmasm", "    lda #1\n    stz $30\n    stp\n");
        await Build("{ \"files\": [ { \"type\": \"bitmagic\", \"filename\": \"loader.bmasm\", \"cpu\": [ \"WDC65c02\", \"WDC65c816\" ] } ] }");
        Assert.AreEqual("WDC65c02/WDC65c816", CpuOf("LOADER.PRG"));

        foreach (var cpu in CpuFactory.All.Take(2))
            Assert.IsNull(_serviceManager.DebugableFileManager.GetFile_New("LOADER.PRG")!.CompileState!.WhyNotOn(cpu));
    }

    // a loader that picks one of two programs by the CPU it finds
    [TestMethod]
    public async Task FilesForDifferentCpus()
    {
        Write("loader.bmasm", "    lda #1\n    stz $30\n    stp\n");
        Write("main02.bmasm", "    lda #2\n    rmb0 $30\n    stp\n");
        Write("main816.bmasm", "    rep #$20\n    lda #$1234\n    stp\n");

        await Build("""
            {
              "files": [
                { "type": "bitmagic", "filename": "loader.bmasm" },
                { "type": "bitmagic", "filename": "main02.bmasm", "cpu": "WDC65c02" },
                { "type": "bitmagic", "filename": "main816.bmasm", "cpu": "WDC65c816" }
              ]
            }
            """);

        Assert.AreEqual("WDC65c02", CpuOf("LOADER.PRG"));
        Assert.AreEqual("WDC65c816", CpuOf("MAIN816.PRG"));

        string? WhyNot(string output, string cpu) => _serviceManager.DebugableFileManager.GetFile_New(output)!.CompileState!.WhyNotOn(CpuFactory.GetCpu(cpu));

        Assert.IsNull(WhyNot("LOADER.PRG", "WDC65c02"));
        Assert.IsNull(WhyNot("LOADER.PRG", "WDC65c816"));
        Assert.IsNull(WhyNot("MAIN02.PRG", "WDC65c02"));
        Assert.IsNull(WhyNot("MAIN816.PRG", "WDC65c816"));
        Assert.AreEqual("it's for the WDC65c02, and the machine has a WDC65c816, which doesn't have 'rmb0 $30'", WhyNot("MAIN02.PRG", "WDC65c816"));
        Assert.AreEqual("it's for the WDC65c816, and the machine has a WDC65c02, which doesn't have 'rep #$20'", WhyNot("MAIN816.PRG", "WDC65c02"));
    }
}

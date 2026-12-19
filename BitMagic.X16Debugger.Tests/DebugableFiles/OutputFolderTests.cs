using BitMagic.X16Debugger.Builder;
using BitMagic.X16Debugger.LSP;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.DebugableFiles;

// The project's outputFolder is made before anything builds, as template code can write its own files there,
// eg a data file made while building. It isn't usually in git, so a fresh clone won't have it.
[TestClass]
public class OutputFolderTests
{
    private string _folder = "";

    [TestInitialize]
    public void Setup()
    {
        _folder = Path.Combine(Path.GetTempPath(), "BitMagicOutputFolderTest" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, true);

    private async Task Build(string outputFolder)
    {
        var serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());

        var projectService = new ProjectService();
        projectService.SetProject(new X16DebugProject
        {
            BasePath = _folder,
            OutputFolder = outputFolder,
            Files = [new BitmagicInputFile { Type = "bitmagic", Filename = "main.bmasm" }]
        }, _folder);

        await new ProjectBuilder(projectService, serviceManager, new FakeEmulatorLogger()).Build();
    }

    // template code that writes to the output folder, as eg a packer does with its data file
    private void WriteSource(string dataFile) =>
        File.WriteAllText(Path.Combine(_folder, "main.bmasm"),
            $"using System.IO;\n" +
            $"File.WriteAllText(@\"{dataFile}\", \"data\");\n" +
            $".machine CommanderX16R40\n    stp\n");

    [TestMethod]
    public async Task Relative_MadeBeforeTemplateRuns()
    {
        var data = Path.Combine(_folder, "app", "DATA.BIN");
        WriteSource(data);

        await Build("app");

        Assert.IsTrue(File.Exists(data));
        Assert.IsTrue(File.Exists(Path.Combine(_folder, "app", "MAIN.PRG")));
    }

    [TestMethod]
    public async Task Rooted_MadeBeforeTemplateRuns()
    {
        var output = Path.Combine(_folder, "elsewhere", "out");
        var data = Path.Combine(output, "DATA.BIN");
        WriteSource(data);

        await Build(output);

        Assert.IsTrue(File.Exists(data));
        Assert.IsTrue(File.Exists(Path.Combine(output, "MAIN.PRG")));
    }
}

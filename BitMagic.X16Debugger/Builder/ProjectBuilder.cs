using BitMagic.Common;
using BitMagic.Compiler;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Debugger.Hovers;
using BitMagic.X16Debugger.LSP;
using BitMagic.X16Emulator;
using BitMagic.TemplateEngine.Compiler;

namespace BitMagic.X16Debugger.Builder;

// Entry point for building a project with no DAP session and no emulator to hand off to
// (the --buildOnly CLI path). Owns a throwaway ServiceManager/Emulator purely because
// ProjectBuilder needs one; nothing here is run.
public static class ProjectBuilderFactory
{
    // Returns false (and has already logged the error) for a compile/template failure.
    // Anything else (bad project JSON, missing files, a genuine bug) propagates as an
    // exception for the caller to report - there's no DAP session to funnel it through.
    public static bool TryBuild(X16DebugProject project, string workspaceFolder, IEmulatorLogger Logger, out string autobootFile)
    {
        var serviceManager = new ServiceManager((o) => new Emulator(), Logger);

        return ProjectBuildRunner.TryBuild(project, workspaceFolder, serviceManager, Logger, out autobootFile);
    }

    /// <summary>
    /// Builds the project, as <see cref="TryBuild"/>, and returns what each BitMagic file built to: its compile
    /// state, the source the template engine made from it, and where each line of that came from. For tools that
    /// work from a build, eg exporting a library to ca65. Null for a compile or template failure, already logged.
    /// </summary>
    public static Hovers.HoverSnapshot? TryBuildUnits(X16DebugProject project, string workspaceFolder, IEmulatorLogger Logger)
    {
        var serviceManager = new ServiceManager((o) => new Emulator(), Logger);

        return ProjectBuildRunner.TryBuild(project, workspaceFolder, serviceManager, Logger, out _) ? serviceManager.HoverSnapshot : null;
    }
}

internal class ProjectBuilder(ProjectService projectService, ServiceManager serviceManager, IEmulatorLogger Logger)
{
    public async Task Build()
    {
        var project = projectService.Project ?? throw new Exception("No project set");

        serviceManager.ExpressionManager.ClearStates();

        // made now, as template code can write its own files there while it builds
        var outputFolder = OutputFolderPath(project);
        if (outputFolder != null)
            Directory.CreateDirectory(outputFolder);

        var hoverUnits = new List<HoverUnit>();

        // every file built, so two with the same name or output file are caught
        var names = new BuildNames(project.BasePath);

        if (project.Files != null)
        {
            foreach (var i in project.Files)
            {
                if (i is BitmagicInputFile bitmagicFile)
                {
                    var (result, state) = await serviceManager.BitmagicBuilder.Build(bitmagicFile.Filename, project.BasePath, project.CompileOptions, project.GetTarget(bitmagicFile), bitmagicFile.OutputFilename, names);
                    hoverUnits.Add(HoverUnitFor(bitmagicFile.Filename, project.BasePath, state));

                    if (result != null)
                    {
                        serviceManager.ExpressionManager.AddState(state);

                        var prg = result.Source as IBinaryFile ?? throw new Exception("result is not a IBinaryFile!");

                        if (project.AutobootRun && string.IsNullOrWhiteSpace(project.AutobootFile))
                        {
                            project.AutobootFile = AutobootPath(prg);
                        }
                    }
                }
                else if (i is Cc65InputFile cc65File)
                {
                    var state = Cc65BinaryFileFactory.BuildAndAdd(cc65File, serviceManager, project.BasePath, Logger);
                    serviceManager.ExpressionManager.AddState(state);
                }

                // write files after each step incase there is a pre-requisite.
                WriteOutputFiles(project);
            }
        }

        if (!string.IsNullOrWhiteSpace(project.Source))
        {
            var (result, state) = await serviceManager.BitmagicBuilder.Build(project.Source, project.BasePath, project.CompileOptions, project.GetTarget(), names: names);
            hoverUnits.Add(HoverUnitFor(project.Source, project.BasePath, state));

            if (result != null)
            {
                serviceManager.ExpressionManager.AddState(state);

                var prg = result.Source as IBinaryFile ?? throw new Exception("result is not a IBinaryFile!");

                if (project.AutobootRun && string.IsNullOrWhiteSpace(project.AutobootFile))
                {
                    project.AutobootFile = AutobootPath(prg);
                }
            }
            else
            {
                Logger.LogLine("Build didn't result in a result.");
            }

            WriteOutputFiles(project);
        }

        // only now the whole build has worked
        serviceManager.HoverSnapshot = new HoverSnapshot(hoverUnits);
    }

    // a built BitMagic file and, if it went through the template engine, what was compiled
    private HoverUnit HoverUnitFor(string filename, string basePath, CompileState state)
    {
        var source = Path.GetFullPath(Path.Combine(basePath, filename)).FixFilename();
        var generated = serviceManager.CodeGeneratorManager.TryGetTemplate(source);

        return new HoverUnit(source, state, generated);
    }

    // The file's path on the SD card, including any folder (eg 'BIN/GAME.PRG'), as CMDR-DOS LOADs a path like that.
    // The name alone would miss a file in a folder.
    internal static string AutobootPath(IBinaryFile file) => file.Path.Replace('\\', '/');

    // the project's outputFolder as a full path, or null if there isn't one. A relative one is from the workspace folder.
    private string? OutputFolderPath(X16DebugProject project)
    {
        if (string.IsNullOrWhiteSpace(project.OutputFolder))
            return null;

        return Path.GetFullPath(Path.Combine(projectService.WorkspaceFolder ?? "", project.OutputFolder));
    }

    private void WriteOutputFiles(X16DebugProject project)
    {
        var outputFolder = OutputFolderPath(project);
        if (outputFolder == null)
            return;

        foreach (var f in serviceManager.DebugableFileManager.GetBitMagicFilesToWrite().Where(i => !i.Written))
        {
            var path = Path.GetFullPath(Path.Combine(outputFolder, f.Path));

            Logger.Log($"Writing to '{path}'... ");
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            File.WriteAllBytes(path, f.Data.ToArray());
            Logger.LogLine("Done.");
            f.SetWritten();
            serviceManager.DebugableFileManager.SetHostFile(f.Path, path);
        }
    }
}


using CommandLine;

namespace JsonSchemaGenerator;

internal class Options
{
    [Option("output", Required = false, HelpText = "File to write the schema to. Defaults to debugProject.schema.json in the VSC extension.")]
    public string Output { get; set; } = "";

    [Option("grammar", Required = false, HelpText = "The bmasm grammar to update. Defaults to syntaxes/bmasm.tmLanguage.json in the VSC extension, unless output is set.")]
    public string Grammar { get; set; } = "";
}

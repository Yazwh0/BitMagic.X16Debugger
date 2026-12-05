using CommandLine;

namespace JsonSchemaGenerator;

internal class Options
{
    [Option("output", Required = false, HelpText = "File to write the schema to. Defaults to debugProject.schema.json in the VSC extension.")]
    public string Output { get; set; } = "";
}

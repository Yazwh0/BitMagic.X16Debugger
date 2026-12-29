using CommandLine;
using JsonSchemaGenerator;

Console.WriteLine("BitMagic - Debug Project Schema Generator");

ParserResult<Options>? argumentsResult;
try
{
    argumentsResult = Parser.Default.ParseArguments<Options>(args);
}
catch (Exception ex)
{
    Console.WriteLine("Error processing arguments:");
    Console.WriteLine(ex.Message);
    return 1;
}

if (argumentsResult?.Value is not { } options)
    return 1;

var schema = ProjectSchema.Generate();

var filename = Path.GetFullPath(string.IsNullOrWhiteSpace(options.Output) ? ProjectSchema.DefaultOutput() : options.Output);

Console.WriteLine($"Writing to : {filename}");
File.WriteAllText(filename, schema.ToString() + Environment.NewLine);

var grammar = !string.IsNullOrWhiteSpace(options.Grammar) ? options.Grammar : string.IsNullOrWhiteSpace(options.Output) ? BmasmGrammar.DefaultFile() : null;
if (grammar != null)
{
    grammar = Path.GetFullPath(grammar);
    Console.WriteLine($"Updating : {grammar}");
    File.WriteAllText(grammar, BmasmGrammar.Update(File.ReadAllText(grammar)));
}

Console.WriteLine("Done.");

return 0;

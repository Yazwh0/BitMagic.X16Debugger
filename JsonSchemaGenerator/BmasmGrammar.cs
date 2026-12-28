using BitMagic.Cpu;
using BitMagic.Machines;
using System.Text.RegularExpressions;

namespace JsonSchemaGenerator;

/// <summary>
/// The parts of the extension's bmasm grammar that come from the CPUs, so a new one's opcodes and settings are coloured
/// without anyone having to list them. Each is the match after a comment that starts "Written by JsonSchemaGenerator".
/// </summary>
internal static class BmasmGrammar
{
    public static string DefaultFile() => Path.Combine(ProjectSchema.ExtensionFolder(), "syntaxes", "bmasm.tmLanguage.json");

    public static string Update(string grammar)
    {
        // the grammar has the X16's own CPU by hand, as those are coloured anywhere on a line
        var own = Target.Default.Cpu.OpCodes;
        var opCodes = Words(CpuFactory.All.SelectMany(i => i.OpCodes.Keys).Where(i => !own.ContainsKey(i)));
        var settings = Words(CpuFactory.All.SelectMany(i => i.Settings).SelectMany(i => i.Values).Select(i => i.Word));

        grammar = Set(grammar, "opcodes", $@"(?:^|(?<=""))\s*(?:\.:\s*)?((?i:{opCodes})(?:\.(?i:[bwl]))?)(?=\s|;|$)(?!\s*(?:[-+*/%|&^]|<<|>>)?=)");
        grammar = Set(grammar, "settings", $@"(?<!\w)\.(?i:{settings})\b");
        grammar = Set(grammar, "proc", $@"([\.\!](?i:proc))\s+(?:(public|private)\s+)?([_[:alpha:]][_[:alnum:]]*)((?:\s+(?i:{settings}|any|returns)\b)+)");

        return grammar;
    }

    private static string Words(IEnumerable<string> words) => string.Join('|', words.Distinct().OrderBy(i => i, StringComparer.Ordinal).Select(Regex.Escape));

    private static string Set(string grammar, string name, string match)
    {
        var found = new Regex($@"(?<=""comment"": ""Written by JsonSchemaGenerator, {name}:[^\n]*\n(?:\s*""name"":[^\n]*\n)?\s*""match"": "")[^\n]*?(?="",?\r?\n)");
        if (found.Matches(grammar).Count != 1)
            throw new Exception($"The grammar should have one match written for '{name}'.");

        return found.Replace(grammar, _ => match.Replace(@"\", @"\\").Replace("\"", "\\\""));
    }
}

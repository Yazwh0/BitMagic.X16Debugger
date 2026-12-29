using BitMagic.Common;
using BitMagic.Compiler;
using CompilerVariables = BitMagic.Compiler.Variables;

namespace BitMagic.X16Debugger.Hovers;

/// <summary>What a name is, for colouring. The names are the LSP's standard token types.</summary>
public static class BmasmTokenTypes
{
    public const string Namespace = "namespace";
    public const string Struct = "struct";
    public const string Variable = "variable";
    public const string Property = "property";
    public const string Function = "function";
    public const string Label = "label";

    // not a standard one, the extension gives it the same colour as the grammar's opcodes
    public const string OpCode = "opcode";

    public static readonly string[] All = { Namespace, Struct, Variable, Property, Function, Label, OpCode };

    // modifiers
    public const string Readonly = "readonly";
    public static readonly string[] Modifiers = { Readonly };
}

/// <summary>One coloured name, or part of a path like player:frame.</summary>
public readonly record struct BmasmToken(int Line, int Start, int Length, string Type, bool Readonly);

/// <summary>
/// Finds the names on the lines of a source file and says what each is, from the last good build: structs, struct
/// instances and fields, procedures, labels, constants and variables. And the opcodes: the grammar only knows the
/// 65C02's, but the build knows what each line is on the CPU it's for. Lines that aren't in the build, or that the
/// template engine changed (C#, or a line with @(...) in it), are left to the TextMate grammar.
/// </summary>
public static class SemanticTokenScanner
{
    public static List<BmasmToken> Scan(IReadOnlyList<string> lines, string path, HoverSnapshot snapshot)
    {
        var toReturn = new List<BmasmToken>();

        // one lookup a name and procedure: names repeat a lot, and a lookup that fails walks the whole tree
        var cache = new Dictionary<(CompilerVariables, string), IAsmVariable?>();

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var found = snapshot.Find(path, i);
            if (found == null)
                continue;

            var (unit, compiledLine) = found.Value;

            // the template engine can change the rest of the line, but not the opcode
            if (unit.Output(compiledLine) is Line code && OpCode(line, code.OpCode.Code) is (int opCodeStart, int opCodeLength))
                toReturn.Add(new BmasmToken(i, opCodeStart, opCodeLength, BmasmTokenTypes.OpCode, false));

            var compiledText = unit.CompiledText(compiledLine);
            if (compiledText != null && Normalise(compiledText) != Normalise(line))
                continue;

            var procedure = unit.State.ProcedureAt(compiledLine);
            if (procedure == null)
                continue;

            lock (unit)
            {
                foreach (var (name, start) in Names(line))
                    AddTokens(toReturn, i, name, start, procedure.Variables, cache);
            }
        }

        return toReturn;
    }

    // Where the opcode is on a line, if it's the first thing on it, with its size if it has one (lda.w).
    private static (int Start, int Length)? OpCode(string line, string code)
    {
        var start = 0;
        while (start < line.Length && (char.IsWhiteSpace(line[start]) || line[start] is '.' or ':')) // '.:' can be before it
            start++;

        var end = start;
        while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '.'))
            end++;

        return line[start..end].Split('.')[0].Equals(code, StringComparison.OrdinalIgnoreCase) ? (start, end - start) : null;
    }

    // A name, or each part of a path: player:frame is the instance then the field, game:player:frame starts with
    // the procedure. A part that isn't a name of its own (a scope) is a namespace if more follows.
    private static void AddTokens(List<BmasmToken> tokens, int line, string name, int start, CompilerVariables variables,
        Dictionary<(CompilerVariables, string), IAsmVariable?> cache)
    {
        var parts = name.Split(':');
        var offset = 0;
        var prefix = "";

        for (var p = 0; p < parts.Length; p++)
        {
            var part = parts[p];
            prefix = p == 0 ? part : $"{prefix}:{part}";

            // App::counter: an empty part between the colons
            if (part.Length != 0)
            {
                var variable = Lookup(prefix, variables, cache);

                if (variable != null && Classify(variable) is (string type, bool isReadonly))
                    tokens.Add(new BmasmToken(line, start + offset, part.Length, type, isReadonly));
                else if (variable == null && p < parts.Length - 1)
                    tokens.Add(new BmasmToken(line, start + offset, part.Length, BmasmTokenTypes.Namespace, false));
            }

            offset += part.Length + 1;
        }
    }

    private static IAsmVariable? Lookup(string name, CompilerVariables variables, Dictionary<(CompilerVariables, string), IAsmVariable?> cache)
    {
        if (cache.TryGetValue((variables, name), out var cached))
            return cached;

        IAsmVariable? result = null;
        try
        {
            if (!variables.TryGetValueIgnoringVisibility(name, null!, out result))
                result = null;
        }
        catch (Exception)
        {
            // ambiguous: say nothing about it
            result = null;
        }

        cache[(variables, name)] = result;
        return result;
    }

    public static (string Type, bool Readonly)? Classify(IAsmVariable variable)
    {
        if (variable is DebuggerVariable)
            return null;

        var asm = variable as AsmVariable;

        if (asm is { StructType: true })
            return (BmasmTokenTypes.Struct, false);

        if (asm is { StructField: true })
            return (BmasmTokenTypes.Property, false);

        if (asm is { StructOffset: true })
            return (BmasmTokenTypes.Property, true);

        return variable.VariableDataType switch
        {
            VariableDataType.ProcStart when asm?.IsLabel != true => (BmasmTokenTypes.Function, false),
            VariableDataType.ProcEnd => (BmasmTokenTypes.Label, false),
            VariableDataType.LabelPointer => (BmasmTokenTypes.Label, false),
            VariableDataType.SegmentStart => (BmasmTokenTypes.Namespace, false),
            VariableDataType.Constant => (BmasmTokenTypes.Variable, true),
            _ when asm is { OperandLabel: true } => (BmasmTokenTypes.Label, false),
            _ => (BmasmTokenTypes.Variable, false)
        };
    }

    /// <summary>
    /// The names on a line of bmasm, with their columns: words of letters, digits, '_' and ':' that start with a letter
    /// or '_'. Not the opcode, a directive, a number, anything in a string or a comment, or a register after a comma.
    /// A label's own name (.loop:) is included.
    /// </summary>
    public static IEnumerable<(string Name, int Start)> Names(string line)
    {
        var i = 0;

        // skip the indent
        while (i < line.Length && char.IsWhiteSpace(line[i]))
            i++;

        // .: on an opcode, then the opcode
        if (i + 1 < line.Length && line[i] == '.' && line[i + 1] == ':')
        {
            i += 2;
            while (i < line.Length && char.IsWhiteSpace(line[i]))
                i++;
        }

        // the opcode isn't a name
        if (i < line.Length && line[i] != '.' && IsNameStart(line[i]))
        {
            while (i < line.Length && !char.IsWhiteSpace(line[i]))
                i++;
        }

        var previous = ' ';
        while (i < line.Length)
        {
            var c = line[i];

            if (c == ';' || (c == '/' && i + 1 < line.Length && line[i + 1] == '/'))
                yield break;

            if (c is '"' or '\'')
            {
                var close = line.IndexOf(c, i + 1);
                if (close == -1)
                    yield break;

                i = close + 1;
                previous = c;
                continue;
            }

            // a name starts with a letter or '_', not in the middle of a number like 0x1f
            if (IsNameStart(c) && !char.IsLetterOrDigit(previous) && previous != '_')
            {
                var start = i;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] is '_' or ':'))
                    i++;

                var name = line[start..i].TrimEnd(':');

                // a directive's own name, '.padvar', isn't a name; a label's, '.loop:' at the start of the line, is
                var indent = line.Length - line.TrimStart().Length;
                var isLabel = start == indent + 1 && start + name.Length < line.Length && line[start + name.Length] == ':';
                var isDirective = previous == '.' && !isLabel;

                // a number such as $ff or %1010 has letters in it
                var isNumber = previous is '$' or '%';

                // the register after a comma: table,x
                var isRegister = name.Length == 1 && name[0] is 'x' or 'X' or 'y' or 'Y' && PreviousNonSpace(line, start) == ',';

                if (!isDirective && !isNumber && !isRegister && name.Length != 0)
                    yield return (name, start);

                previous = 'a';
                continue;
            }

            previous = c;
            i++;
        }
    }

    private static char PreviousNonSpace(string line, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (!char.IsWhiteSpace(line[i]))
                return line[i];
        }

        return ' ';
    }

    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_';

    private static string Normalise(string line)
    {
        var idx = line.IndexOf(';');
        return (idx == -1 ? line : line[..idx]).Trim();
    }
}

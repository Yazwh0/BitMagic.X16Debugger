using BitMagic.Common;
using BitMagic.X16Debugger.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json.Linq;
using System;

namespace BitMagic.X16Debugger.Scopes;

internal class DebuggerLocalVariables : IScopeMap
{
    private readonly List<IVariableItem> _variables = new();
    public IEnumerable<IVariableItem> Variables => _variables;
    public Scope Scope { get; }
    public int Id { get; }
    internal DebuggerLocalVariables(string name, int id)
    {
        Id = id;
        Scope = new Scope
        {
            Name = name,
            Expensive = false,
            VariablesReference = id,
            PresentationHint = Scope.PresentationHintValue.Locals
        };
    }

    public void SetLocalScope(StackFrameState? state, Emulator emulator, ExpressionManager expressionManager, VariableManager variableManager)
    {
        _variables.Clear();
        if (state == null || state.Scope == null)
            return;

        var memory = new MemoryWrapper(() => emulator.Memory.ToArray());

        // find first non-anon procecure
        var s = state.Scope;
        var done = new HashSet<string>();

        // the top level variables are the globals (shown in the Globals scope), so only show them when stopped in top
        // level code, not from inside a procedure. Default procedures (eg for a BitMagic .segment) share them, so
        // compare the variables rather than the scope.
        var top = s;
        while (top.Parent != null)
            top = top.Parent;

        while (true)
        {
            if (s != state.Scope && s.Variables == top.Variables)
                break;

            foreach (var i in s.Variables.Values)
            {
                if (!i.Value.ShowInVariables())
                    continue;

                if (done.Contains(i.Key))
                    continue;

                done.Add(i.Key);

                var j = i;

                var toAdd = GetVariable(i.Key, i.Value, expressionManager, memory, emulator, variableManager);

                _variables.Add(toAdd);
                //if (i.Value.VariableType == VariableType.DebuggerExpression)
                //{
                //    var debugVar = j.Value as DebuggerVariable ?? throw new Exception("Variable claims to be a debugger expression but isnt.");

                //    Func<string> getter = debugVar.ToExpressionFunction(expressionManager);

                //    var type = j.Value.VariableTypeText();

                //    _variables.Add(new VariableMap(i.Value.Name, type, getter));
                //}
                //else
                //{
                //    // todo: handle arrays
                //    //if (j.Value.Array)
                //    //{
                //    //    var array = 
                //    //    var variableIndex = new VariableIndex(i.Value.Name, () => { 

                //    //    })

                //    //    continue;
                //    //}

                //    Func<string> getter = j.Value.ToStringFunction(memory);

                //    var type = j.Value.VariableTypeText();

                //    if (j.Value.Value < 256)
                //        type += $" (${j.Value.Value:X2})";
                //    else
                //        type += $" (${j.Value.Value:X4})";

                //    _variables.Add(new VariableMap(i.Value.Name, type, getter));
                //}
            }

            if (s.Parent != null)
                s = s.Parent;
            else
                break;
        }
    }

    // Also reused by VariableManager.RebuildGlobals - this rendering doesn't depend on
    // instance state, just the variable/memory/manager it's given.
    internal static IVariableItem? GetVariable(string name, IAsmVariable variable, ExpressionManager expressionManager, MemoryWrapper memory, Emulator emulator, VariableManager variableManager)
    {
        var j = variable;

        // a .vramvar: its address is in VRAM
        if (variable is AsmVariable { Vram: true })
            memory = new MemoryWrapper(() => emulator.Vera.Vram.ToArray());

        if (variable.VariableType == VariableType.DebuggerExpression)
        {
            var debugVar = j as DebuggerVariable ?? throw new Exception("Variable claims to be a debugger expression but isnt.");

            Func<string> getter = debugVar.ToExpressionFunction(expressionManager);

            var type = j.VariableTypeText();

            // Arbitrary expressions aren't a single memory location, so there's no sensible write-back.
            return new VariableMap(variable.Name, type, getter);
        }
        else
        {
            if (j.VariableDataType is VariableDataType.Struct or VariableDataType.StructPtr)
                return GetStruct(name, j, memory, emulator, variableManager);

            // todo: handle arrays
            if (j.Array)
            {
                var v = new VariableIndex(name, GetArray(j, memory), GetArraySetter(j, emulator));
                variableManager.Register(v);
                return v;
            }

            Func<string> getter = j.ToStringFunction(memory);

            var type = j.VariableTypeText();

            if (j.Value < 256)
                type += $" (${j.Value:X2})";
            else
                type += $" (${j.Value:X4})";

            // an .export alias: say what it stands for
            if (j is AsmVariable { AliasOf: not null } alias)
                type += $" → {alias.AliasOf}";

            Action<string>? setValue = j.SupportsDirectWrite() ? value => j.TrySetValue(emulator, value) : null;

            return new VariableMap(name, type, getter, setValue: setValue);
        }

        return null;
    }

    // A struct, an array of structs or a pointer to a struct: an item that expands to the fields (or elements), each
    // made into a variable and shown like any other, so a field that is itself a struct, an array or a pointer
    // expands in turn.
    private static IVariableItem GetStruct(string name, IAsmVariable variable, MemoryWrapper memory, Emulator emulator, VariableManager variableManager)
    {
        var definition = (variable as AsmVariable)?.Struct;
        var type = variable.VariableTypeText() + AddressText(variable.Value);

        if (variable.Array)
        {
            var arrayName = $"{variable.VariableTypeText()}[{variable.Length}]";
            return variableManager.Register(new VariableChildren(name, () => arrayName, arrayName + AddressText(variable.Value), () =>
                Enumerable.Range(0, variable.Length)
                    .Select(i => GetElement(i.ToString(), variable, variable.MemoryOffset(i), memory, emulator, variableManager))
                    .ToArray(), true));
        }

        if (variable.VariableDataType == VariableDataType.StructPtr)
        {
            Action<string>? setValue = value => variable.TrySetValue(emulator, value);

            // made again each time it's asked for, the pointer can have moved
            return variableManager.Register(new VariableChildren(name, () => variable.ToStringFunction(memory)(), type, () =>
            {
                var target = memory[variable.Value].Ushort;
                if (target == 0 || definition == null)
                    return Array.Empty<IVariableItem>();

                return Fields(definition, target, memory, emulator, variableManager, IsVram(variable));
            }, false, setValue));
        }

        return variableManager.Register(new VariableChildren(name, () => variable.ToStringFunction(memory)(), type, () =>
            definition == null ? Array.Empty<IVariableItem>() : Fields(definition, variable.Value, memory, emulator, variableManager, IsVram(variable)), true));
    }

    // one element of an array of structs
    private static IVariableItem GetElement(string name, IAsmVariable array, int address, MemoryWrapper memory, Emulator emulator, VariableManager variableManager)
    {
        var definition = (array as AsmVariable)?.Struct;
        var type = $"{definition?.Name ?? "struct"}" + AddressText(address);

        return variableManager.Register(new VariableChildren(name, () => IAsmVariableExtensions.StructSummary(definition, address, memory), type, () =>
            definition == null ? Array.Empty<IVariableItem>() : Fields(definition, address, memory, emulator, variableManager, IsVram(array)), true));
    }

    private static bool IsVram(IAsmVariable variable) => variable is AsmVariable { Vram: true };

    private static IVariableItem[] Fields(StructDefinition definition, int address, MemoryWrapper memory, Emulator emulator, VariableManager variableManager, bool vram) =>
        definition.Fields
            .Select(f => GetVariable(f.Name, IAsmVariableExtensions.FieldVariable(f, address, vram), null!, memory, emulator, variableManager))
            .Where(i => i != null)
            .Select(i => i!)
            .ToArray();

    private static string AddressText(int address) => address < 256 ? $" (${address:X2})" : $" (${address:X4})";

    internal static Func<(string Value, ICollection<Variable> Variables)> GetArray(IAsmVariable variable, MemoryWrapper memory)
    {
        var _variable = variable;
        var _memory = memory;

        return () => {
            var toReturn = new List<Variable>();

            for (var i = 0; i < _variable.Length; i++)
            {
                Func<string> getter = _variable.ToStringFunction(_memory, i);

                var type = _variable.VariableTypeText();
                var value = _variable.MemoryOffset(i);

                if (value < 256)
                    type += $" (${value:X2})";
                else
                    type += $" (${value:X4})";

                var x = new VariableMap(i.ToString(), type, getter);

                toReturn.Add(x.GetVariable());
            }

            return ($"{_variable.VariableTypeText()}[{_variable.Length.ToString()}]", toReturn);
        };
    }

    // Element name is the index (as text, set by GetArray above) - out-of-range or non-numeric
    // names are ignored rather than throwing, since VSC is the only caller and always echoes
    // back a name it was given.
    internal static Action<string, string>? GetArraySetter(IAsmVariable variable, Emulator emulator)
    {
        if (!variable.SupportsDirectWrite())
            return null;

        return (indexText, value) =>
        {
            if (int.TryParse(indexText, out var index) && index >= 0 && index < variable.Length)
                variable.TrySetValue(emulator, value, index);
        };
    }
}

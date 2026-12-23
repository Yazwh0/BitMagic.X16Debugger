using BitMagic.Compiler;
using BitMagic.Compiler.CodingSeb;
using BitMagic.X16Debugger.CustomMessage;
using BitMagic.X16Debugger.Scopes;
using BitMagic.X16Debugger.Variables;
using BitMagic.X16Emulator;
using CodingSeb.ExpressionEvaluator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace BitMagic.X16Debugger;

internal class ExpressionManager
{
    private readonly Asm6502ExpressionEvaluator _evaluator;
    private readonly VariableManager _variableManager;
    // one per compiled file (BitMagic or cc65), searched in build order.
    private readonly List<CompileState> _states = new();
    private readonly Emulator _emulator;
    private readonly MemoryWrapper _memoryWrapper;
    // where the .log or .exception being shown is in the code, so its names are found from there
    private BitMagic.Compiler.Variables? _messageVariables;

    internal ExpressionManager(VariableManager variableManager, Emulator emulator)
    {
        _evaluator = new Asm6502ExpressionEvaluator();
        _evaluator.StringifyFunction = Stringify;
        _variableManager = variableManager;
        _emulator = emulator;
        _memoryWrapper = new MemoryWrapper(() => _emulator.Memory.ToArray());

        _evaluator.EvaluateVariable += _evaluator_EvaluateVariable;
        _evaluator.EvaluateFunction += _evaluator_EvaluateFunction;
    }

    // evaluate has no other way to read a raw address - named symbols resolve via
    // _evaluator_EvaluateVariable, but a runtime-computed address (e.g. a tile map entry)
    // isn't a symbol. Mirrors read_memory's space-name convention (MemorySpaceResolver) so
    // "main" here means the same thing it does there.
    private void _evaluator_EvaluateFunction(object? sender, FunctionEvaluationEventArg e)
    {
        if (!e.Name.Equals("peek", StringComparison.OrdinalIgnoreCase))
            return;

        if (e.Args.Count is < 1 or > 2)
            throw new Exception("peek(address) or peek(address, space) expected - space defaults to 'main' and can also be 'vram', 'sdcard', 'sdcardblock', 'nvram', 'rambank_<N>', or 'rombank_<N>'.");

        var address = Convert.ToInt32(e.EvaluateArg(0));
        var space = e.Args.Count == 2 ? e.EvaluateArg<string>(1) : "main";

        var data = MemorySpaceResolver.Resolve(space, _emulator, out var recognized);
        if (!recognized)
            throw new Exception($"peek: unknown memory space '{space}'.");

        if (address < 0 || address >= data.Length)
            throw new Exception($"peek: address {address} is out of range for '{space}' (length {data.Length}).");

        e.Value = data[address];
    }

    public void AddState(CompileState state)
    {
        if (!_states.Contains(state))
            _states.Add(state);
    }

    public void ClearStates() => _states.Clear();

    internal static string Stringify(object obj)
    {
        if (obj == null)
            return "";

        if (obj is ushort)
            return "0x" + ((ushort)obj).ToString("X4");

        if (obj is byte)
            return "0x" + ((byte)obj).ToString("X2");

        if (obj is uint)
            return "0x" + ((uint)obj).ToString("X8");

        return obj.ToString();
    }

    private void _evaluator_EvaluateVariable(object? sender, VariableEvaluationEventArg e)
    {
        var scope = e.This as Dictionary<string, object>;

        if (scope != null)
        {
            foreach (var kv in scope)
            {
                if (kv.Key.Replace(" ", "") == e.Name)
                {
                    var f = kv.Value as Func<object>;

                    if (f != null)
                        e.Value = f();
                    else
                        e.Value = kv.Value;
                    return;
                }
            }
            return; // if there is scope, then we shouldn't consider variables???
        }

        var tree = _variableManager.ObjectTree;

        if (tree.ContainsKey(e.Name))
        {
            e.Value = tree[e.Name];
            return;
        }

        if (_messageVariables != null && _messageVariables.TryGetValueIgnoringVisibility(e.Name, new Common.SourceFilePosition(), out var local))
        {
            e.Value = ActualValue(local);
            return;
        }

        // Evaluator.Variables is whatever the compiler last evaluated against, it is not set for states that
        // weren't compiled (eg cc65), so fall back to the default procedure which looks up the whole tree.
        foreach (var state in _states)
        {
            var variables = state.Evaluator.Variables ?? state.Procedure.Variables;

            // the debugger sees everything, public or private
            var found = variables is BitMagic.Compiler.Variables compilerVariables ?
                compilerVariables.TryGetValueIgnoringVisibility(e.Name, new Common.SourceFilePosition(), out var result) :
                variables.TryGetValue(e.Name, new Common.SourceFilePosition(), out result);

            if (found)
            {
                e.Value = ActualValue(result!);
                return;
            }
        }

        foreach (var state in _states)
        {
            var asmValue = state.Evaluator.Evaluate(e.Name, new Common.SourceFilePosition(), state.Procedure.Variables, 0, false);

            if (!asmValue.RequiresRecalc)
            {
                e.Value = asmValue.Result;
                return;
            }
        }
    }

    // a .debugalias is its expression, it has no address of its own
    private object? ActualValue(Common.IAsmVariable variable) =>
        variable is Common.DebuggerVariable alias ?
            _evaluator.Evaluate(alias.Expression) :
            variable.GetActualValue(_memoryWrapper);

    /// <summary>
    /// For reuse, rather than returning data via DAP
    /// </summary>
    public object? EvaluateExpression(string expression, EventHandler<FunctionEvaluationEventArg>? functionCallback)
    {
        object? result = null;

        if (functionCallback != null)
            _evaluator.EvaluateFunction += functionCallback;

        result = _evaluator.Evaluate(expression);

        if (functionCallback != null)
            _evaluator.EvaluateFunction -= functionCallback;

        return result;
    }

    public EvaluateResponse Evaluate(EvaluateArguments arguments)
    {
        object? result = null;
        var toReturn = new EvaluateResponse();

        try
        {
            result = _evaluator.Evaluate(arguments.Expression);
            result = Stringify(result);
        }
        catch (Exception e)
        {
            toReturn.Result = e.Message;
        }

        if (result != null)
            toReturn.Result = result.ToString();

        return toReturn;
    }

    public string Evaluate(string expression)
    {
        var result = _evaluator.Evaluate(expression);
        return Stringify(result);
    }

    public string FormatMessage(string input)
    {
        var test = $"$\"{input}\"";

        try
        {
            var r = _evaluator.Evaluate(test);

            return Stringify(r);
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// The text of a .log or .exception. An expression is shown with its value, eg 'CPU.A = 0x01'.
    /// </summary>
    public string FormatMessage(DebugMessage message)
    {
        _messageVariables = message.Variables;

        try
        {
            return message.IsExpression ? $"{message.Text} = {Evaluate(message.Text)}" : Evaluate($"$\"{message.Text}\"");
        }
        catch (Exception e)
        {
            return $"{message.Text}: {e.Message}";
        }
        finally
        {
            _messageVariables = null;
        }
    }

    public bool ConditionMet(string input)
    {
        try
        {
            var r = _evaluator.Evaluate(input);

            return r.Truthy();
        }
        catch (Exception e)
        {
            return false;
        }
    }

}

public static class ObjectTruthy
{
    public static bool Truthy(this object r)
    {
        try
        {
            if (r == null)
                return false;

            if (r is byte r_byte)
                return r_byte != 0;

            if (r is sbyte r_sbyte)
                return r_sbyte != 0;

            if (r is short r_short)
                return r_short != 0;

            if (r is ushort r_ushort)
                return r_ushort != 0;

            if (r is int r_int)
                return r_int != 0;

            if (r is uint r_uint)
                return r_uint != 0;

            if (r is long u_long)
                return u_long != 0;

            if (r is ulong u_ulong)
                return u_ulong != 0;

            if (r is float f_float)
                return f_float != 0;

            if (r is double d_double)
                return d_double != 0;

            if (r is decimal d_decimal)
                return d_decimal != 0;

            if (r is Array d_array)
                return d_array.Length != 0;

            if (r is bool r_b)
                return r_b;

            if (r is string r_s)
                return !string.IsNullOrWhiteSpace(r_s);

            return true; // its an object that has a value..?
        }
        catch (Exception e)
        {
            return false;
        }
    }
}
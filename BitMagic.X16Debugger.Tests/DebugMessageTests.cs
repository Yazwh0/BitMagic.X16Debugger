using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.Compiler;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests;

// What .log and .exception show, and that they stay put when breakpoints are set on their lines
[TestClass]
public class DebugMessageTests
{
    private ServiceManager _serviceManager = null!;
    private CompileState _state = null!;
    private Emulator Emulator => _serviceManager.Emulator;

    [TestInitialize]
    public void Setup()
    {
        _serviceManager = new ServiceManager(_ => new Emulator(), new FakeEmulatorLogger());
        _state = new CompileState(new BitMagic.Compiler.Variables("App"), "test");
        Emulator.A = 0x12;

        for (var i = 0; i < 16; i++)
            Emulator.Memory[0x810 + i] = 0xea;
    }

    private string Format(string text, bool isExpression, BitMagic.Compiler.Variables? variables = null) =>
        _serviceManager.ExpressionManager.FormatMessage(new DebugMessage(text, isExpression, variables ?? _state.Procedure.Variables));

    [TestMethod]
    public void Text_With_Expressions() => Assert.AreEqual("A is 0x12; next 19", Format("A is {CPU.A}; next {CPU.A + 1}", false));

    [TestMethod]
    public void Expression_Shows_Its_Value() => Assert.AreEqual("CPU.A = 0x12", Format("CPU.A", true));

    [TestMethod]
    public void Expression_With_Text_In_It() =>
        Assert.AreEqual("CPU.A == 0x12 ? \"yes\" : \"no\" = yes", Format("CPU.A == 0x12 ? \"yes\" : \"no\"", true));

    [TestMethod]
    public void Errors_Say_Which_Message()
    {
        foreach (var (text, isExpression) in new[] { ("value {nope}", false), ("nope", true) })
        {
            var message = Format(text, isExpression);
            Assert.IsTrue(message.StartsWith($"{text}: ") && message.Length > text.Length + 2, message);
        }
    }

    [TestMethod]
    public void Names_Are_From_Where_It_Is()
    {
        var one = _state.Procedure.GetProcedure("one", 0x810);
        one.Variables.SetValue("size", 1, VariableDataType.Constant, false);
        var two = _state.Procedure.GetProcedure("two", 0x820);
        two.Variables.SetValue("size", 2, VariableDataType.Constant, false);

        Assert.AreEqual("size = 1", Format("size", true, one.Variables));
        Assert.AreEqual("size 2", Format("size {size}", false, two.Variables));
    }

    [TestMethod]
    public void Breakpoint_On_The_Line_Keeps_The_Action()
    {
        var action = (5u << 8) | DebugConstants.DebugAction | DebugConstants.NoStop;
        Emulator.Breakpoints[0x810] = action;

        Set(0x810);
        Assert.AreEqual(action | DebugConstants.Breakpoint, Emulator.Breakpoints[0x810], "Set");

        Set();
        Assert.AreEqual(action, Emulator.Breakpoints[0x810], "Cleared");
    }

    private void Set(params int[] addresses) =>
        _serviceManager.BreakpointManager.HandleSetInstructionBreakpointsRequest(new SetInstructionBreakpointsArguments
        {
            Breakpoints = addresses.Select(i => new InstructionBreakpoint { InstructionReference = AddressFunctions.GetDebuggerAddressString(i, 0, 0) }).ToList()
        });
}

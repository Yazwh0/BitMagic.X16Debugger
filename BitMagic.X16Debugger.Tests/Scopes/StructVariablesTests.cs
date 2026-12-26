using BitMagic.Common;
using BitMagic.Compiler;
using BitMagic.Compiler.Files;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Debugger.Hovers;
using BitMagic.X16Debugger.Scopes;
using BitMagic.X16Debugger.Tests.Variables;
using BitMagic.X16Debugger.Variables;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace BitMagic.X16Debugger.Tests.Scopes;

// Structs in the Variables view: an instance expands to its fields, arrays to their elements, pointers to the fields
// where they point, and fields can be edited.
[TestClass]
public class StructVariablesTests
{
    private const string Source = @"
        .machine CommanderX16R40
        .org $810
        .struct Point
            .padvar byte x
            .padvar byte y
        .endstruct
        .struct Sprite
            .padvar ushort addr
            .padvar Point pos
            .padvar byte[3] flags
            .padvar Sprite ptr next
        .endstruct
            stp
            .padvar Sprite player
            .padvar Point[2] points
            .padvar Sprite ptr current
            .vramvar Point[2] vpoints = $1FC00
            .vramvar byte[4] vbytes = $00010
";

    private Emulator _emulator = null!;
    private VariableManager _variableManager = null!;
    private CompileResult _result = null!;

    [TestInitialize]
    public async Task Setup()
    {
        _emulator = new Emulator();

        var idManager = new IdManager();
        var logger = new FakeEmulatorLogger();
        var debugableFileManager = new DebugableFileManager(idManager);
        var sourceMapManager = new SourceMapManager(_emulator, logger);
        var scopeManager = new ScopeManager(idManager);
        var disassemblerManager = new DisassemblerManager(sourceMapManager, _emulator, idManager);
        var stackManager = new StackManager(_emulator, idManager, sourceMapManager, disassemblerManager, debugableFileManager);
        _variableManager = new VariableManager(idManager, _emulator, scopeManager, new PaletteManager(_emulator), new SpriteManager(_emulator), stackManager, new PsgManager(_emulator));

        var project = new Project { Code = new StaticTextFile(Source, "unittest.bmasm") };
        _result = await new BitMagic.Compiler.Compiler(project, new(), logger).Compile();
    }

    [TestCleanup]
    public void Cleanup() => _emulator.Dispose();

    private IAsmVariable Find(string name) =>
        _result.State.Globals.GetChildVariables("App").First(i => i.Name == $"App:Main:{name}").Value;

    private IVariableItem Item(string name) =>
        DebuggerLocalVariables.GetVariable(name, Find(name), null!, new MemoryWrapper(() => _emulator.Memory.ToArray()), _emulator, _variableManager)!;

    private static IVariableItem Child(IVariableItem item, string name) =>
        ((VariableChildren)item).Children.First(i => i.Name == name);

    private static List<Variable> Elements(IVariableItem item) => ((VariableIndex)item).GetChildren().ToList();

    [TestMethod]
    public void Struct_ExpandsToItsFields()
    {
        var player = Item("player");
        var address = Find("player").Value;

        _emulator.Memory[address] = 0x34;
        _emulator.Memory[address + 1] = 0x12;
        _emulator.Memory[address + 2] = 7;

        var variable = player.GetVariable();
        Assert.IsTrue(variable.VariablesReference > 0);
        StringAssert.StartsWith(variable.Type, "Sprite");
        StringAssert.StartsWith(variable.Value, "{addr: 0x1234, pos: {...}");

        var names = ((VariableChildren)player).Children.Select(i => i.Name).ToArray();
        CollectionAssert.AreEqual(new[] { "addr", "pos", "flags", "next" }, names);

        Assert.AreEqual("0x1234", Child(player, "addr").GetVariable().Value);
        Assert.AreEqual("0x07", Child(Child(player, "pos"), "x").GetVariable().Value);
    }

    [TestMethod]
    public void Struct_ArrayField()
    {
        var player = Item("player");
        var address = Find("player").Value;
        _emulator.Memory[address + 5] = 9;

        var flags = Elements(Child(player, "flags"));
        Assert.AreEqual(3, flags.Count);
        Assert.AreEqual("0x09", flags[1].Value);
    }

    [TestMethod]
    public void Struct_FieldCanBeEdited()
    {
        var player = Item("player");
        var address = Find("player").Value;

        player.SetVariable(new SetVariableArguments { Name = "addr", Value = "0x4321" });

        Assert.AreEqual(0x21, _emulator.Memory[address]);
        Assert.AreEqual(0x43, _emulator.Memory[address + 1]);
    }

    [TestMethod]
    public void ArrayOfStructs_ExpandsToElements()
    {
        var points = Item("points");
        var address = Find("points").Value;
        _emulator.Memory[address + 3] = 5;  // points[1].y

        Assert.AreEqual("Point[2]", points.GetVariable().Value);

        var second = Child(points, "1");
        Assert.AreEqual("0x05", Child(second, "y").GetVariable().Value);
        Assert.AreEqual("{x: 0x00, y: 0x05}", second.GetVariable().Value);
    }

    [TestMethod]
    public void Pointer_Null_DoesNotExpand()
    {
        var current = Item("current").GetVariable();

        Assert.AreEqual("null", current.Value);
        Assert.AreEqual(0, current.VariablesReference);
    }

    [TestMethod]
    public void Pointer_ExpandsToTheFieldsItPointsAt()
    {
        var current = Item("current");
        var pointer = Find("current").Value;

        _emulator.Memory[pointer] = 0x00;
        _emulator.Memory[pointer + 1] = 0x40;
        _emulator.Memory[0x4000] = 0xcd;
        _emulator.Memory[0x4001] = 0xab;

        Assert.AreEqual("0x4000 -> Sprite", current.GetVariable().Value);
        Assert.AreEqual("0xABCD", Child(current, "addr").GetVariable().Value);

        // the pointer moves: the fields follow
        _emulator.Memory[pointer + 1] = 0x50;
        _emulator.Memory[0x5000] = 0x11;
        Assert.AreEqual("0x0011", Child(current, "addr").GetVariable().Value);
    }

    [TestMethod]
    public void Pointer_WalksAList()
    {
        var current = Item("current");
        var pointer = Find("current").Value;

        // current -> $4000, whose next -> $5000, whose next is null
        _emulator.Memory[pointer + 1] = 0x40;
        _emulator.Memory[0x4000 + 7] = 0x00;
        _emulator.Memory[0x4000 + 8] = 0x50;
        _emulator.Memory[0x5000] = 0x42;

        var next = Child(current, "next");
        Assert.AreEqual("0x5000 -> Sprite", next.GetVariable().Value);
        Assert.AreEqual("0x0042", Child(next, "addr").GetVariable().Value);
        Assert.AreEqual("null", Child(next, "next").GetVariable().Value);
    }

    [TestMethod]
    public void Pointer_CanBeEdited()
    {
        var current = Item("current");
        var pointer = Find("current").Value;

        current.SetVariable(new SetVariableArguments { Name = "current", Value = "$1234" });

        Assert.AreEqual(0x34, _emulator.Memory[pointer]);
        Assert.AreEqual(0x12, _emulator.Memory[pointer + 1]);
    }

    [TestMethod]
    public void Fields_NotListedOnTheirOwn()
    {
        Assert.IsFalse(Find("player:addr").ShowInVariables());
        Assert.IsFalse(Find("player:pos:x").ShowInVariables());
        Assert.IsFalse(Find("Sprite").ShowInVariables());
        Assert.IsTrue(Find("player").ShowInVariables());
    }

    [TestMethod]
    public void Vram_StructReadsVram()
    {
        _emulator.Vera.Vram[0x1FC03] = 5;   // vpoints[1].y
        _emulator.Memory[0xFC03] = 9;       // not CPU memory

        var second = Child(Item("vpoints"), "1");
        Assert.AreEqual("0x05", Child(second, "y").GetVariable().Value);
    }

    [TestMethod]
    public void Vram_FieldEditWritesVram()
    {
        var second = Child(Item("vpoints"), "1");
        second.SetVariable(new SetVariableArguments { Name = "x", Value = "7" });

        Assert.AreEqual(7, _emulator.Vera.Vram[0x1FC02]);
        Assert.AreEqual(0, _emulator.Memory[0xFC02]);
    }

    [TestMethod]
    public void Vram_ArrayReadsVram()
    {
        _emulator.Vera.Vram[0x12] = 0x42;

        var elements = Elements(Item("vbytes"));
        Assert.AreEqual("0x42", elements[2].Value);
    }

    [TestMethod]
    public void Vram_HoverType()
    {
        StringAssert.Contains(HoverBuilder.TypeName(Find("vpoints")), "in VRAM");
        Assert.IsTrue(Find("vpoints").ShowInVariables());
    }

    [TestMethod]
    public void Hover_TypeNames()
    {
        Assert.AreEqual("struct, 9 bytes", HoverBuilder.TypeName(Find("Sprite")));
        Assert.AreEqual("Sprite", HoverBuilder.TypeName(Find("player")));
        Assert.AreEqual("Point[2]", HoverBuilder.TypeName(Find("points")));
        Assert.AreEqual("Sprite ptr", HoverBuilder.TypeName(Find("current")));
        Assert.AreEqual("field, ushort", HoverBuilder.TypeName(Find("player:addr")));
    }

    [TestMethod]
    public void Hover_Layout()
    {
        var definition = ((AsmVariable)Find("Sprite")).Struct!;

        CollectionAssert.AreEqual(new[]
        {
            "`addr` ushort, +0",
            "`pos` Point, +2",
            "`flags` byte[3], +4",
            "`next` Sprite ptr, +7"
        }, HoverBuilder.StructLayout(definition).ToArray());
    }
}

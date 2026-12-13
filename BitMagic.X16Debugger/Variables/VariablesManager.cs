using BitMagic.Common;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Debugger.Scopes;
using BitMagic.X16Emulator;
using BitMagic.X16Emulator.Snapshot;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using System.Text;
using static Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages.VariablePresentationHint;
using CompilerVariables = BitMagic.Compiler.Variables;

namespace BitMagic.X16Debugger.Variables;

internal class VariableManager
{
    private readonly Dictionary<int, IVariableItem> _variablesById = new();
    private readonly Dictionary<string, object> _variableObjectTree = new();

    private readonly IdManager _idManager;
    private readonly Emulator _emulator;
    private readonly ScopeManager _scopeManager;
    private readonly PaletteManager _paletteManager;
    private readonly SpriteManager _spriteManager;
    private readonly StackManager _stackManager;
    private readonly PsgManager _psgManager;
    private ExpressionManager? _expressionManager;
    private X16DirectoryTracker? _directoryTracker;
    private KernalFileState? _kernalFileState;

    public VariableManager(IdManager idManager, Emulator emulator, ScopeManager scopeManager, PaletteManager paletteManager,
        SpriteManager spriteManager, StackManager stackManager, PsgManager psgManager)
    {
        _idManager = idManager;
        _emulator = emulator;
        _scopeManager = scopeManager;
        _paletteManager = paletteManager;
        _spriteManager = spriteManager;
        _stackManager = stackManager;
        _psgManager = psgManager;
        SetupVariables();
    }

    public void SetExpressionManager(ExpressionManager expressionManager)
    {
        _expressionManager = expressionManager;
    }

    public void SetKernalState(X16DirectoryTracker directoryTracker, KernalFileState kernalFileState)
    {
        _directoryTracker = directoryTracker;
        _kernalFileState = kernalFileState;
    }

    public IDictionary<string, object> ObjectTree => _variableObjectTree;

    public IVariableItem? Get(int id)
    {
        if (_variablesById.ContainsKey(id))
            return _variablesById[id];

        return null;
    }

    public VariableChildren? GetChildren(int id)
    {
        if (_variablesById.ContainsKey(id))
            return _variablesById[id] as VariableChildren;

        return null;
    }

    public VariableIndex? GetIndex(int id)
    {
        if (_variablesById.ContainsKey(id))
            return _variablesById[id] as VariableIndex;

        return null;
    }

    public VariableChildren Register(VariableChildren variable)
    {
        variable.Id = _idManager.GetId();
        _variablesById.Add(variable.Id, variable);
        return variable;
    }

    public VariableIndex Register(VariableIndex variable)
    {
        variable.Id = _idManager.GetId();
        _variablesById.Add(variable.Id, variable);
        return variable;
    }

    private ScopeWrapper GetNewScope(string name)
    {
        var key = name.Replace(" ", "");

        var toReturn = new ScopeWrapper(_scopeManager.GetScope(name, false));

        if (_variableObjectTree.ContainsKey(key))
            _variableObjectTree[key] = toReturn.ObjectTree;
        else
            _variableObjectTree.Add(key, toReturn.ObjectTree);

        return toReturn;
    }

    private void AddLocalScope(string name)
    {
        var map = _scopeManager.CreateLocalsScope(name);
        _variableObjectTree.Add(name, map);
    }

    /// <summary>
    /// Set the current scope for the variables
    /// </summary>
    /// <param name="id"></param>
    public void SetScope(StackFrameState? state)
    {
        if (state == null)
        {
            // Do we clear something?
        }
        _scopeManager.LocalScope?.SetLocalScope(state, _emulator, _expressionManager, this);
    }

    public void SetChanges(SnapshotResult changes)
    {
        var scope = GetNewScope("Changes");

        scope.Clear();

        var timing = new List<ISnapshotChange>();
        var register = new List<ISnapshotChange>();
        var flags = new List<ISnapshotChange>();
        var ram = new List<ISnapshotChange>();
        var bankedRam = new List<ISnapshotChange>();
        var vram = new List<ISnapshotChange>();
        var nvram = new List<ISnapshotChange>();

        foreach (var change in changes.Changes)
        {
            (change switch
            {
                RegisterChange _ => register,
                FlagChange _ => flags,
                MemoryChange m => m.MemoryArea switch
                {
                    MemoryAreas.Ram => ram,
                    MemoryAreas.NVram => nvram,
                    MemoryAreas.BankedRam => bankedRam,
                    MemoryAreas.Vram => vram,
                    _ => throw new Exception($"Unknwn area {m.MemoryArea}"),
                },
                MemoryRangeChange m => m.MemoryArea switch
                {
                    MemoryAreas.Ram => ram,
                    MemoryAreas.NVram => nvram,
                    MemoryAreas.BankedRam => bankedRam,
                    MemoryAreas.Vram => vram,
                    _ => throw new Exception($"Unknwn area {m.MemoryArea}"),
                },
                ValueChange v => v.Name switch
                {
                    "Clock" => timing,
                    _ => throw new Exception($"Unknown ValueChange {v.Name}")
                },
                _ => throw new Exception("Unknown change")
            }).Add(change);
        }

        // add cpu clock as top level
        var clock = timing.FirstOrDefault() as ValueChange;
        if (clock != null)
            scope.AddVariable(new VariableMap("Clock", "int", () => (clock.NewValue - clock.OriginalValue).ToString()));

        AddSnapshot("Registers", scope, register);
        AddSnapshot("Flags", scope, flags);
        AddSnapshot("Ram", scope, ram);
        AddSnapshot("BankedRam", scope, bankedRam);
        AddSnapshot("VRam", scope, vram);
        AddSnapshot("NVRam", scope, nvram);
    }

    private void AddSnapshot(string name, ScopeWrapper scope, List<ISnapshotChange> changes)
    {
        if (!changes.Any())
            return;

        var count = changes.Count;

        scope.AddVariable(Register(
            new VariableChildren(
                name, () => $"{count} Change{(count == 1 ? "" : "s")}",
                changes.Select(i => new VariableMap(i.DisplayName, "string", () => i.NewValue)).ToArray()
            )));
    }

    public void SetupVariables()
    {
        var scope = GetNewScope("CPU");

        scope.AddVariable(
            Register(
                new VariableChildren("Flags",
                () => $"[{(_emulator.Negative ? "N" : " ")}{(_emulator.Overflow ? "V" : " ")} {(_emulator.BreakFlag ? "B" : " ")}{(_emulator.Decimal ? "D" : " ")}{(_emulator.InterruptDisable ? "I" : " ")}{(_emulator.Zero ? "Z" : " ")}{(_emulator.Carry ? "C" : " ")}]",
                new[] {
                    new VariableMap("Negative", "bool", () => _emulator.Negative, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.Negative = b)),
                    new VariableMap("Overflow", "bool", () => _emulator.Overflow, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.Overflow = b)),
                    new VariableMap("Break", "bool", () => _emulator.BreakFlag, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.BreakFlag = b)),
                    new VariableMap("Decimal", "bool", () => _emulator.Decimal, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.Decimal = b)),
                    new VariableMap("Interupt", "bool", () => _emulator.InterruptDisable, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.InterruptDisable = b)),
                    new VariableMap("Zero", "bool", () => _emulator.Zero, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.Zero = b)),
                    new VariableMap("Carry", "bool", () => _emulator.Carry, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.Carry = b)),
                })));
        scope.AddVariable(new VariableMap("A", "byte", () => _emulator.A, () => _emulator.A, setValue: value => SetRegister(value, p => _emulator.A = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("X", "byte", () => _emulator.X, () => _emulator.X, setValue: value => SetRegister(value, p => _emulator.X = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("Y", "byte", () => _emulator.Y, () => _emulator.Y, setValue: value => SetRegister(value, p => _emulator.Y = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("PC", "ushort", () => _emulator.Pc, () => _emulator.Pc, setValue: value => SetRegister(value, p => _emulator.Pc = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("SP", "byte", () => $"0x{_emulator.StackPointer:X3}", () => _emulator.StackPointer, setValue: value => SetRegister(value, p => _emulator.StackPointer = unchecked((ushort)p))));

        // Ram Bank/Rom Bank (Memory) write the raw register byte, not a decoded Emulator.* property
        // - the opposite of the VERA scope. copy_rambank_to_memory/copy_rombank_to_memory
        // (Banking.asm), called unconditionally every emulator run/step right alongside vera_init,
        // read Memory[0]/Memory[1] directly to decide which bank to copy into the visible window
        // and to refresh RomBankAct/rom_bank from. So the memory byte is the source of truth here;
        // Rom Bank (Act) is the derived read-only view and stays without a setter, since any edit
        // to it would just be overwritten from Memory[1] on the next run.
        scope.AddVariable(new VariableMap("Ram Bank", "byte", () => _emulator.Memory[0], () => _emulator.Memory[0], setValue: value => SetRegister(value, p => _emulator.Memory[0] = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("Rom Bank (Act)", "int", () => (byte)_emulator.RomBankAct, () => (byte)_emulator.RomBankAct));
        scope.AddVariable(new VariableMap("Rom Bank (Memory)", "byte", () => _emulator.Memory[1], () => _emulator.Memory[1], setValue: value => SetRegister(value, p => _emulator.Memory[1] = unchecked((byte)p))));
        scope.AddVariable(new VariableMemory("Ram", () => "CPU Visible Ram", "main", () => _emulator.Memory.ToArray()));
        scope.AddVariable(Register(new VariableChildren("Ram Banks", () => "256 Banks", GetRamBanks().ToArray())));
        scope.AddVariable(Register(new VariableChildren("Rom Banks", () => "256 Banks", GetRomBanks().ToArray())));
        scope.AddVariable(Register(new VariableIndex("Stack", _stackManager.GetStack)));
        scope.AddVariable(Register(new VariableChildren("Interrupt", () => ((_emulator.State.Interrupt_Hit & _emulator.State.Interrupt_Mask) != 0).ToString(), "bool", new[] {
                new VariableMap("Vsync ISR", "bool", () => (_emulator.Memory[0x9F26] & 0b0001 & _emulator.Memory[0x9F27] & 0b0001) != 0),
                new VariableMap("Vsync Int", "bool", () => (_emulator.State.Interrupt_Hit & (uint)InterruptSource.Vsync) != 0),
                new VariableMap("Vsync Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.Vsync) != 0),
                new VariableMap("Line ISR", "bool", () => (_emulator.Memory[0x9F26] & 0b0010 & _emulator.Memory[0x9F27] & 0b0010) != 0),
                new VariableMap("Line Int", "bool", () => (_emulator.State.Interrupt_Hit & (uint)InterruptSource.Line) != 0),
                new VariableMap("Line Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.Line) != 0),
                new VariableMap("Line", "ushort", () => _emulator.State.Interrupt_LineNum.ToString(), () => _emulator.State.Interrupt_LineNum),
                new VariableMap("SpCol ISR", "bool", () => (_emulator.Memory[0x9F26] & 0b0100 & _emulator.Memory[0x9F27] & 0b0100) != 0),
                new VariableMap("SpCol Int", "bool", () => (_emulator.State.Interrupt_Hit & (uint)InterruptSource.Spcol) != 0),
                new VariableMap("SpCol Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.Spcol) != 0),
                new VariableMap("Aflow ISR", "bool", () => (_emulator.Memory[0x9F26] & 0b1000 & _emulator.Memory[0x9F27] & 0b1000) != 0),
                new VariableMap("Aflow Int", "bool", () => (_emulator.State.Interrupt_Hit & (uint)InterruptSource.Aflow) != 0),
                new VariableMap("Aflow Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.Aflow) != 0),
                new VariableMap("Via Int", "bool", () => _emulator.Via.Interrupt, () => _emulator.Via.Interrupt),
                new VariableMap("Via Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.Via) != 0),
                new VariableMap("YM", "bool", () => _emulator.State.Ym_Interrupt != 0),
                new VariableMap("YM Int", "bool", () => (_emulator.State.Interrupt_Hit & (uint)InterruptSource.Ym) != 0),
                new VariableMap("YM Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.Ym) != 0),
                new VariableMap("Uart Rda Int", "bool", () => (_emulator.State.Interrupt_Hit & (uint)InterruptSource.UartRda) != 0),
                new VariableMap("Uart Rda Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.UartRda) != 0),
                new VariableMap("Uart Thre Int", "bool", () => (_emulator.State.Interrupt_Hit & (uint)InterruptSource.UartThre) != 0),
                new VariableMap("Uart Thre Msk", "bool", () => (_emulator.State.Interrupt_Mask & (uint)InterruptSource.UartThre) != 0),
        })));

        scope = GetNewScope("VERA");

        scope.AddVariable(
            Register(
                new VariableChildren("Data 0", () => $"0x{_emulator.Memory[0x9F23]:X2}", "int",
                new[] {
                    new VariableMap("Address", "uint", () => $"0x{_emulator.Vera.Data0_Address:X5}", () => (uint)_emulator.Vera.Data0_Address, setValue: value => SetRegister(value, p => _emulator.Vera.Data0_Address = unchecked((int)p))),
                    new VariableMap("Step", "byte", () => $"{_emulator.Vera.Data0_Step}", () => _emulator.Vera.Data0_Step, setValue: value => SetRegister(value, p => _emulator.Vera.Data0_Step = unchecked((int)p))),
                    new VariableMap("Nibble", "byte", () => $"{_emulator.Vera.Data0_Nibble}", () => _emulator.Vera.Data0_Nibble, setValue: value => SetRegister(value, p => _emulator.Vera.Data0_Nibble = unchecked((int)p))),
                    new VariableMap("Nibble Step", "int", () => $"{_emulator.Vera.Data0_NibbleIncrement}", () => _emulator.Vera.Data0_NibbleIncrement, setValue: value => SetRegister(value, p => _emulator.Vera.Data0_NibbleIncrement = unchecked((int)p)))
                }
            )));

        scope.AddVariable(
            Register(
                new VariableChildren("Data 1", () => $"0x{_emulator.Memory[0x9F24]:X2}", "int",
                new[] {
                    new VariableMap("Address", "uint", () => $"0x{_emulator.Vera.Data1_Address:X5}", () => (uint)_emulator.Vera.Data1_Address, setValue: value => SetRegister(value, p => _emulator.Vera.Data1_Address = unchecked((int)p))),
                    new VariableMap("Step", "byte", () => $"{_emulator.Vera.Data1_Step}", () => _emulator.Vera.Data1_Step, setValue: value => SetRegister(value, p => _emulator.Vera.Data1_Step = unchecked((int)p))),
                    new VariableMap("Nibble", "byte", () => $"{_emulator.Vera.Data1_Nibble}", () => _emulator.Vera.Data1_Nibble, setValue: value => SetRegister(value, p => _emulator.Vera.Data1_Nibble = unchecked((int)p))),
                    new VariableMap("Nibble Step", "int", () => $"{_emulator.Vera.Data1_NibbleIncrement}", () => _emulator.Vera.Data1_NibbleIncrement, setValue: value => SetRegister(value, p => _emulator.Vera.Data1_NibbleIncrement = unchecked((int)p)))
                }
            )));

        scope.AddVariable(
            Register(
                new VariableChildren("Layer 0", () => _emulator.Vera.Layer0Enable ?
                    _emulator.Vera.Layer0_BitMapMode ? $"{GetColourDepth(_emulator.Vera.Layer0_ColourDepth):0}bpp Bitmap" : $"{GetColourDepth(_emulator.Vera.Layer0_ColourDepth):0}bpp{GetT256C(_emulator.Vera.Layer0_T256C)}Tiles" :
                    "Disabled",
                new[] {
                    new VariableMap("Map Address", "uint", () => $"0x{_emulator.Vera.Layer0_MapAddress:X5}", () => _emulator.Vera.Layer0_MapAddress, setValue: value => SetRegister(value, p => _emulator.Vera.Layer0_MapAddress = unchecked((uint)p))),
                    new VariableMap("Tile Address", "uint", () => $"0x{_emulator.Vera.Layer0_TileAddress:X5}", () => _emulator.Vera.Layer0_TileAddress, setValue: value => SetRegister(value, p => _emulator.Vera.Layer0_TileAddress = unchecked((uint)p))),
                    new VariableMap("HScroll", "uint", () => $"0x{_emulator.Vera.Layer0_HScroll:X2}", () => _emulator.Vera.Layer0_HScroll, setValue: value => SetRegister(value, p => _emulator.Vera.Layer0_HScroll = unchecked((ushort)p))),
                    new VariableMap("VScroll", "uint", () => $"0x{_emulator.Vera.Layer0_VScroll:X2}", () => _emulator.Vera.Layer0_VScroll, setValue: value => SetRegister(value, p => _emulator.Vera.Layer0_VScroll = unchecked((ushort)p))),
                    new VariableMap("Tile Width", "uint", () => $"{(_emulator.Vera.Layer0_TileWidth == 0 ? 8 : 16)}", () => _emulator.Vera.Layer0_TileWidth == 0 ? 8 : 16, setValue: value => SetTileSize(value, b => _emulator.Vera.Layer0_TileWidth = b)),
                    new VariableMap("Tile Height", "uint", () => $"{(_emulator.Vera.Layer0_TileHeight == 0 ? 8 : 16)}", () =>_emulator.Vera.Layer0_TileHeight == 0 ? 8 : 16, setValue: value => SetTileSize(value, b => _emulator.Vera.Layer0_TileHeight = b)),
                    new VariableMap("Map Width", "uint", () => $"{GetMapSize(_emulator.Vera.Layer0_MapWidth)}", () => GetMapSize(_emulator.Vera.Layer0_MapWidth), setValue: value => SetMapSize(value, b => _emulator.Vera.Layer0_MapWidth = b)),
                    new VariableMap("Map Height", "uint", () => $"{GetMapSize(_emulator.Vera.Layer0_MapHeight)}", () => GetMapSize(_emulator.Vera.Layer0_MapHeight), setValue: value => SetMapSize(value, b => _emulator.Vera.Layer0_MapHeight = b)),
                }
            )));

        scope.AddVariable(
            Register(
                new VariableChildren("Layer 1", () => _emulator.Vera.Layer1Enable ?
                    _emulator.Vera.Layer1_BitMapMode ? $"{GetColourDepth(_emulator.Vera.Layer1_ColourDepth):0}bpp Bitmap" : $"{GetColourDepth(_emulator.Vera.Layer1_ColourDepth):0}bpp{GetT256C(_emulator.Vera.Layer1_T256C)}Tiles" :
                    "Disabled",
                new[] {
                    new VariableMap("Map Address", "uint", () => $"0x{_emulator.Vera.Layer1_MapAddress:X5}", () => _emulator.Vera.Layer1_MapAddress, setValue: value => SetRegister(value, p => _emulator.Vera.Layer1_MapAddress = unchecked((uint)p))),
                    new VariableMap("Tile Address", "uint", () => $"0x{_emulator.Vera.Layer1_TileAddress:X5}", () => _emulator.Vera.Layer1_TileAddress, setValue: value => SetRegister(value, p => _emulator.Vera.Layer1_TileAddress = unchecked((uint)p))),
                    new VariableMap("HScroll", "uint", () => $"0x{_emulator.Vera.Layer1_HScroll:X2}", () => _emulator.Vera.Layer1_HScroll, setValue: value => SetRegister(value, p => _emulator.Vera.Layer1_HScroll = unchecked((ushort)p))),
                    new VariableMap("VScroll", "uint", () => $"0x{_emulator.Vera.Layer1_VScroll:X2}", () => _emulator.Vera.Layer1_VScroll, setValue: value => SetRegister(value, p => _emulator.Vera.Layer1_VScroll = unchecked((ushort)p))),
                    new VariableMap("Tile Width", "uint", () => $"{(_emulator.Vera.Layer1_TileWidth == 0 ? 8 : 16)}", () =>_emulator.Vera.Layer1_TileWidth == 0 ? 8 : 16, setValue: value => SetTileSize(value, b => _emulator.Vera.Layer1_TileWidth = b)),
                    new VariableMap("Tile Height", "uint", () => $"{(_emulator.Vera.Layer1_TileHeight == 0 ? 8 : 16)}", () =>_emulator.Vera.Layer1_TileHeight == 0 ? 8 : 16, setValue: value => SetTileSize(value, b => _emulator.Vera.Layer1_TileHeight = b)),
                    new VariableMap("Map Width", "uint", () => $"{GetMapSize(_emulator.Vera.Layer1_MapWidth)}", () => GetMapSize(_emulator.Vera.Layer1_MapWidth), setValue: value => SetMapSize(value, b => _emulator.Vera.Layer1_MapWidth = b)),
                    new VariableMap("Map Height", "uint", () => $"{GetMapSize(_emulator.Vera.Layer1_MapHeight)}", () => GetMapSize(_emulator.Vera.Layer1_MapHeight), setValue: value => SetMapSize(value, b => _emulator.Vera.Layer1_MapHeight = b)),
                }
            )));

        scope.AddVariable(new VariableMap("DcSel", "uint", () => $"{_emulator.Vera.DcSel}", () => _emulator.Vera.DcSel, setValue: value => SetRegister(value, p => _emulator.Vera.DcSel = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("Output", "uint", () => $"{_emulator.Vera.VideoOutput}", () => _emulator.Vera.VideoOutput, setValue: value => SetRegister(value, p => _emulator.Vera.VideoOutput = unchecked((uint)p))));
        scope.AddVariable(new VariableMap("DC HStart", "uint", () => $"{_emulator.Vera.Dc_HStart}", () => _emulator.Vera.Dc_HStart, setValue: value => SetRegister(value, p => _emulator.Vera.Dc_HStart = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("DC VStart", "uint", () => $"{_emulator.Vera.Dc_VStart}", () => _emulator.Vera.Dc_VStart, setValue: value => SetRegister(value, p => _emulator.Vera.Dc_VStart = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("DC HStop", "uint", () => $"{_emulator.Vera.Dc_HStop}", () => _emulator.Vera.Dc_HStop, setValue: value => SetRegister(value, p => _emulator.Vera.Dc_HStop = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("DC VStop", "uint", () => $"{_emulator.Vera.Dc_VStop}", () => _emulator.Vera.Dc_VStop, setValue: value => SetRegister(value, p => _emulator.Vera.Dc_VStop = unchecked((ushort)p))));

        scope.AddVariable(
            Register(
                new VariableChildren("Sprites", () => _emulator.Vera.SpriteEnable ?
                    "Enabled" :
                    "Disabled",
                new IVariableItem[] {
                    Register(
                            new VariableIndex("Sprites", _spriteManager.GetFunction)
                        )
                    ,
                    Register(
                        new VariableChildren("Renderer", () => $"",
                        new[] {
                            new VariableMap("Render Mode", "uint", () => $"{_emulator.Vera.Sprite_Render_Mode}", () => _emulator.Vera.Sprite_Render_Mode),
                            new VariableMap("VRAM Wait", "uint", () => $"{_emulator.Vera.Sprite_Wait}", () => _emulator.Vera.Sprite_Wait),
                            new VariableMap("Sprite Index", "uint", () => $"{_emulator.Vera.Sprite_Position}", () => _emulator.Vera.Sprite_Position),
                            new VariableMap("Snapped X", "uint", () => $"{_emulator.Vera.Sprite_X}", () => _emulator.Vera.Sprite_X),
                            new VariableMap("Snapped Y", "uint", () => $"{_emulator.Vera.Sprite_Y}", () => _emulator.Vera.Sprite_Y),
                            new VariableMap("Snapped Width", "uint", () => $"{_emulator.Vera.Sprite_Width}", () => _emulator.Vera.Sprite_Width),
                            new VariableMap("Depth", "uint", () => $"{_emulator.Vera.Sprite_Depth}", () => _emulator.Vera.Sprite_Depth),
                            new VariableMap("Colission mask", "uint", () => $"0b{Convert.ToString(_emulator.Vera.Sprite_CollisionMask, 2).PadLeft(4, '0')}", () => _emulator.Vera.Sprite_CollisionMask),
                            })
                        )
                    }
                )));

        _spriteManager.Register(this);

        scope.AddVariable(
                    Register(
                            new VariableIndex("Palette", _paletteManager.GetFunction)
                        )
                );

        scope.AddVariable(
                Register(
                    new VariableChildren("IO Area", () => "0x9f20 -> 34",
                    new[]
                    {
                        new VariableMap("IO 0x9f20", "ushort", () => $"0x{_emulator.Memory[0x9f20]:X2}", () => _emulator.Memory[0x9f20]),
                        new VariableMap("IO 0x9f21", "ushort", () => $"0x{_emulator.Memory[0x9f21]:X2}", () => _emulator.Memory[0x9f21]),
                        new VariableMap("IO 0x9f22", "ushort", () => $"0x{_emulator.Memory[0x9f22]:X2}", () => _emulator.Memory[0x9f22]),
                        new VariableMap("IO 0x9f23", "ushort", () => $"0x{_emulator.Memory[0x9f23]:X2}", () => _emulator.Memory[0x9f23]),
                        new VariableMap("IO 0x9f24", "ushort", () => $"0x{_emulator.Memory[0x9f24]:X2}", () => _emulator.Memory[0x9f24]),
                        new VariableMap("IO 0x9f25", "ushort", () => $"0x{_emulator.Memory[0x9f25]:X2}", () => _emulator.Memory[0x9f25]),
                        new VariableMap("IO 0x9f26", "ushort", () => $"0x{_emulator.Memory[0x9f26]:X2}", () => _emulator.Memory[0x9f26]),
                        new VariableMap("IO 0x9f27", "ushort", () => $"0x{_emulator.Memory[0x9f27]:X2}", () => _emulator.Memory[0x9f27]),
                        new VariableMap("IO 0x9f28", "ushort", () => $"0x{_emulator.Memory[0x9f28]:X2}", () => _emulator.Memory[0x9f28]),
                        new VariableMap("IO 0x9f29", "ushort", () => $"0x{_emulator.Memory[0x9f29]:X2}", () => _emulator.Memory[0x9f29]),
                        new VariableMap("IO 0x9f2a", "ushort", () => $"0x{_emulator.Memory[0x9f2a]:X2}", () => _emulator.Memory[0x9f2a]),
                        new VariableMap("IO 0x9f2b", "ushort", () => $"0x{_emulator.Memory[0x9f2b]:X2}", () => _emulator.Memory[0x9f2b]),
                        new VariableMap("IO 0x9f2c", "ushort", () => $"0x{_emulator.Memory[0x9f2c]:X2}", () => _emulator.Memory[0x9f2c]),
                        new VariableMap("IO 0x9f2d", "ushort", () => $"0x{_emulator.Memory[0x9f2d]:X2}", () => _emulator.Memory[0x9f2d]),
                        new VariableMap("IO 0x9f2e", "ushort", () => $"0x{_emulator.Memory[0x9f2e]:X2}", () => _emulator.Memory[0x9f2e]),
                        new VariableMap("IO 0x9f2f", "ushort", () => $"0x{_emulator.Memory[0x9f2f]:X2}", () => _emulator.Memory[0x9f2f]),
                        new VariableMap("IO 0x9f30", "ushort", () => $"0x{_emulator.Memory[0x9f30]:X2}", () => _emulator.Memory[0x9f30]),
                        new VariableMap("IO 0x9f31", "ushort", () => $"0x{_emulator.Memory[0x9f31]:X2}", () => _emulator.Memory[0x9f31]),
                        new VariableMap("IO 0x9f32", "ushort", () => $"0x{_emulator.Memory[0x9f32]:X2}", () => _emulator.Memory[0x9f32]),
                        new VariableMap("IO 0x9f33", "ushort", () => $"0x{_emulator.Memory[0x9f33]:X2}", () => _emulator.Memory[0x9f33]),
                        new VariableMap("IO 0x9f34", "ushort", () => $"0x{_emulator.Memory[0x9f34]:X2}", () => _emulator.Memory[0x9f34]),
                        new VariableMap("IO 0x9f35", "ushort", () => $"0x{_emulator.Memory[0x9f35]:X2}", () => _emulator.Memory[0x9f35]),
                        new VariableMap("IO 0x9f36", "ushort", () => $"0x{_emulator.Memory[0x9f36]:X2}", () => _emulator.Memory[0x9f36]),
                        new VariableMap("IO 0x9f37", "ushort", () => $"0x{_emulator.Memory[0x9f37]:X2}", () => _emulator.Memory[0x9f37]),
                        new VariableMap("IO 0x9f38", "ushort", () => $"0x{_emulator.Memory[0x9f38]:X2}", () => _emulator.Memory[0x9f38]),
                        new VariableMap("IO 0x9f39", "ushort", () => $"0x{_emulator.Memory[0x9f39]:X2}", () => _emulator.Memory[0x9f39]),
                        new VariableMap("IO 0x9f3a", "ushort", () => $"0x{_emulator.Memory[0x9f3a]:X2}", () => _emulator.Memory[0x9f3a]),
                        new VariableMap("IO 0x9f3b", "ushort", () => $"0x{_emulator.Memory[0x9f3b]:X2}", () => _emulator.Memory[0x9f3b]),
                        new VariableMap("IO 0x9f3c", "ushort", () => $"0x{_emulator.Memory[0x9f3c]:X2}", () => _emulator.Memory[0x9f3c]),
                        new VariableMap("IO 0x9f3d", "ushort", () => $"0x{_emulator.Memory[0x9f3d]:X2}", () => _emulator.Memory[0x9f3d]),
                        new VariableMap("IO 0x9f3e", "ushort", () => $"0x{_emulator.Memory[0x9f3e]:X2}", () => _emulator.Memory[0x9f3e]),
                        new VariableMap("IO 0x9f3f", "ushort", () => $"0x{_emulator.Memory[0x9f3f]:X2}", () => _emulator.Memory[0x9f3f]),
                    })
                    ));

        scope.AddVariable(new VariableMap("Frame", "uint", () => $"{_emulator.Vera.Frame_Count}", () => _emulator.Vera.Frame_Count));

        scope.AddVariable(new VariableMemory("VRam", () => "0x20000 bytes", "vram", () => _emulator.Vera.Vram.ToArray()));
        // JP1 closed sends VERA's SPI chip select to its flash rather than the SD card
        scope.AddVariable(new VariableMap("JP1 Closed", "bool", () => _emulator.VeraFlashJp1, attribute: AttributesValue.IsBoolean, setValue: value => SetFlag(value, b => _emulator.VeraFlashJp1 = b)));
        scope.AddVariable(new VariableMemory("Flash", () => "0x200000 bytes", "veraflash", () => _emulator.VeraFlash.ToArray()));

        scope = GetNewScope("VERA Audio");

        scope.AddVariable(new VariableMap("PCM Read Position", "uint", () => $"{_emulator.VeraAudio.PcmBufferRead}", () => _emulator.VeraAudio.PcmBufferRead));
        scope.AddVariable(new VariableMap("PCM Write Position", "uint", () => $"{_emulator.VeraAudio.PcmBufferWrite}", () => _emulator.VeraAudio.PcmBufferWrite));
        scope.AddVariable(new VariableMap("PCM Sample Rate", "uint", () => $"{_emulator.VeraAudio.PcmSampleRate}", () => _emulator.VeraAudio.PcmSampleRate));
        scope.AddVariable(new VariableMap("PCM Volume", "uint", () => $"{_emulator.VeraAudio.PcmVolume}", () => _emulator.VeraAudio.PcmVolume));
        scope.AddVariable(new VariableMap("PCM Mode", "", () => _emulator.VeraAudio.PcmMode switch
        {
            0 => "8Bit Mono",
            1 => "8Bit Stereo",
            2 => "16Bit Mono",
            3 => "16Bit Stereo",
            _ => $"?? {_emulator.VeraAudio.PcmMode}"
        }));

        scope.AddVariable(
            Register(
                new VariableChildren("PSG", () => "",
                new IVariableItem[] {
                    Register(new VariableIndex("Voices", _psgManager.GetFunction))
                }
            )));

        _psgManager.Register(this);

        scope = GetNewScope("VERA FX");

        scope.AddVariable(new VariableMap("Addr Mode", "", () => _emulator.VeraFx.AddrMode switch
        {
            0 => "Normal",
            1 => "Line Draw",
            2 => "Polygon",
            3 => "Affine",
            _ => $"?? {_emulator.VeraFx.AddrMode}"
        }));
        // set from the project's fxFixed at launch, read only here
        scope.AddVariable(new VariableMap("FX Fixed", "bool", () => _emulator.FxFixed, () => _emulator.FxFixed));
        scope.AddVariable(new VariableMap("Cache", "uint", () => $"0x{_emulator.VeraFx.Cache:X8}", () => _emulator.VeraFx.Cache));
        scope.AddVariable(new VariableMap("Cache Index", "uint", () => _emulator.VeraFx.CacheIndex, () => _emulator.VeraFx.CacheIndex));
        scope.AddVariable(new VariableMap("Cache Shift", "int", () => _emulator.VeraFx.CacheShift, () => _emulator.VeraFx.CacheShift));
        scope.AddVariable(new VariableMap("Cache Fill", "bool", () => _emulator.VeraFx.Cachefill, () => _emulator.VeraFx.Cachefill));
        scope.AddVariable(new VariableMap("Cache Write", "bool", () => _emulator.VeraFx.CacheWrite, () => _emulator.VeraFx.CacheWrite));
        scope.AddVariable(new VariableMap("4 Bit Mode", "bool", () => _emulator.VeraFx.Fx4BitMode, () => _emulator.VeraFx.Fx4BitMode));
        scope.AddVariable(new VariableMap("Transparant Writes", "bool", () => _emulator.VeraFx.TransparantWrites, () => _emulator.VeraFx.TransparantWrites));
        scope.AddVariable(new VariableMap("One-Byte Cycling", "bool", () => _emulator.VeraFx.OneByteCycling, () => _emulator.VeraFx.OneByteCycling));
        scope.AddVariable(new VariableMap("Two-Byte Cache Inc", "bool", () => _emulator.VeraFx.TwoByteCacheIncr, () => _emulator.VeraFx.TwoByteCacheIncr));
        scope.AddVariable(new VariableMap("Multiplier", "bool", () => _emulator.VeraFx.MultiplierEnable, () => _emulator.VeraFx.MultiplierEnable));
        scope.AddVariable(new VariableMap("Accumulator", "int", () => _emulator.VeraFx.Accumulator, () => _emulator.VeraFx.Accumulator));
        scope.AddVariable(new VariableMap("Accumulate Direction", "", () => _emulator.VeraFx.AccumulateDirection == 0 ? "Add" : "Subtract", () => _emulator.VeraFx.AccumulateDirection == 0 ? "Add" : "Subtract"));
        // positions and increments are 16.16 in the emulator, shown as pixels
        scope.AddVariable(new VariableMap("X Position", "", () => $"{(int)(_emulator.VeraFx.PositionX << 5) / (double)(1 << 21):0.###}", () => _emulator.VeraFx.PositionX));
        scope.AddVariable(new VariableMap("Y/X2 Position", "", () => $"{(int)(_emulator.VeraFx.PositionY << 5) / (double)(1 << 21):0.###}", () => _emulator.VeraFx.PositionY));
        scope.AddVariable(new VariableMap("X Increment", "", () => $"{(int)_emulator.VeraFx.IncrementX / 65536.0:0.###}", () => _emulator.VeraFx.IncrementX));
        scope.AddVariable(new VariableMap("Y/X2 Increment", "", () => $"{(int)_emulator.VeraFx.IncrementY / 65536.0:0.###}", () => _emulator.VeraFx.IncrementY));
        scope.AddVariable(new VariableMap("Tile Base", "uint", () => $"0x{_emulator.VeraFx.TileBase:X5}", () => _emulator.VeraFx.TileBase));
        scope.AddVariable(new VariableMap("Map Base", "uint", () => $"0x{_emulator.VeraFx.MapBase:X5}", () => _emulator.VeraFx.MapBase));
        scope.AddVariable(new VariableMap("Map Size", "int", () => $"{_emulator.VeraFx.MapSize}x{_emulator.VeraFx.MapSize}", () => _emulator.VeraFx.MapSize));
        scope.AddVariable(new VariableMap("Affine Clip", "bool", () => _emulator.VeraFx.AffineClip, () => _emulator.VeraFx.AffineClip));
        scope.AddVariable(new VariableMap("2-Bit Polygon", "bool", () => _emulator.VeraFx.TwoBitPolygon, () => _emulator.VeraFx.TwoBitPolygon));
        scope.AddVariable(new VariableMap("16-Bit Hop", "bool", () => _emulator.VeraFx.SixteenBitHop, () => _emulator.VeraFx.SixteenBitHop));

        scope = GetNewScope("Kernal");

        // R0-R15 are plain zero-page memory (no register-decode indirection like VERA/VIA), so the
        // setter just writes the two bytes directly - no resync story to worry about.
        scope.AddVariable(
            Register(
            new VariableChildren("Registers", () => "R0-R15",
                Enumerable.Range(0, 16).Select(KernalRegister).ToArray())));

        // read from fat32's cur_volume, see X16DirectoryTracker
        scope.AddVariable(
            Register(
            new VariableChildren("DOS",
                () => _directoryTracker?.Refresh() ?? X16Path.Root,
                new[]
                {
                    new VariableMap("Current Directory", "string", () => _directoryTracker?.Refresh() ?? X16Path.Root),
                    new VariableMap("Mounted", "bool", () => $"{_directoryTracker?.ReadVolume().Mounted}"),
                    new VariableMap("Root Cluster", "uint", () => $"0x{_directoryTracker?.ReadVolume().RootCluster:X8}"),
                    new VariableMap("Current Directory Cluster", "uint", () => $"0x{_directoryTracker?.ReadVolume().CwdCluster:X8}"),
                    new VariableMap("cur_volume", "ushort", () => $"0x{_directoryTracker?.CurVolumeAddress:X4}"),
                })));

        // the last SETLFS / SETNAM seen, used to match a LOAD to its debugger info
        scope.AddVariable(
            Register(
            new VariableChildren("Last File",
                () => _kernalFileState?.Path ?? "",
                new[]
                {
                    new VariableMap("SETNAM", "string", () => _kernalFileState?.SetNam ?? ""),
                    new VariableMap("Path", "string", () => _kernalFileState?.Path ?? ""),
                    new VariableMap("Exists", "bool", () => $"{_kernalFileState?.FileExists}"),
                    new VariableMap("Header Address", "ushort", () => _kernalFileState is { FileExists: true, FileTooShort: false } ? $"0x{_kernalFileState.HeaderAddress:X4}" : "None"),
                    new VariableMap("Logical File", "byte", () => $"{_kernalFileState?.LogicalFile}"),
                    new VariableMap("Device", "byte", () => $"{_kernalFileState?.Device}"),
                    new VariableMap("Secondary Address", "byte", () => $"{_kernalFileState?.SecondaryAddress}"),
                })));

        scope = GetNewScope("Display");

        scope.AddVariable(new VariableMap("Beam X", "ushort", () => $"{_emulator.Vera.Beam_X}", () => _emulator.Vera.Beam_X));
        scope.AddVariable(new VariableMap("Beam Y", "ushort", () => $"{_emulator.Vera.Beam_Y}", () => _emulator.Vera.Beam_Y));
        scope.AddVariable(new VariableMap("Beam Breakpoint Next", "ulong", () => _emulator.Vera.Beam_Breakpoint_Next == Emulator.BeamBreakpointNone ? "None" : $"x={_emulator.Vera.Beam_Breakpoint_Next % Emulator.BeamCyclesPerLine * 25 / 8}, y={_emulator.Vera.Beam_Breakpoint_Next / Emulator.BeamCyclesPerLine % Emulator.BeamHeight} (clock {_emulator.Vera.Beam_Breakpoint_Next})", () => _emulator.Vera.Beam_Breakpoint_Next));

        scope = GetNewScope("I2C");

        scope.AddVariable(new VariableMap("Previous Data", "", () => $"{((_emulator.I2c.Previous & 1) != 0 ? "DATA" : "____")} {((_emulator.I2c.Previous & 2) != 0 ? "CLK" : "___")}"));
        scope.AddVariable(new VariableMap("Direction", "", () => $"{(_emulator.I2c.ReadWrite == 0 ? "To SMC" : "From SMC")}"));
        scope.AddVariable(new VariableMap("Transmitting", "uint", () => $"0x{_emulator.I2c.Transmit:X2}", () => _emulator.I2c.Transmit));
        scope.AddVariable(new VariableMap("Mode", "uint", () => $"{_emulator.I2c.Mode}", () => _emulator.I2c.Mode));
        scope.AddVariable(new VariableMap("Address", "uint", () => $"0x{_emulator.I2c.Address:X2}", () => _emulator.I2c.Address));
        scope.AddVariable(new VariableMap("Data To Transmit", "bool", () => $"{_emulator.I2c.DataToTransmit != 0}", () => _emulator.I2c.DataToTransmit != 0));

        scope = GetNewScope("SMC");

        scope.AddVariable(new VariableMap("Data", "", () => _emulator.Smc.DataCount switch
        {
            0 => "Empty",
            1 => $"0x{_emulator.Smc.Data & 0xff:X2}",
            2 => $"0x{_emulator.Smc.Data & 0xff:X2} 0x{(_emulator.Smc.Data & 0xff00) >> 8:X2}",
            _ => $"0x{_emulator.Smc.Data & 0xff:X2} 0x{(_emulator.Smc.Data & 0xff00) >> 8:X2} 0x{(_emulator.Smc.Data & 0xff0000) >> 16:X2}",
        }));

        scope.AddVariable(new VariableMap("Last Offset", "uint", () => $"0x{_emulator.Smc.Offset:X2}", () => _emulator.Smc.Offset));
        scope.AddVariable(new VariableMap("LED", "uint", () => $"0x{_emulator.Smc.Led:X2}", () => _emulator.Smc.Led));
        scope.AddVariable(new VariableMap("Keyb Read Position", "uint", () => $"0x{_emulator.Smc.SmcKeyboard_ReadPosition:X2}", () => _emulator.Smc.SmcKeyboard_ReadPosition));
        scope.AddVariable(new VariableMap("Keyb Write Position", "uint", () => $"0x{_emulator.Smc.SmcKeyboard_WritePosition:X2}", () => _emulator.Smc.SmcKeyboard_WritePosition));
        scope.AddVariable(new VariableMap("Keyb No Data", "bool", () => $"{_emulator.Smc.SmcKeyboard_ReadNoData != 0}", () => _emulator.Smc.SmcKeyboard_ReadNoData != 0));

        scope = GetNewScope("UART");

        scope.AddVariable(new VariableMap("Divisor", "uint", () => $"{_emulator.Uart.Divisor}", () => _emulator.Uart.Divisor));
        scope.AddVariable(new VariableMap("Divisor Latch", "uint", () => $"{_emulator.Uart.DivisorLatch}", () => _emulator.Uart.DivisorLatch));
        scope.AddVariable(new VariableMap("Stop Bits", "uint", () => $"{_emulator.Uart.StopBits}", () => _emulator.Uart.StopBits));
        scope.AddVariable(new VariableMap("Parity", "uint", () => $"{_emulator.Uart.Parity}", () => _emulator.Uart.Parity));
        scope.AddVariable(new VariableMap("Receive Byte", "uint", () => $"0x{_emulator.Uart.ReceiveByte:X2}", () => _emulator.Uart.ReceiveByte));
        scope.AddVariable(new VariableMap("Rda Interrupt Enabled", "bool", () => $"{_emulator.Uart.InterruptRdaEnabled}", () => _emulator.Uart.InterruptRdaEnabled));
        scope.AddVariable(new VariableMap("Thre Interrupt Enabled", "bool", () => $"{_emulator.Uart.InterruptThreEnabled}", () => _emulator.Uart.InterruptThreEnabled));
        scope.AddVariable(new VariableMap("Fifo Trigger", "uint", () => $"{_emulator.Uart.FifoTrigger}", () => _emulator.Uart.FifoTrigger));
        scope.AddVariable(new VariableMap("Cpu Ticks", "uint", () => $"{_emulator.Uart.CpuTicks}", () => _emulator.Uart.CpuTicks));

        scope.AddVariable(new VariableMap("Inbound Empty", "bool", () => $"{_emulator.Uart.EmptyInbound}", () => _emulator.Uart.EmptyInbound));
        scope.AddVariable(new VariableMap("Inbound Read Index", "uint", () => $"{_emulator.Uart.ReadIndexInbound}", () => _emulator.Uart.ReadIndexInbound));
        scope.AddVariable(new VariableMap("Inbound Write Index", "uint", () => $"{_emulator.Uart.WriteIndexInbound}", () => _emulator.Uart.WriteIndexInbound));
        scope.AddVariable(Register(new VariableIndex("Inbound Buffer", GetUartInboundBuffer)));

        scope.AddVariable(new VariableMap("Outbound Empty", "bool", () => $"{_emulator.Uart.EmptyOutbound}", () => _emulator.Uart.EmptyOutbound));
        scope.AddVariable(new VariableMap("Outbound Read Index", "uint", () => $"{_emulator.Uart.ReadIndexOutbound}", () => _emulator.Uart.ReadIndexOutbound));
        scope.AddVariable(new VariableMap("Outbound Write Index", "uint", () => $"{_emulator.Uart.WriteIndexOutbound}", () => _emulator.Uart.WriteIndexOutbound));
        scope.AddVariable(Register(new VariableIndex("Outbound Buffer", GetUartOutboundBuffer)));

        scope.AddVariable(
            Register(
            new VariableChildren("ZiModem",
                () => _emulator.Uart.ZiModem.Connected ? "Connected" : "Not Connected",
                new[]
                {
                    new VariableMap("Connected", "bool", () => $"{_emulator.Uart.ZiModem.Connected}", () => _emulator.Uart.ZiModem.Connected),
                    new VariableMap("Data Available", "uint", () => $"{_emulator.Uart.ZiModem.DataAvailable}", () => _emulator.Uart.ZiModem.DataAvailable),
                    new VariableMap("Data Tx", "uint", () => $"{_emulator.Uart.ZiModem.DataTx}", () => _emulator.Uart.ZiModem.DataTx),
                    new VariableMap("Data Tx Error", "uint", () => $"{_emulator.Uart.ZiModem.DataTxError}", () => _emulator.Uart.ZiModem.DataTxError),
                    new VariableMap("Line Baud", "uint", () => $"{_emulator.Uart.ZiModem.LineBaud}", () => _emulator.Uart.ZiModem.LineBaud),
                    new VariableMap("Line Data Bits", "uint", () => $"{_emulator.Uart.ZiModem.LineDataBits}", () => _emulator.Uart.ZiModem.LineDataBits),
                    new VariableMap("Line Parity", "", () => $"{_emulator.Uart.ZiModem.LineParity}"),
                    new VariableMap("Line Stop Bits x10", "uint", () => $"{_emulator.Uart.ZiModem.LineStopBitsX10}", () => _emulator.Uart.ZiModem.LineStopBitsX10),
                    new VariableMap("Data Width", "uint", () => $"{_emulator.Uart.ZiModem.DataWidth}", () => _emulator.Uart.ZiModem.DataWidth),
                })));

        scope = GetNewScope("RTC");

        // worked out from the cpu clock, so it's the time the X16 would read now
        scope.AddVariable(new VariableMap("Date Time", "", () => $"{_emulator.RtcDateTime:yyyy-MM-dd HH:mm:ss}", () => _emulator.RtcDateTime));
        scope.AddVariable(new VariableMap("Running", "bool", () => _emulator.RtcRunning, () => _emulator.RtcRunning));
        scope.AddVariable(Register(new VariableIndex("NVRam", GetRtcnvRam)));

        scope = GetNewScope("VIA");

        // A In/Out Value and the Timer fields below write Emulator.Via.* (decoded state), same
        // reasoning as the VERA scope: via_init (Via.asm) re-encodes In/Out/Direction into PRA/ORA,
        // and the Timer1/2 counter+latch fields into memory, unconditionally on every emulator
        // run/step - so these edits reach memory just like a real CPU write would.
        //
        // "A Value" (raw Memory[0x9f01]) deliberately has no setter - it's the derived PRA byte
        // via_init recomputes from A In/Out/Direction every run, so an edit there would just be
        // silently overwritten next run, same reasoning as Rom Bank (Act).
        //
        // The "Interupt *" fields (and Timer1/2 Interupt) are backed by ViaState.Interrupt_* in
        // X16Emulator, which writes Memory[0x9f0e] directly - a fixed bit within a genuine memory
        // byte, so (unlike A Value above) there's no init routine to overwrite it. These setters
        // used to be `Memory[0x9f0e] |= ...` unconditionally, i.e. could set the bit but never
        // clear it - fixed in X16Emulator.cs (ViaState.SetMemoryBit) to properly AND/OR based on
        // the value, so it's now safe to expose here too.
        scope.AddVariable(new VariableMap("A In Value ", "", () => ViaByteDisplay(_emulator.Via.Register_A_InValue, '0', '1'), () => _emulator.Via.Register_A_InValue, setValue: value => SetRegister(value, p => _emulator.Via.Register_A_InValue = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("A Direction", "", () => ViaByteDisplay(_emulator.Via.Register_A_Direction, '^', 'v'), () => _emulator.Via.Register_A_Direction, setValue: value => SetRegister(value, p => _emulator.Via.Register_A_Direction = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("A Out Value", "", () => ViaByteDisplay(_emulator.Via.Register_A_OutValue, '0', '1'), () => _emulator.Via.Register_A_OutValue, setValue: value => SetRegister(value, p => _emulator.Via.Register_A_OutValue = unchecked((byte)p))));
        scope.AddVariable(new VariableMap("A Value    ", "", () => ViaByteDisplay(_emulator.Memory[0x9f01], '0', '1'), () => _emulator.Memory[0x9f01]));

        scope.AddVariable(new VariableMap("Timer1", "", () => _emulator.Via.Timer1_Counter.ToString(), () => _emulator.Via.Timer1_Counter, setValue: value => SetRegister(value, p => _emulator.Via.Timer1_Counter = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("Timer1 Continuous", "", () => _emulator.Via.Timer1_Continous.ToString(), () => _emulator.Via.Timer1_Continous, setValue: value => SetFlag(value, b => _emulator.Via.Timer1_Continous = b)));
        scope.AddVariable(new VariableMap("Timer1 Running", "", () => _emulator.Via.Timer1_Running.ToString(), () => _emulator.Via.Timer1_Running, setValue: value => SetFlag(value, b => _emulator.Via.Timer1_Running = b)));
        scope.AddVariable(new VariableMap("Timer1 Latch", "", () => _emulator.Via.Timer1_Latch.ToString(), () => _emulator.Via.Timer1_Latch, setValue: value => SetRegister(value, p => _emulator.Via.Timer1_Latch = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("Timer1 Interupt", "", () => _emulator.Via.Interrupt_Timer1.ToString(), () => _emulator.Via.Interrupt_Timer1, setValue: value => SetFlag(value, b => _emulator.Via.Interrupt_Timer1 = b)));
        scope.AddVariable(new VariableMap("Timer1 Pb7", "", () => _emulator.Via.Timer1_Pb7.ToString(), () => _emulator.Via.Timer1_Pb7, setValue: value => SetFlag(value, b => _emulator.Via.Timer1_Pb7 = b)));

        scope.AddVariable(new VariableMap("Timer2", "", () => _emulator.Via.Timer2_Counter.ToString(), () => _emulator.Via.Timer2_Counter, setValue: value => SetRegister(value, p => _emulator.Via.Timer2_Counter = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("Timer2 Running", "", () => _emulator.Via.Timer2_Running.ToString(), () => _emulator.Via.Timer2_Running, setValue: value => SetFlag(value, b => _emulator.Via.Timer2_Running = b)));
        scope.AddVariable(new VariableMap("Timer2 Latch", "", () => _emulator.Via.Timer2_Latch.ToString(), () => _emulator.Via.Timer2_Latch, setValue: value => SetRegister(value, p => _emulator.Via.Timer2_Latch = unchecked((ushort)p))));
        scope.AddVariable(new VariableMap("Timer2 Interupt", "", () => _emulator.Via.Interrupt_Timer2.ToString(), () => _emulator.Via.Interrupt_Timer2, setValue: value => SetFlag(value, b => _emulator.Via.Interrupt_Timer2 = b)));
        scope.AddVariable(new VariableMap("Timer2 Pulse Count", "", () => _emulator.Via.Timer2_PulseCount.ToString(), () => _emulator.Via.Timer2_PulseCount, setValue: value => SetFlag(value, b => _emulator.Via.Timer2_PulseCount = b)));

        scope.AddVariable(new VariableMap("Interupt Cb1", "", () => _emulator.Via.Interrupt_Cb1.ToString(), () => _emulator.Via.Interrupt_Cb1, setValue: value => SetFlag(value, b => _emulator.Via.Interrupt_Cb1 = b)));
        scope.AddVariable(new VariableMap("Interupt Cb2", "", () => _emulator.Via.Interrupt_Cb2.ToString(), () => _emulator.Via.Interrupt_Cb2, setValue: value => SetFlag(value, b => _emulator.Via.Interrupt_Cb2 = b)));
        scope.AddVariable(new VariableMap("Interupt Shift", "", () => _emulator.Via.Interrupt_ShiftRegister.ToString(), () => _emulator.Via.Interrupt_ShiftRegister, setValue: value => SetFlag(value, b => _emulator.Via.Interrupt_ShiftRegister = b)));
        scope.AddVariable(new VariableMap("Interupt Ca1", "", () => _emulator.Via.Interrupt_Ca1.ToString(), () => _emulator.Via.Interrupt_Ca1, setValue: value => SetFlag(value, b => _emulator.Via.Interrupt_Ca1 = b)));
        scope.AddVariable(new VariableMap("Interupt Ca2", "", () => _emulator.Via.Interrupt_Ca2.ToString(), () => _emulator.Via.Interrupt_Ca2, setValue: value => SetFlag(value, b => _emulator.Via.Interrupt_Ca2 = b)));


        scope.AddVariable(new VariableMap("IO 0x9f00 PRB", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f00], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f00]));
        scope.AddVariable(new VariableMap("IO 0x9f01 PRA", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f01], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f01]));
        scope.AddVariable(new VariableMap("IO 0x9f02 DRB", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f02], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f02]));
        scope.AddVariable(new VariableMap("IO 0x9f03 DRA", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f03], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f03]));
        scope.AddVariable(new VariableMap("IO 0x9f04 T1L", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f04], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f04]));
        scope.AddVariable(new VariableMap("IO 0x9f05 T1H", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f05], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f05]));
        scope.AddVariable(new VariableMap("IO 0x9f06 L1L", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f06], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f06]));
        scope.AddVariable(new VariableMap("IO 0x9f07 L1H", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f07], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f07]));
        scope.AddVariable(new VariableMap("IO 0x9f08 T2L", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f08], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f08]));
        scope.AddVariable(new VariableMap("IO 0x9f09 T2H", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f09], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f09]));
        scope.AddVariable(new VariableMap("IO 0x9f0a SR ", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f0a], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f0a]));
        scope.AddVariable(new VariableMap("IO 0x9f0b ACR", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f0b], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f0b]));
        scope.AddVariable(new VariableMap("IO 0x9f0c PCR", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f0c], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f0c]));
        scope.AddVariable(new VariableMap("IO 0x9f0d IFR", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f0d], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f0d]));
        scope.AddVariable(new VariableMap("IO 0x9f0e IER", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f0e], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f0e]));
        scope.AddVariable(new VariableMap("IO 0x9f0f ORA", "", () => $"0b{Convert.ToString(_emulator.Memory[0x9f0f], 2).PadLeft(8, '0')}", () => _emulator.Memory[0x9f0f]));


        scope = GetNewScope("SD Card");

        scope.AddVariable(new VariableMemory("Content", () => $"{_emulator.SdCard.Size} bytes", "sdcard", () => _emulator.SdCard.Image.ToArray()));        scope.AddVariable(new VariableMap("Last Sector Read", "uint", () => $"0x{_emulator.Spi.LastRead:X2}", () => _emulator.Spi.LastRead));
        scope.AddVariable(new VariableMap("Position", "uint", () => $"0x{_emulator.Spi.Position:X8}", () => _emulator.Spi.LastRead));
        scope.AddVariable(new VariableMap("Chip Select", "bool", () => _emulator.Spi.ChipSelect.ToString(), () => _emulator.Spi.ChipSelect));
        scope.AddVariable(new VariableMap("Auto TX", "bool", () => _emulator.Spi.AutoTx.ToString(), () => _emulator.Spi.AutoTx));
        scope.AddVariable(new VariableMap("Receive Count", "uint", () => $"0x{_emulator.Spi.ReceiveCount:X8}", () => _emulator.Spi.ReceiveCount));
        scope.AddVariable(new VariableMap("Send Count", "uint", () => $"0x{_emulator.Spi.SendCount:X8}", () => _emulator.Spi.SendCount));
        scope.AddVariable(new VariableMap("Send Length", "uint", () => $"0x{_emulator.Spi.SendLength:X8}", () => _emulator.Spi.SendLength));
        scope.AddVariable(new VariableMemory("Current Buffer", () => $"{_emulator.Spi.SendLength} bytes", "sdcardblock", () => _emulator.SpiOutboundBuffer.Slice(0, (int)_emulator.Spi.SendLength).ToArray()));
        scope.AddVariable(new VariableMap("Idle", "bool", () => _emulator.Spi.Idle.ToString(), () => _emulator.Spi.Idle));
        //scope.AddVariable(new VariableMap("Command Next", "byte", () => $"0x{_emulator.Spi.CommandNext:X2}", () => _emulator.Spi.CommandNext));
        scope.AddVariable(new VariableMap("Previous Value", "uint", () => $"0x{_emulator.Spi.PreviousValue:X8}", () => _emulator.Spi.PreviousValue));
        scope.AddVariable(new VariableMap("Previous Command", "byte", () => $"0x{_emulator.Spi.PreviousCommand:X2}", () => _emulator.Spi.PreviousCommand));


        AddLocalScope("Locals");

        // Registered empty here (like Locals) so it's visible immediately; RebuildGlobals
        // fills it in once something's actually been compiled.
        GetNewScope("Globals");
    }

    // Unlike Locals, this doesn't depend on the current stack frame - built once after a
    // successful compile (X16Debug.HandleLaunchRequest), not per scopes request. Safe to
    // call again on a relaunch: Clear() drops the previous tree first.
    public void RebuildGlobals(DebugableFileManager debugableFileManager)
    {
        var scope = GetNewScope("Globals");
        scope.Clear();

        var memory = new MemoryWrapper(() => _emulator.Memory.ToArray());
        var seen = new HashSet<CompilerVariables>();

        foreach (var file in debugableFileManager.GetBitMagicFilesToWrite())
        {
            if (file is not ICompiledBinaryFile binary)
                continue;

            var fileChildren = new List<IVariableItem>();

            foreach (var compilerScope in binary.State.ScopeFactory.AllScopes)
            {
                // Multiple compiled files can share the same CompileState (and so the same
                // Scopes) - only add each one once.
                if (!seen.Add(compilerScope.Variables))
                    continue;

                var node = BuildVariableTree(compilerScope.Variables, memory);
                if (node != null)
                    fileChildren.Add(Register(node));
            }

            // Each top-level project file compiles with its own ScopeFactory, so scope
            // names (e.g. the default "Main") are only unique within one file - two files
            // can easily both contribute a "Main". Group by binary.Name (the compiled
            // output's filename, which is unique per binary) so those scopes never collide
            // when flattened into this one shared Globals scope.
            if (fileChildren.Count > 0)
                scope.AddVariable(Register(new VariableChildren(binary.Name, () => "", fileChildren.ToArray())));
        }
    }

    // Mirrors DebuggerLocalVariables.SetLocalScope's own walk, but keeps the nesting
    // (Segment/Scope/Procedure are already one tree on CompilerVariables itself, see
    // Variables.Children) instead of flattening every ancestor into one list. Returns
    // null (and adds no node) for a scope with nothing to show, recursively - an empty
    // Procedure shouldn't leave a dead-end node in the tree, and a Scope whose only
    // content was empty Procedures shouldn't appear at all.
    private VariableChildren? BuildVariableTree(CompilerVariables variables, MemoryWrapper memory)
    {
        var children = new List<IVariableItem>();
        var segments = new List<string?>();

        foreach (var (key, value) in variables.Values)
        {
            if (!value.ShowInVariables())
                continue;

            var item = DebuggerLocalVariables.GetVariable(key, value, _expressionManager!, memory, _emulator, this);
            if (item != null)
            {
                children.Add(item);
                segments.Add((value as AsmVariable)?.Segment);
            }
        }

        children = GroupBySegment(children, segments, variables.Children.Select(i => i.Namespace));

        foreach (var child in variables.Children)
        {
            var childNode = BuildVariableTree(child, memory);
            if (childNode != null)
                children.Add(Register(childNode));
        }

        if (children.Count == 0)
            return null;

        return new VariableChildren(variables.Namespace, () => "", children.ToArray());
    }

    // Above this many variables in one scope, they are shown grouped by segment (eg a memory map include file with
    // ZEROPAGE, BSS and banked RAM variables), rather than as one long list. Display only, the variables keep
    // their names for expressions.
    internal const int GroupBySegmentThreshold = 16;

    private List<IVariableItem> GroupBySegment(List<IVariableItem> items, List<string?> segments, IEnumerable<string> siblingNames)
    {
        if (items.Count <= GroupBySegmentThreshold || segments.Where(i => i != null).Distinct().Count() < 2)
            return items;

        var names = new HashSet<string>(items.Select(i => i.Name).Concat(siblingNames));
        var toReturn = new List<IVariableItem>();

        foreach (var group in items.Zip(segments).GroupBy(i => i.Second))
        {
            if (group.Key == null)
            {
                toReturn.AddRange(group.Select(i => i.First));
                continue;
            }

            var name = names.Contains(group.Key) ? $"{group.Key} (segment)" : group.Key;
            toReturn.Add(Register(new VariableChildren(name, () => "", "segment", group.Select(i => i.First).ToArray())));
        }

        return toReturn;
    }

    // Shared by the CPU scope's register VariableMaps, and the VERA scope's decoded Emulator.Vera.*
    // properties - accepts plain decimal or "0x"/"$"-prefixed hex, whatever VSC's edit box holds,
    // same as IAsmVariable writes. Silently ignores unparsable text rather than throwing, since
    // SetVariable has no way to report a rejected edit back to VSC.
    //
    // Writing Emulator.Vera.* directly (rather than the underlying $9F20-$9F3F memory bytes) is
    // safe because vera_init (Vera.asm) re-encodes every one of these decoded fields back into
    // that memory range unconditionally on every emulator run/step - it's called at the top of
    // asm_func (Core.asm), before Vera.asm's own per-register write-trap handlers ever run. So a
    // debugger edit here is indistinguishable, next time the emulator resumes, from the CPU having
    // written the register itself. There's no such resync in the other direction (memory -> decoded
    // field only happens via those per-register write-trap handlers, which a raw memory edit never
    // triggers), which is why Vera.* is the side to write, not $9F20-$9F3F.
    private static void SetRegister(string text, Action<long> setValue)
    {
        if (IAsmVariableExtensions.TryParseInteger(text, out var parsed))
            setValue(parsed);
    }

    // Kernal R<index>, at $02 + index * 2.
    private VariableMap KernalRegister(int index)
    {
        var address = 0x02 + index * 2;
        return new VariableMap($"R{index}", "ushort", () => $"0x{_emulator.Memory[address] + (_emulator.Memory[address + 1] << 8):X4}", () => _emulator.Memory[address] + (_emulator.Memory[address + 1] << 8), setValue: value => SetR16(value, address));
    }

    // Kernal R0-R15's two bytes (little-endian, at lowAddress/lowAddress+1) - plain zero-page
    // memory, not a hardware register, so there's no decode/resync path to consider.
    private void SetR16(string text, int lowAddress) =>
        SetRegister(text, p =>
        {
            var value = unchecked((ushort)p);
            _emulator.Memory[lowAddress] = (byte)(value & 0xff);
            _emulator.Memory[lowAddress + 1] = (byte)(value >> 8);
        });

    // Layer0/1_TileWidth/Height are stored as a single 0/1 bit (vera_update_l0tilebase decodes bit 0
    // of $9F2F/$9F36), but displayed/edited as the actual pixel size to match what L0_CONFIG's
    // register documentation calls it. Only 8 and 16 are valid; anything else is ignored rather than
    // silently truncated into a nonsense bit value.
    private static void SetTileSize(string text, Action<byte> setValue)
    {
        if (!IAsmVariableExtensions.TryParseInteger(text, out var parsed))
            return;

        if (parsed == 8)
            setValue(0);
        else if (parsed == 16)
            setValue(1);
    }

    // Layer0/1_MapWidth/Height are stored as a 2-bit index (0-3), displayed/edited as the actual
    // tile-map size via GetMapSize's 32/64/128/256 table. Reject anything that isn't one of those
    // four values rather than writing a truncated/wrapped index.
    private static void SetMapSize(string text, Action<byte> setValue)
    {
        if (!IAsmVariableExtensions.TryParseInteger(text, out var parsed))
            return;

        var index = parsed switch
        {
            32 => 0,
            64 => 1,
            128 => 2,
            256 => 3,
            _ => -1
        };

        if (index >= 0)
            setValue((byte)index);
    }

    // Flags are presented with AttributesValue.IsBoolean, so VSC normally sends "True"/"False",
    // but also accept 0/1 (and hex) for anyone editing via the Debug Console.
    private static void SetFlag(string text, Action<bool> setValue)
    {
        if (bool.TryParse(text, out var value))
            setValue(value);
        else if (IAsmVariableExtensions.TryParseInteger(text, out var parsed))
            setValue(parsed != 0);
    }

    public int GetMapSize(int value) => value switch
    {
        0 => 32,
        1 => 64,
        2 => 128,
        3 => 256,
        _ => throw new Exception("Invalid map size value")
    };

    public IEnumerable<IVariableItem> GetRamBanks()
    {
        for (var i = 0; i < 256; i++)
        {
            yield return new VariableMemory($"Ram Bank {i}", () => "", $"rambank_{i}", () => _emulator.RamBank.Slice(0x2000 * i, 0x2000).ToArray());
        }
    }

    public IEnumerable<IVariableItem> GetRomBanks()
    {
        for (var i = 0; i < 256; i++)
        {
            yield return new VariableMemory($"Rom Bank {i}", () => "", $"rombank_{i}", () => _emulator.RomBank.Slice(0x4000 * i, 0x4000).ToArray());
        }
    }

    public (string Name, ICollection<Variable> Variables) GetRtcnvRam()
    {
        var toReturn = new List<Variable>();
        var i = 0x00;
        var data = _emulator.RtcNvram;

        while (i < data.Length)
        {
            toReturn.Add(new Variable($"0x{i:X2}", $"0x{data[i]:X2}", 0));
            i++;
        }

        return ("0x40 bytes", toReturn);
    }

    // Presents the 16-byte inbound/outbound UART ring buffers in logical order rather than
    // raw memory order: index 0 is the next byte to be read out (at ReadIndex), the last
    // entry is the most recently added byte (just behind WriteIndex).
    public (string Value, ICollection<Variable> Variables) GetUartInboundBuffer() =>
        GetUartRingBuffer(_emulator.Uart.BufferInbound, _emulator.Uart.ReadIndexInbound, _emulator.Uart.WriteIndexInbound, _emulator.Uart.EmptyInbound);

    public (string Value, ICollection<Variable> Variables) GetUartOutboundBuffer() =>
        GetUartRingBuffer(_emulator.Uart.BufferOutbound, _emulator.Uart.ReadIndexOutbound, _emulator.Uart.WriteIndexOutbound, _emulator.Uart.EmptyOutbound);

    private static (string Value, ICollection<Variable> Variables) GetUartRingBuffer(Span<byte> buffer, uint readIndex, uint writeIndex, bool empty)
    {
        var toReturn = new List<Variable>();

        if (!empty)
        {
            var read = (int)readIndex;
            var write = (int)writeIndex;
            var count = write > read ? write - read : write < read ? buffer.Length - read + write : buffer.Length;

            for (var i = 0; i < count; i++)
            {
                var b = buffer[(read + i) % buffer.Length];
                toReturn.Add(new Variable($"{i}", UartCharDisplay(b), 0));
            }
        }

        return (toReturn.Count == 0 ? "Empty" : $"{toReturn.Count} byte{(toReturn.Count == 1 ? "" : "s")}", toReturn);
    }

    private static string UartCharDisplay(byte value)
    {
        var c = (char)value;
        return char.IsAscii(c) && !char.IsControl(c) ? $"0x{value:X2} '{c}'" : $"0x{value:X2}";
    }

    private static string ViaByteDisplay(byte input, char zeroValue, char oneValue)
    {
        var sb = new StringBuilder();

        sb.Append((input & 0b10000000) == 0 ? zeroValue : oneValue);
        sb.Append(' ');
        sb.Append((input & 0b01000000) == 0 ? zeroValue : oneValue);
        sb.Append(' ');
        sb.Append((input & 0b00100000) == 0 ? zeroValue : oneValue);
        sb.Append(' ');
        sb.Append((input & 0b00010000) == 0 ? zeroValue : oneValue);
        sb.Append(' ');
        sb.Append((input & 0b00001000) == 0 ? zeroValue : oneValue);
        sb.Append(' ');
        sb.Append((input & 0b00000100) == 0 ? zeroValue : oneValue);
        sb.Append(' ');
        sb.Append((input & 0b00000010) == 0 ? zeroValue : oneValue);
        sb.Append(' ');
        sb.Append((input & 0b00000001) == 0 ? zeroValue : oneValue);
        return sb.ToString();
    }

    private static string GetColourDepth(int inp) => inp switch
    {
        0 => "1",
        1 => "2",
        2 => "4",
        3 => "8",
        _ => "??"
    };

    private static string GetT256C(bool t256c) =>
        t256c ? " T256C " : " ";
}

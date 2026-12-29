using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.Decompiler;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Emulator;
using CodingSeb.ExpressionEvaluator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using static BitMagic.X16Debugger.BreakpointsUpdatedEventArgs;
using static BitMagic.X16Emulator.Emulator.VeraState;

namespace BitMagic.X16Debugger;

internal record class BreakpointState(SourceBreakpoint? SourceBreakpoint, Breakpoint Breakpoint) { public int HitCount { get; internal set; } = 0; }

internal class BreakpointManager
{
    private readonly Dictionary<int, List<MemoryBreakpointMap>> _memoryExecutionBreakpoints = new();
    private readonly Dictionary<int, List<MemoryBreakpointMap>> _instructionBreakpoints = new();

    // keyed on debugger address
    private readonly Dictionary<int, BreakpointState> _breakpoints = new();
    //private readonly Dictionary<int, int> _breakpointHitCount = new();
    private readonly Emulator _emulator;
    private readonly IdManager _idManager;
    private readonly DisassemblerManager _disassemblerManager;
    private readonly DebugableFileManager _debugableFileManager;
    private ExpressionManager? _expressionManager;

    // Function breakpoints
    private readonly List<VsyncBreakpoint> _vsyncBreakpoints = new();
    private readonly List<VramReadWriteBreakpoint> _vramReadWriteBreakpoints = new();
    private readonly List<BeamBreakpoint> _beamBreakpoints = new();

    // Cpu clock when the emulator was last resumed. A beam exit fires every entry the beam passed since then (several if
    // they're closer than one instruction), and the asm's index can't tell us which as vsync may have reset it in the
    // same instruction.
    private ulong _beamRunStartClock = 0;

    // a one shot beam position from clicking the Frame Control image, see BeamScrub.cs. It isn't one of VSCode's
    // breakpoints, so there's nothing to wait for before running, and it's cleared whenever the emulator stops.
    private uint? _scrubOffset;

    public event EventHandler<BreakpointsUpdatedEventArgs>? BreakpointsUpdated;

    private readonly HashSet<int> _debuggerBreakpoints = new(); // breakpoints which the debugger rely on.

    internal BreakpointManager(Emulator emulator,
        IdManager idManager, DisassemblerManager disassemblerManager,
        DebugableFileManager debugableFileManager)
    {
        _emulator = emulator;
        _idManager = idManager;
        _disassemblerManager = disassemblerManager;
        _debugableFileManager = debugableFileManager;
    }

    internal void SetExpressionManager(ExpressionManager expressionManager)
    {
        _expressionManager = expressionManager;
    }

    public HashSet<int> DebuggerBreakpoints => _debuggerBreakpoints;

    public IEnumerable<VramReadWriteBreakpoint> VramReadWriteBreakpoints => _vramReadWriteBreakpoints;
    public IEnumerable<VsyncBreakpoint> VsyncBreakpoinst => _vsyncBreakpoints;
    public IEnumerable<BeamBreakpoint> BeamBreakpoints => _beamBreakpoints;

    public void UpdateBreakpoints(IEnumerable<Breakpoint> breakpoints, BreakpointsUpdatedType updateType)
    {
        if (BreakpointsUpdated != null)
            BreakpointsUpdated.Invoke(this, new BreakpointsUpdatedEventArgs() { Breakpoints = breakpoints.ToArray(), UpdateType = updateType });
    }

    public void SetDebuggerBreakpoints()
    {
        foreach (var debuggerAddress in _debuggerBreakpoints)
        {
            var (address, bank) = AddressFunctions.GetAddressBank(debuggerAddress);

            var currentBank = address >= 0xc000 ? _emulator.Memory[0x01] : _emulator.Memory[0x00];
            var (primaryAddress, secondAddress) = AddressFunctions.GetMemoryLocations(bank, address);

            // only set local breakpoint if we're in the right bank
            if (primaryAddress < 0xa000 || bank == currentBank)
                SetFlags(address);

            if (secondAddress != 0)
                SetFlags(secondAddress);
        }

        void SetFlags(int offset) => _emulator.Breakpoints[offset] = (_emulator.Breakpoints[offset] & CodeSettings.NeedsMask) | DebugConstants.SystemBreakpoint;
    }

    // Instruction breakpoints, and breakpoints on lines of the disassembly views, are set by address: "stop when the CPU
    // executes $0812", whatever is loaded there. So unlike the breakpoints that belong to a loaded file's source, a LOAD
    // over them doesn't remove them. Set when a load keeps one, so the next stop re-checks them against the new code.
    private bool _addressBreakpointsNeedRefresh;

    private IEnumerable<(int SourceId, MemoryBreakpointMap Map)> AddressBreakpoints() =>
        _instructionBreakpoints.SelectMany(kv => kv.Value.Select(m => (kv.Key, m)))
            .Concat(_memoryExecutionBreakpoints.SelectMany(kv => kv.Value.Select(m => (kv.Key, m))));

    private static string NoInstructionMessage(int address) =>
        $"No instruction starts at ${address:X4}. It's kept, and will be checked again when code is loaded here.";

    // Called when a file is loaded over a range of memory (see DebugWrapper.FileLoaded and X16Debug's LOAD handling).
    // Address breakpoints in the range are kept, see _addressBreakpointsNeedRefresh.
    public List<Breakpoint> ClearBreakpoints(int debuggerAddress, int length)
    {
        var toReturn = new List<Breakpoint>();
        var keep = AddressBreakpoints()
            .Select(b => AddressFunctions.GetDebuggerAddress(b.Map.Address, b.Map.RamBank, b.Map.RomBank))
            .ToHashSet();

        for (var i = 0; i < length; i++)
        {
            if (keep.Contains(debuggerAddress))
            {
                _addressBreakpointsNeedRefresh = true;

                // but what the code needed of the CPU goes with it
                var (kept, keptRam, keptRom) = AddressFunctions.GetMachineAddress(debuggerAddress);
                var (keptOffset, keptSecond) = AddressFunctions.GetMemoryLocations(keptRam > 0 ? keptRam : keptRom, kept);
                _emulator.Breakpoints[keptOffset] &= (1u << CodeSettings.Shift) - 1;
                if (keptSecond != 0)
                    _emulator.Breakpoints[keptSecond] &= (1u << CodeSettings.Shift) - 1;

                debuggerAddress = AddressFunctions.IncrementDebuggerAddress(debuggerAddress);
                continue;
            }

            if (_breakpoints.ContainsKey(debuggerAddress))
            {
                var bp = _breakpoints[debuggerAddress].Breakpoint;
                bp.Verified = false;
                toReturn.Add(bp);
                _breakpoints.Remove(debuggerAddress);
            }

            //if (_breakpointHitCount.ContainsKey(i))
            //    _breakpointHitCount.Remove(i);

            var (address, ramBank, romBank) = AddressFunctions.GetMachineAddress(debuggerAddress);
            var (offset, secondOffset) = AddressFunctions.GetMemoryLocations(ramBank > 0 ? ramBank : romBank, address);

            var breakpointValue = _debuggerBreakpoints.Contains(debuggerAddress) ? DebugConstants.SystemBreakpoint : 0;

            _emulator.Breakpoints[offset] = breakpointValue;
            if (secondOffset != 0)
                _emulator.Breakpoints[secondOffset] = breakpointValue;

            if (_breakpoints.ContainsKey(debuggerAddress))
                _breakpoints.Remove(debuggerAddress);

            debuggerAddress = AddressFunctions.IncrementDebuggerAddress(debuggerAddress);
        }

        return toReturn;
    }

    // Sets or clears the breakpoint at an address, leaving anything else there: the line's .log, .exception, .nostop and so
    // on belong to the code, so stay until something else is loaded over it.
    private void SetBreakpointValue(int address, uint value) =>
        _emulator.Breakpoints[address] = (_emulator.Breakpoints[address] & ~(DebugConstants.Breakpoint | DebugConstants.SystemBreakpoint)) | value;

    public void ClearBreakpoints(DebugWrapper wrapper)
    {
        foreach (var bp in wrapper.Breakpoints)
        {
            if (bp.PrimaryAddress != 0)
                SetBreakpointValue(bp.PrimaryAddress, _emulator.Breakpoints[bp.PrimaryAddress] & DebugConstants.SystemBreakpoint);
            if (bp.SecondaryAddress != 0)
                SetBreakpointValue(bp.SecondaryAddress, _emulator.Breakpoints[bp.SecondaryAddress] & DebugConstants.SystemBreakpoint);

            var thisAddress = bp.SecondaryAddress == 0 ? bp.PrimaryAddress : bp.SecondaryAddress;
            if (_breakpoints.ContainsKey(thisAddress))
                _breakpoints.Remove(thisAddress);
        }
    }

    // Called when the emulator stops. After a load has kept address breakpoints (see ClearBreakpoints), re-check them
    // against the code now in memory: whether an instruction starts at the address, and which line of its disassembly
    // view that is now, as the view is regenerated and lines move. Clients are sent a 'changed' event for each that moved
    // or changed state.
    public void RefreshAddressBreakpoints()
    {
        if (!_addressBreakpointsNeedRefresh)
            return;

        _addressBreakpointsNeedRefresh = false;

        var changed = new List<Breakpoint>();
        var updated = new HashSet<int>();

        foreach (var (sourceId, map) in AddressBreakpoints().ToList())
        {
            var decompiledFile = _idManager.GetObject<DecompileReturn>(sourceId);
            if (decompiledFile == null)
                continue;

            if (updated.Add(sourceId))
                decompiledFile.UpdateContent().GetAwaiter().GetResult();

            var line = decompiledFile.Items
                .Where(i => i.Value.Address == map.Address && i.Value.HasInstruction)
                .Select(i => (int?)i.Key)
                .FirstOrDefault();

            var breakpoint = map.Breakpoint;
            var wasVerified = breakpoint.Verified;
            var oldLine = breakpoint.Line;

            breakpoint.Verified = line != null;
            breakpoint.Message = line != null ? null : NoInstructionMessage(map.Address);

            // only the disassembly view's breakpoints have a line, instruction breakpoints are just an address
            if (line != null && breakpoint.Line != null)
                breakpoint.Line = line;

            if (breakpoint.Verified != wasVerified || breakpoint.Line != oldLine)
                changed.Add(breakpoint);
        }

        if (changed.Count > 0)
            UpdateBreakpoints(changed, BreakpointsUpdatedType.Changed);
    }

    // Called when a file is loaded, this is used by the wrapper to construct its Breakpoint list.
    public List<Breakpoint> CreateBitMagicBreakpoints(int debuggerAddress, DebugWrapper wrapper, DebugableFileManager fileManager)
    {
        var toReturn = new List<Breakpoint>();
        // Breakpoints are placed in code, but we need to find where those places map to.
        // SourceBreakpoint are placed in code from VSCode
        // Breakpoint is the response, which we return as it will need to be sent to VSCode

        // Go through the file and hunt for breakpoints in the parents wrapper.
        // Can't use the actual parent, as these are not wrapped.       
        for (var i = 0; i < wrapper.ParentMap.Count; i++)
        {
            if (wrapper.ParentMap[i].relativeId != -1)
            {
                foreach (var b in wrapper.FindParentBreakpoints(i, fileManager))
                {
                    toReturn.Add(b.Breakpoint);
                    b.Breakpoint.Verified = true;

                    // set breakpoint in memory
                    var breakpointValue = _debuggerBreakpoints.Contains(debuggerAddress) ? DebugConstants.SystemBreakpoint + DebugConstants.Breakpoint : DebugConstants.Breakpoint;

                    var (_, bank) = AddressFunctions.GetAddressBank(debuggerAddress);

                    var (address, secondAddress) = AddressFunctions.GetMemoryLocations(debuggerAddress);
                    var currentBank = address >= 0xc000 ? _emulator.RomBankAct : _emulator.RamBankAct;

                    b.PrimaryAddress = address;
                    b.SecondaryAddress = secondAddress;

                    if (address < 0xa000 || bank == currentBank)
                        SetBreakpointValue(address, breakpointValue);

                    if (secondAddress != 0)
                        SetBreakpointValue(secondAddress, breakpointValue);

                    var thisAddress = secondAddress == 0 ? address : secondAddress;
                    if (!_breakpoints.ContainsKey(thisAddress))
                        _breakpoints.Add(thisAddress, new BreakpointState(b.SourceBreakpoint, b.Breakpoint));
                }
            }
            debuggerAddress = AddressFunctions.IncrementDebuggerAddress(debuggerAddress);
        }
        return toReturn;
    }

    // Called when VSCode sets a breakpoint
    public List<Breakpoint> HandleSetBreakpointsBitmagic(SetBreakpointsArguments arguments, DebugWrapper wrapper)
    {
        ClearBreakpoints(wrapper);
        wrapper.Breakpoints.Clear();

        var toReturn = new List<Breakpoint>();

        foreach (var sbp in arguments.Breakpoints)
        {
            var added = false;
            foreach (var (debuggerAddress, loaded) in wrapper.FindUltimateAddresses(sbp.Line - 1, _debugableFileManager))
            {
                var breakpoint = sbp.ConvertBreakpoint(arguments.Source, loaded, _idManager);

                // set system bit
                var breakpointValue = _debuggerBreakpoints.Contains(debuggerAddress) ? DebugConstants.SystemBreakpoint + DebugConstants.Breakpoint : DebugConstants.Breakpoint;

                var (_, bank) = AddressFunctions.GetAddressBank(debuggerAddress);

                var (address, secondAddress) = AddressFunctions.GetMemoryLocations(debuggerAddress);

                if (loaded)
                {
                    var currentBank = address >= 0xc000 ? _emulator.RomBankAct : _emulator.RamBankAct;

                    if (address < 0xa000 || bank == currentBank)
                        SetBreakpointValue(address, breakpointValue);

                    if (secondAddress != 0)
                        SetBreakpointValue(secondAddress, breakpointValue);

                    var thisAddress = secondAddress == 0 ? address : secondAddress;
                    if (!_breakpoints.ContainsKey(thisAddress))
                        _breakpoints.Add(thisAddress, new BreakpointState(sbp, breakpoint));
                }

                added = true;
                wrapper.Breakpoints.Add(new BreakpointPair(breakpoint, sbp, address, secondAddress));
                toReturn.Add(breakpoint);
            }

            if (!added)
            {
                var breakpoint = sbp.ConvertBreakpoint(arguments.Source, false, _idManager);
                wrapper.Breakpoints.Add(new BreakpointPair(breakpoint, sbp, 0, 0));
                toReturn.Add(breakpoint);
            }
        }

        return toReturn;
    }

    public SetBreakpointsResponse HandleSetBreakpointsRequest(SetBreakpointsArguments arguments)
    {
        /// NEW CODE

        arguments.Source.Path = arguments.Source.Path.FixFilename();

        var f = _debugableFileManager.GetFileSource(arguments.Source);

        if (f != null) // can have files with breakpoints that are not part of the project
        {
            var bps = HandleSetBreakpointsBitmagic(arguments, f);

            return new SetBreakpointsResponse(bps) { Breakpoints = bps };
        }

        /// END

        // -----------------------------------------------------------------------------------------------------------
        // this isn't a BitMagic breakpoint, so set on the decompiled memory source.

        var toReturn = new SetBreakpointsResponse();

        var sourceId = arguments.Source.SourceReference ?? 0;
        var decompiledFile = _idManager.GetObject<DecompileReturn>(sourceId);

        if (decompiledFile != null && decompiledFile.Path != arguments.Source.Path)
            decompiledFile = null;

        // if the id doesn't match, find it by its path, eg a breakpoint VS Code restores from an earlier session. An
        // unnamed ROM bank that hasn't been used yet is created.
        if (decompiledFile == null && _disassemblerManager.GetByPath(arguments.Source.Path) is DecompileReturn byPath)
        {
            decompiledFile = byPath;
            sourceId = decompiledFile.ReferenceId ?? 0;
        }

        if (_memoryExecutionBreakpoints.ContainsKey(sourceId))
        {
            foreach (var breakpoint in _memoryExecutionBreakpoints[sourceId])
            {
                // Need to ensure system breakpoints are set
                var debuggerAddress = AddressFunctions.GetDebuggerAddress(breakpoint.Address, breakpoint.RamBank, breakpoint.RomBank);
                var breakpointValue = _debuggerBreakpoints.Contains(debuggerAddress) ? DebugConstants.SystemBreakpoint : 0;

                var (offset, secondOffset) = AddressFunctions.GetMemoryLocations(breakpoint.RamBank > 0 ? breakpoint.RamBank : breakpoint.RomBank, breakpoint.Address);

                SetBreakpointValue(offset, breakpointValue);
                if (secondOffset != 0)
                    SetBreakpointValue(secondOffset, breakpointValue);

                var thisAddress = secondOffset == 0 ? offset : secondOffset;
                if (_breakpoints.ContainsKey(thisAddress))
                    _breakpoints.Remove(thisAddress);
            }

            _memoryExecutionBreakpoints[sourceId].Clear();
        }
        else
        {
            _memoryExecutionBreakpoints.Add(sourceId, new List<MemoryBreakpointMap>());
        }

        if (decompiledFile != null)
        {
            foreach (var sourceBreakpoint in arguments.Breakpoints)
            {
                // ROM banks are disassembled the first time they're used
                if (decompiledFile.RequireUpdate || decompiledFile.Items.Count == 0)
                    decompiledFile.UpdateContent().GetAwaiter().GetResult();

                if (!decompiledFile.Items.ContainsKey(sourceBreakpoint.Line))
                {
                    continue;
                }

                var thisLine = decompiledFile.Items[sourceBreakpoint.Line];

                var breakpoint = new Breakpoint
                {
                    Source = decompiledFile.AsSource(),
                    Line = sourceBreakpoint.Line,
                    Verified = true,
                    Id = _idManager.GetId()
                };

                var debuggerAddress = AddressFunctions.GetDebuggerAddress(thisLine.Address, decompiledFile.RamBank, decompiledFile.RomBank);
                var breakpointValue = _debuggerBreakpoints.Contains(debuggerAddress) ? DebugConstants.SystemBreakpoint + DebugConstants.Breakpoint : DebugConstants.Breakpoint;

                //breakpoint.InstructionReference = AddressFunctions.GetDebuggerAddressString(debuggerAddress, decompiledFile.RamBank, decompiledFile.RomBank);

                var toAdd = new MemoryBreakpointMap(thisLine.Address, decompiledFile.RamBank, decompiledFile.RomBank, breakpoint);
                _memoryExecutionBreakpoints[sourceId].Add(toAdd);

                var bank = thisLine.Address >= 0xc000 ? decompiledFile.RomBank : decompiledFile.RamBank;
                var currentBank = thisLine.Address >= 0xc000 ? _emulator.Memory[0x01] : _emulator.Memory[0x00];
                var (address, secondAddress) = AddressFunctions.GetMemoryLocations(bank, thisLine.Address);

                // only set local breakpoint if we're in the right bank
                if (address < 0xa000 || bank == currentBank)
                    SetBreakpointValue(address, breakpointValue);

                if (secondAddress != 0)
                    SetBreakpointValue(secondAddress, breakpointValue);

                var thisAddress = secondAddress == 0 ? address : secondAddress;
                if (!_breakpoints.ContainsKey(thisAddress))
                    _breakpoints.Add(thisAddress, new BreakpointState(sourceBreakpoint, breakpoint));
            }
        }

        toReturn.Breakpoints.AddRange(_memoryExecutionBreakpoints[sourceId].Select(i => i.Breakpoint));


        return toReturn;
    }

    // Each request holds every instruction breakpoint, so the old ones are all cleared first, whichever disassembly
    // they're in.
    private void ClearInstructionBreakpoints()
    {
        foreach (var i in _instructionBreakpoints.Values.SelectMany(i => i))
        {
            var da = AddressFunctions.GetDebuggerAddress(i.Address, i.RamBank, i.RomBank);
            var breakpointValue = _debuggerBreakpoints.Contains(da) ? DebugConstants.SystemBreakpoint : 0;

            var (offset, secondOffset) = AddressFunctions.GetMemoryLocations(i.Address >= 0xc000 ? i.RomBank : i.RamBank, i.Address);

            SetBreakpointValue(offset, breakpointValue);
            if (secondOffset != 0)
                SetBreakpointValue(secondOffset, breakpointValue);

            var thisAddress = secondOffset == 0 ? offset : secondOffset;
            _breakpoints.Remove(thisAddress);
        }

        _instructionBreakpoints.Clear();
    }

    public SetInstructionBreakpointsResponse HandleSetInstructionBreakpointsRequest(SetInstructionBreakpointsArguments arguments)
    {
        var toReturn = new SetInstructionBreakpointsResponse();

        ClearInstructionBreakpoints();

        foreach (var b in arguments.Breakpoints)
        {
            var debuggerAddress = Convert.ToInt32(b.InstructionReference, 16);
            debuggerAddress += b.Offset ?? 0;

            var (address, ramBank, romBank) = AddressFunctions.GetMachineAddress(debuggerAddress);

            var name = _disassemblerManager.GetName(address, ramBank, romBank);
            var decompiledFile = _disassemblerManager.GetByPath(name);
            if (decompiledFile == null)
            {
                var breakpoint = new Breakpoint()
                {
                    Id = _idManager.GetId(),
                    Verified = false,
                    Message = "Cannot locate decompiled data.",
                    InstructionReference = b.InstructionReference,
                    Offset = b.Offset
                };

                toReturn.Breakpoints.Add(breakpoint);
                continue;
            }

            if (decompiledFile.ReferenceId == null)
            {
                var breakpoint = new Breakpoint()
                {
                    Id = _idManager.GetId(),
                    Verified = false,
                    Message = "Decompiled file has no reference ID.",
                    InstructionReference = b.InstructionReference,
                    Offset = b.Offset
                };

                toReturn.Breakpoints.Add(breakpoint);
                continue;
            }

            var sourceId = decompiledFile.ReferenceId ?? 0;

            if (!_instructionBreakpoints.ContainsKey(sourceId))
                _instructionBreakpoints.Add(sourceId, new List<MemoryBreakpointMap>());

            // not disassembled yet, eg breakpoints sent before the disassembly view has been opened
            if (decompiledFile.RequireUpdate || decompiledFile.Items.Count == 0)
                decompiledFile.UpdateContent().GetAwaiter().GetResult();

            // Armed even when no instruction starts here yet: it's set by address, so the code it's for may well not be
            // loaded yet (eg set at the entry stop, before a program has loaded). RefreshAddressBreakpoints verifies it
            // once something is loaded over it.
            var found = decompiledFile.Items.Values.Any(i => i.Address == address && i.HasInstruction);

            // Needs an id: clients match a 'changed' breakpoint event to the breakpoint by it (see RefreshAddressBreakpoints)
            var instructionBreakpoint = new Breakpoint()
            {
                Id = _idManager.GetId(),
                Verified = found,
                Message = found ? null : NoInstructionMessage(address),
                InstructionReference = b.InstructionReference,
                Offset = b.Offset,
                Source = decompiledFile.AsSource()
            };

            toReturn.Breakpoints.Add(instructionBreakpoint);

            var toAdd = new MemoryBreakpointMap(address, decompiledFile.RamBank, decompiledFile.RomBank, instructionBreakpoint);
            _instructionBreakpoints[sourceId].Add(toAdd);

            var breakpointValue = _debuggerBreakpoints.Contains(debuggerAddress) ? DebugConstants.SystemBreakpoint + DebugConstants.Breakpoint : DebugConstants.Breakpoint;

            var bank = address >= 0xc000 ? decompiledFile.RomBank : decompiledFile.RamBank;
            var currentBank = address >= 0xc000 ? _emulator.Memory[0x01] : _emulator.Memory[0x00];
            var (lowAddress, secondAddress) = AddressFunctions.GetMemoryLocations(bank, address);

            // only set local breakpoint if we're in the right bank
            if (lowAddress < 0xa000 || bank == currentBank)
                SetBreakpointValue(address, breakpointValue);

            if (secondAddress != 0)
                SetBreakpointValue(secondAddress, breakpointValue);

            var thisAddress = secondAddress == 0 ? address : secondAddress;
            if (!_breakpoints.ContainsKey(thisAddress))
                _breakpoints.Add(thisAddress, new BreakpointState(null, instructionBreakpoint));
        }

        return toReturn;
    }

    // function breakpoints are used to set data breakpoints on vram, as well as frame breaks
    public SetFunctionBreakpointsResponse HandleFunctionBreakpointsRequest(SetFunctionBreakpointsArguments arguments)
    {
        var toReturn = new SetFunctionBreakpointsResponse();

        _vramReadWriteBreakpoints.Clear();
        _vsyncBreakpoints.Clear();
        _emulator.Vera.Frame_Count_Breakpoint = 0xffffffff; // disarmed, SetVsyncBreakpoint re-arms it for any that are still set
        _beamBreakpoints.Clear();

        // clear out VRAM Breakpoints
        for (var i = 0; i < 0x20000; i++)
        {
            _emulator.VramBreakpoints[i] = 0;
        }

        foreach (var b in arguments.Breakpoints)
        {
            bool added = false;

            try
            {
                _expressionManager!.EvaluateExpression(b.Name, (object? _, FunctionEvaluationEventArg e) =>
                {
                    var breakpoint = e.Name switch
                    {
                        "vram" => SetVramBreakpoint(e),
                        "vsync" => SetVsyncBreakpoint(e),
                        "beam" => SetBeamBreakpoint(e, false),
                        "line" => SetBeamBreakpoint(e, true),
                        _ => new Breakpoint()
                        {
                            Id = _idManager.GetId(),
                            Message = $"Unknown breakpoint function '{e.Name}'.",
                            Verified = false
                        }
                    };

                    if (breakpoint != null)
                    {
                        toReturn.Breakpoints.Add(breakpoint);
                        added = true;
                    }

                    e.FunctionReturnedValue = true;
                });
            }
            catch (Exception e)
            {
                added = true;
                toReturn.Breakpoints.Add(new Breakpoint() { Id = _idManager.GetId(), Message = e.Message, Verified = false });
            }

            if (!added)
                toReturn.Breakpoints.Add(new Breakpoint() { Id = _idManager.GetId(), Message = "Not a breakpoint function.", Verified = false });
        }

        ApplyBeamBreakpoints();

        return toReturn;
    }

    /// <summary>
    /// Call just before resuming the emulator.
    /// </summary>
    public void BeamRunStarting() => _beamRunStartClock = _emulator.Clock;

    public void SetScrubTarget(int x, int y)
    {
        _scrubOffset = Emulator.BeamOffset(x, y);
        ApplyBeamBreakpoints();
    }

    public void ClearScrubTarget()
    {
        if (_scrubOffset == null)
            return;

        _scrubOffset = null;
        ApplyBeamBreakpoints();
    }

    /// <summary>
    /// The beam has passed the scrub target since the emulator was resumed.
    /// </summary>
    public bool ScrubTargetHit() => _scrubOffset is uint offset && Passed(offset);

    private void ApplyBeamBreakpoints() =>
        _emulator.SetBeamBreakpoints(_beamBreakpoints.Select(i => i.Offset).Concat(_scrubOffset is uint offset ? [offset] : []));

    // cycles since the offset's last occurrence, which may have been in the previous frame
    private bool Passed(uint offset) =>
        (_emulator.CurrentBeamOffset + Emulator.BeamCyclesPerFrame - offset) % Emulator.BeamCyclesPerFrame < _emulator.Clock - _beamRunStartClock;

    /// <summary>
    /// Arms the vsync breakpoint for the current frame, after the frame count has been changed by restoring a snapshot.
    /// The beam breakpoints are re-armed by the emulator.
    /// </summary>
    public void RearmVsyncBreakpoint()
    {
        var currentFrame = _emulator.Vera.Frame_Count;
        var next = _vsyncBreakpoints.Where(i => i.FrameNumber == 0 || i.FrameNumber > currentFrame).OrderBy(i => i.FrameNumber).FirstOrDefault();

        if (next == null)
            _emulator.Vera.Frame_Count_Breakpoint = 0xffffffff;
        else if (next.FrameNumber == 0)
            _emulator.Vera.Frame_Count_Breakpoint = currentFrame + 1;
        else
            _emulator.Vera.Frame_Count_Breakpoint = next.FrameNumber;
    }

    /// <summary>
    /// The beam breakpoints the beam has passed since the emulator was resumed, usually one.
    /// </summary>
    public List<BeamBreakpoint> GetBeamBreakpointsHit()
    {
        return _beamBreakpoints.Where(i => Passed(i.Offset)).ToList();
    }

    private Breakpoint? SetVramBreakpoint(FunctionEvaluationEventArg evaluateArgs)
    {
        var toReturn = new Breakpoint();
        toReturn.Id = _idManager.GetId();

        if (evaluateArgs.Args.Count == 0)
        {
            toReturn.Message = "Invalid parameters.";
            toReturn.Verified = false;
            return toReturn;
        }

        int address;
        int length = 1;
        try
        {
            address = evaluateArgs.EvaluateArg<int>(0);
        }
        catch (Exception e)
        {
            toReturn.Message = e.Message;
            toReturn.Verified = false;
            return toReturn;
        }

        var breakpointType = VeraBreakpointType.Read | VeraBreakpointType.Write;

        if (evaluateArgs.Args.Count >= 2)
        {
            var secondParam = evaluateArgs.EvaluateArg(1);

            if (secondParam is string sparam)
                breakpointType = ParseVramBreakpointType(sparam);

            // a range, the end is exclusive
            if (secondParam is int iparam)
            {
                var first = Math.Min(address, iparam);
                var second = Math.Max(address, iparam);
                address = first;
                length = Math.Max(1, second - first);
            }
        }

        if (evaluateArgs.Args.Count >= 3)
        {
            var thirdParam = evaluateArgs.EvaluateArg(2);

            if (thirdParam is string sparam)
                breakpointType = ParseVramBreakpointType(sparam);
        }

        if (breakpointType == 0)
        {
            toReturn.Message = "Needs \"R\", \"W\" or \"RW\" for read, write or both.";
            toReturn.Verified = false;
            return toReturn;
        }

        if (address < 0 || address >= 0x20000)
        {
            toReturn.Message = $"VRAM address 0x{address:X} is outside 0x00000 to 0x1FFFF.";
            toReturn.Verified = false;
            return toReturn;
        }

        length = Math.Min(length, 0x20000 - address);

        if (length == 1)
            toReturn.Message = $"VRAM 0x{address:X5} for{((breakpointType & VeraBreakpointType.Read) != 0 ? " Read" : "")}{((breakpointType & VeraBreakpointType.Write) != 0 ? " Write" : "")}";
        else
            toReturn.Message = $"VRAM 0x{address:X5} -> 0x{address + length:X5} ({length} bytes) for{((breakpointType & VeraBreakpointType.Read) != 0 ? " Read" : "")}{((breakpointType & VeraBreakpointType.Write) != 0 ? " Write" : "")}" ;

        toReturn.Verified = true;

        var toAdd = new VramReadWriteBreakpoint(new BreakpointState(null, toReturn), address, length, breakpointType);
        toAdd.Apply(_emulator);

        _vramReadWriteBreakpoints.Add(toAdd);

        return toReturn;
    }

    private static VeraBreakpointType ParseVramBreakpointType(string value) =>
        (VeraBreakpointType)(
            (value.Contains('R', StringComparison.OrdinalIgnoreCase) ? (int)VeraBreakpointType.Read : 0) +
            (value.Contains('W', StringComparison.OrdinalIgnoreCase) ? (int)VeraBreakpointType.Write : 0));

    private Breakpoint? SetVsyncBreakpoint(FunctionEvaluationEventArg evaluateArgs)
    {
        var toReturn = new Breakpoint();

        toReturn.Id = _idManager.GetId();
        toReturn.Verified = true;
        uint frameNumber = 0;

        if (evaluateArgs.Args.Count == 0)
        {
            // always set
            _emulator.Vera.Frame_Count_Breakpoint = _emulator.State.Frame_Count + 1;
            toReturn.Message = $"VSYNC on the next frame {_emulator.State.Frame_Count + 1}";
        }
        else
        {
            frameNumber = (uint)evaluateArgs.EvaluateArg<int>(0);
            toReturn.Message = $"VSYNC on frame {frameNumber}";

            if (_emulator.Vera.Frame_Count_Breakpoint > frameNumber || _emulator.Vera.Frame_Count_Breakpoint <= _emulator.Vera.Frame_Count)
                _emulator.Vera.Frame_Count_Breakpoint = frameNumber;
        }

        var toAdd = new VsyncBreakpoint(new BreakpointState(null, toReturn), frameNumber);

        _vsyncBreakpoints.Add(toAdd);

        return toReturn;
    }

    // beam(x, y) or line(y), positions are in the full 800x525 beam space
    private Breakpoint? SetBeamBreakpoint(FunctionEvaluationEventArg evaluateArgs, bool lineOnly)
    {
        var toReturn = new Breakpoint();
        toReturn.Id = _idManager.GetId();

        if (evaluateArgs.Args.Count != (lineOnly ? 1 : 2))
        {
            toReturn.Message = lineOnly ? "Invalid parameters, expected line(y)." : "Invalid parameters, expected beam(x, y).";
            toReturn.Verified = false;
            return toReturn;
        }

        int x, y;
        try
        {
            x = lineOnly ? 0 : evaluateArgs.EvaluateArg<int>(0);
            y = evaluateArgs.EvaluateArg<int>(lineOnly ? 0 : 1);
        }
        catch (Exception e)
        {
            toReturn.Message = e.Message;
            toReturn.Verified = false;
            return toReturn;
        }

        if (x < 0 || x >= Emulator.BeamWidth || y < 0 || y >= Emulator.BeamHeight)
        {
            toReturn.Message = $"Beam position out of range, x must be 0-{Emulator.BeamWidth - 1} and y 0-{Emulator.BeamHeight - 1}.";
            toReturn.Verified = false;
            return toReturn;
        }

        // positions that land on the same cpu cycle share a table entry
        var offset = Emulator.BeamOffset(x, y);

        if (!_beamBreakpoints.Any(i => i.Offset == offset) && _beamBreakpoints.Select(i => i.Offset).Distinct().Count() >= Emulator.BeamBreakpointCount)
        {
            toReturn.Message = $"Maximum of {Emulator.BeamBreakpointCount} beam breakpoint positions.";
            toReturn.Verified = false;
            return toReturn;
        }

        toReturn.Message = lineOnly ? $"Beam on line {y}" : $"Beam at x={x}, y={y}";
        toReturn.Verified = true;

        _beamBreakpoints.Add(new BeamBreakpoint(new BreakpointState(null, toReturn), x, y));

        return toReturn;
    }

    public List<MemoryBreakpointMap> MemoryBreakpoints(int sourceId)
    {
        if (_memoryExecutionBreakpoints.ContainsKey(sourceId))
            return _memoryExecutionBreakpoints[sourceId];

        return new List<MemoryBreakpointMap>(0);
    }

    /// <summary>
    /// Gets a breakpoint and the times its been hit this run. Important: Increments the hitcount.
    /// </summary>
    /// <param name="address"></param>
    /// <param name="ramBank"></param>
    /// <param name="romBank"></param>
    /// <returns></returns>
    public (BreakpointState? BreakpointState, uint BreakpointValue) GetCurrentBreakpoint(int address, int ramBank, int romBank)
    {
        var (_, secondAddress) = AddressFunctions.GetMemoryLocations(address >= 0xc000 ? romBank : ramBank, address);

        var thisAddress = secondAddress == 0 ? address : secondAddress;

        if (_breakpoints.ContainsKey(thisAddress))
        {
            var bps = _breakpoints[thisAddress];
            bps.HitCount++;
            return (bps, _emulator.Breakpoints[address]);
        }

        return (null, _emulator.Breakpoints[address]);
    }

    public void Clear()
    {
        _memoryExecutionBreakpoints.Clear();
        _instructionBreakpoints.Clear();
        _beamBreakpoints.Clear();
        _scrubOffset = null;
        _emulator.SetBeamBreakpoints([]);

        // just to be sure
        for (var i = 0; i < _emulator.Breakpoints.Length; i++)
        {
            _emulator.Breakpoints[i] = 0;
        }
    }

    public void SetNonSourceBreakpoints(IEnumerable<int> breakpoints)
    {
        foreach (var address in breakpoints)
        {
            var machineAddress = AddressFunctions.GetMachineAddress(address);

            var breakpointValue = _debuggerBreakpoints.Contains(address) ? DebugConstants.SystemBreakpoint + DebugConstants.Breakpoint : DebugConstants.Breakpoint;

            var bank = address >= 0xc000 ? machineAddress.RomBank : machineAddress.RamBank;
            var currentBank = address >= 0xc000 ? _emulator.Memory[0x01] : _emulator.Memory[0x00];
            var (lowAddress, secondAddress) = AddressFunctions.GetMemoryLocations(bank, address);

            // only set local breakpoint if we're in the right bank
            if (lowAddress < 0xa000 || bank == currentBank)
                SetBreakpointValue(address, breakpointValue);

            if (secondAddress != 0)
                SetBreakpointValue(secondAddress, breakpointValue);
        }
    }
}

internal class VramReadWriteBreakpoint
{
    public BreakpointState BreakpointState { get; }
    public int Address { get; }
    public int Length { get; }
    public VeraBreakpointType BreakpointType { get; }

    public VramReadWriteBreakpoint(BreakpointState breakpoint, int address, int lenght, VeraBreakpointType breakpointType)
    {
        BreakpointState = breakpoint;
        Address = address;
        Length = lenght;
        BreakpointType = breakpointType;
    }

    public void Apply(Emulator emulator)
    {
        for (var i = Address; i < Address + Length; i++)
        {
            emulator.VramBreakpoints[i] = (byte)((byte)BreakpointType | emulator.VramBreakpoints[i]);
        }
    }
}

internal class VsyncBreakpoint
{
    public BreakpointState BreakpointState { get; }
    public uint FrameNumber { get; set; }

    public VsyncBreakpoint(BreakpointState breakpoint, uint frameNumber)
    {
        BreakpointState = breakpoint;
        FrameNumber = frameNumber;
    }
}

internal class BeamBreakpoint
{
    public BreakpointState BreakpointState { get; }
    public int X { get; }
    public int Y { get; }
    public uint Offset => Emulator.BeamOffset(X, Y); // cpu cycles from the start of the vsync line

    public BeamBreakpoint(BreakpointState breakpoint, int x, int y)
    {
        BreakpointState = breakpoint;
        X = x;
        Y = y;
    }
}


internal class BitMagicBreakpointMap
{
    public Breakpoint Breakpoint { get; }
    public IOutputData? Source { get; set; }

    internal BitMagicBreakpointMap(Breakpoint breakpoint, IOutputData? source)
    {
        Breakpoint = breakpoint;
        Source = source;
    }
}

internal class MemoryBreakpointMap
{
    public int Address { get; }
    public int RamBank { get; }
    public int RomBank { get; }
    public Breakpoint Breakpoint { get; }

    public MemoryBreakpointMap(int address, int ramBank, int romBank, Breakpoint breakpoint)
    {
        Address = address;
        RamBank = ramBank;
        RomBank = romBank;
        Breakpoint = breakpoint;
    }
}

internal static class SouceBreakpointExtensions
{
    internal static Breakpoint ConvertBreakpoint(this SourceBreakpoint breakpoint, Source source, bool verified, IdManager idManager)
    {
        return new Breakpoint()
        {
            Line = breakpoint.Line,
            Id = idManager.GetId(),
            Source = source,
            Verified = verified
        };
    }
}

public class BreakpointsUpdatedEventArgs : EventArgs
{
    public Breakpoint[]? Breakpoints { get; set; }
    public BreakpointsUpdatedType UpdateType { get; set; } = BreakpointsUpdatedType.Changed;

    public enum BreakpointsUpdatedType
    {
        New,
        Changed,
        Removed
    }
}

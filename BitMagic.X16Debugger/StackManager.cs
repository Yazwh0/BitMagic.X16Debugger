using BitMagic.Common;
using BitMagic.Common.Address;
using BitMagic.Compiler;
using BitMagic.Decompiler;
using BitMagic.X16Debugger.DebugableFiles;
using BitMagic.X16Debugger.Extensions;
using BitMagic.X16Emulator;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using System.Collections.Generic;
using System.Net;


namespace BitMagic.X16Debugger;

internal class StackManager
{
    private const uint _interrupt = 0xffffffff;
    private const uint _nmi = 0xfffffffe;

    private readonly Emulator _emulator;
    private bool _invalid = true;
    private string _value = "";
    private readonly ICollection<Variable> _data = new List<Variable>();

    private readonly IdManager _idManager;
    private readonly List<StackFrameState> _callStack = new List<StackFrameState>();

    private readonly SourceMapManager _sourceMapManager;
    private readonly DisassemblerManager _dissassemblerManager;
    private readonly DebugableFileManager _debugableFileManager;

    public StackManager(Emulator emulator, IdManager idManager, SourceMapManager sourceMapManager, DisassemblerManager disassemblerManager, DebugableFileManager debugableFileManager)
    {
        _emulator = emulator;
        _idManager = idManager;
        _sourceMapManager = sourceMapManager;
        _dissassemblerManager = disassemblerManager;
        _debugableFileManager = debugableFileManager;
    }

    public (string Value, ICollection<Variable> Variables) GetStack()
    {
        if (_invalid)
            GenerateStackVariables();

        return (_value, _data);
    }

    private void GenerateStackVariables()
    {
        var first = _emulator.Cpu.StackSlot(0) + 1;
        var count = _emulator.Cpu.StackEnd - first;

        if (count == 0)
        {
            _value = "No entries";
            _data.Clear();
            return;
        }

        if (count == 1)
            _value = $"1 entry";
        else
            _value = $"{count:##0} entries";

        _data.Clear();

        var stack = _emulator.Memory.Slice(_emulator.Cpu.StackStart + first, count);

        for (var i = 0; i < stack.Length; i++)
            _data.Add(new Variable()
            {
                Name = i.ToString(),
                Type = "byte",
                PresentationHint = new VariablePresentationHint() { Kind = VariablePresentationHint.KindValue.Data },
                Value = $"0x{stack[i]:X2}",
            });

        _invalid = false;
    }

    public void Invalidate()
    {
        _invalid = true;
    }

    public IEnumerable<StackFrameState> CallStack => _callStack;

    /// <summary>
    /// Why the emulator last stopped, so the call stack can show the STP or BRK that stopped it.
    /// </summary>
    public Emulator.EmulatorResult? StopReason { get; set; }

    private const string BrkPrefix = "BRK: ";

    // data stored in the stack info has the ram\rom bank switched to how the debugger address.
    public void GenerateCallStack()
    {
        _callStack.Clear();

        var frames = GenerateFrames().ToList();
        var previousPc = (_emulator.Pc - 1) & 0xffff;
        var ramBank = _emulator.Memory[0x00];
        var romBank = _emulator.Memory[0x01];

        StackItem top;

        if (_emulator.CpuWaiting && _emulator.GetFlowAt(previousPc) == InstructionFlow.Wait)
        {
            // while waiting on a WAI the Pc has already moved past it, so show the WAI as that's where the cpu is
            top = new StackItem("> WAI: ", previousPc, ramBank, romBank);
        }
        else if (StopReason == Emulator.EmulatorResult.DebugOpCode && _emulator.GetFlowAt(previousPc) == InstructionFlow.Stop)
        {
            // the Pc has moved past the STP, show the STP itself
            top = new StackItem("> STP: ", previousPc, ramBank, romBank);
        }
        else if (StopReason == Emulator.EmulatorResult.BrkHit && frames.Count != 0 && frames[0].Prefix == BrkPrefix)
        {
            // the Pc is already in the IRQ handler, show the BRK, which is the latest frame on the stack
            top = frames[0] with { Prefix = "> " + BrkPrefix, ReturnsTo = null };
            frames.RemoveAt(0);
        }
        else
        {
            top = new StackItem("> ", _emulator.Pc, ramBank, romBank);
        }

        _callStack.Add(GenerateFrame(top));
        _callStack.AddRange(frames.Select(GenerateFrame));
    }

    private IEnumerable<StackItem> GenerateFrames()
    {
        // walk down the stack looking for calls, interrupts, breaks and nmi
        var sp = _emulator.Cpu.StackSlot(0) + 1;
        var end = _emulator.Cpu.StackEnd;
        uint prev = 0;
        while (sp < end)
        {
            var stackInfo = _emulator.StackInfo[sp];
            sp++;

            if (prev == stackInfo || stackInfo == 0)
                continue;

            prev = stackInfo;

            if (stackInfo == _interrupt || stackInfo == _nmi)
            {
                // the flags, the address (with the banks as the info for its low byte), then the 65816's program bank in native mode
                var bankInfo = _emulator.StackInfo[sp] >> 16;
                var iramBank = bankInfo & 0xff;
                var iromBank = (bankInfo & 0xff00) >> 8;
                var lastSlot = sp + 1;
                if (lastSlot + 1 < end && _emulator.StackInfo[lastSlot + 1] == stackInfo &&
                    (lastSlot + 2 >= end || (_emulator.StackInfo[lastSlot + 2] & 0xffff) != 0xffff || _emulator.StackInfo[lastSlot + 2] >= _nmi))
                    lastSlot++;

                yield return new StackItem(stackInfo == _interrupt ? "INT: " : "NMI: ", StackWord(sp), (int)iramBank, (int)iromBank, lastSlot);

                sp = lastSlot + 1;
                prev = 0;
                continue;
            }

            var (opCode, address, ramBank, romBank) = GetOpCode(stackInfo);

            var instruction = _emulator.GetCpuDefinition().GetInstruction([opCode]);
            var first = sp - 1;

            if (instruction?.Flow == InstructionFlow.Call)
            {
                // it's the address of its last byte that's pushed
                yield return new StackItem("", address, ramBank, romBank, first + instruction.ReturnSize - 1,
                    address + instruction.Length, StackWord(first) + 1);
            }
            else if (instruction?.Flow == InstructionFlow.SoftwareInterrupt)
            {
                // the flags are below the address, and the 65816's program bank is above it in native mode
                var lastSlot = first + 2;
                if (lastSlot + 1 < end && _emulator.StackInfo[lastSlot + 1] == stackInfo)
                    lastSlot++;

                yield return new StackItem($"{instruction.Code}: ", address, ramBank, romBank, lastSlot, address + 2, StackWord(first + 1));
            }
        }
    }

    // Sets a breakpoint on the caller on the stack breakpoint list. If no called can be found, it will do nothing.
    public StackItem? SetBreakpointOnCaller(byte breakpointType = 0x01)
    {
        var first = GenerateFrames().FirstOrDefault();

        if (first == null)
            return null;

        _emulator.StackBreakpoints[first.ReturnSlot] = breakpointType;

        return first;
    }

    // Sets a breakpoint on the caller on the stack breakpoint list. If no called can be found, it will do nothing.
    public StackItem? SetBreakpointOnManagedCaller(byte breakpointType = 0x01)
    {
        foreach (var frame in GenerateFrames())
        {
            var debuggerAddress = AddressFunctions.GetDebuggerAddress(frame.Address, frame.RamBank, frame.RomBank);

            var instruction = _sourceMapManager.GetSourceMap(debuggerAddress);

            if (instruction != null)
            {
                _emulator.StackBreakpoints[frame.ReturnSlot] = breakpointType;

                return frame;
            }
        }

        return null;
    }

    private int StackWord(int slot)
    {
        var address = _emulator.Cpu.StackStart + slot;
        return _emulator.Memory[address & 0xffff] + (_emulator.Memory[(address + 1) & 0xffff] << 8);
    }

    private StackFrameState GenerateFrame(StackItem parameters)
    {
        var (prefix, address, ramBank, romBank, _, expected, returnsTo) = parameters;

        var addressString = AddressFunctions.GetDebuggerAddressDisplayString(address, ramBank, romBank);

        if (returnsTo != null && ((expected ^ returnsTo) & 0xffff) != 0)
        {
            addressString = $"({addressString} -> {returnsTo & 0xffff:X4})";
        }
        else
        {
            addressString = $"({addressString})";
        }

        var frame = new StackFrame();
        var toReturn = new StackFrameState(frame);
        frame.Id = _idManager.GetId(); // ???
        frame.InstructionPointerReference = AddressFunctions.GetDebuggerAddressString(address, ramBank, romBank);

        var debuggerAddress = AddressFunctions.GetDebuggerAddress(address, ramBank, romBank);

        var instruction = _sourceMapManager.GetSourceMap(debuggerAddress);

        ///// NEW
        if (instruction != null) // this is a bitmagic procedure, instruction is from the generated bmasm.
        {
            var sourceFile = _sourceMapManager.GetSourceFile(debuggerAddress);
            if (sourceFile != null)
            {
                // need to find the intermediary file, not the end file so we can pull the procedure name
                var wrapper = _debugableFileManager.GetWrapper(sourceFile);

                if (wrapper != null)
                {
                    var binaryFile = wrapper.Source as IBinaryFile ?? throw new Exception("wrapper source isn't a binary file.");

                    // this is the correct line
                    
                    if (!instruction.CanStep)
                    {
                        frame.Name = $"{prefix}??? {addressString} (Data)";

                        // set the source to memory
                        var (memorySource, memorylineNumber) = GetSource(address, ramBank, romBank);

                        frame.Source = memorySource;
                        frame.Line = memorylineNumber;
                        return toReturn;
                    }

                    frame.Name = $"{prefix}{instruction.Scope.Name} {addressString}";
                    toReturn.Scope = instruction.Scope;

                    //debuggerAddress = 0x18a563;

                    // todo: calcualte the offset in the binary file for the current address.
                    var line = AddressFunctions.GetOffsetFromDebuggerAddress(binaryFile.BaseAddress, debuggerAddress);

                    //debuggerAddress - binaryFile.BaseAddress
                    var (source, lineNumber) = wrapper.FindUltimateSource(line, _debugableFileManager);

                    if (source != null)
                    {
                        frame.Source = source.AsSource();
                        frame.Line = lineNumber + 1;
                        return toReturn;
                    }
                }
            }
        }
        else
        {
            /////

            //if (instruction != null)
            //{
            //    var line = instruction.Line as Line; // this is the correct line
            //    if (line == null)
            //    {
            //        frame.Name = $"{prefix}??? {addressString} (Data)";
            //        var (memorySource, memorylineNumber) = GetSource(address, ramBank, romBank);

            //        frame.Source = memorySource;
            //        frame.Line = memorylineNumber;
            //        return toReturn;
            //    }
            //    else
            //    {
            //        frame.Name = $"{prefix}{line.Procedure.Name} {addressString}";
            //        toReturn.Line = line;
            //    }

            //    var source = line.Source.SourceFile;
            //    var lineNumber = instruction.Line.Source.LineNumber - 1; // what comes out of bitmagic is 1 based.
            //    if (line.Source.SourceFile != null && source is ProcessResult)
            //    {   // we're in a mapped file, find the actual line in the source
            //        var mappedSource = source as ProcessResult; // process result appears to be out by 1 for libraries
            //        source = new BitMagicProjectFile(mappedSource.Source.Map[lineNumber].SourceFilename);
            //        lineNumber = mappedSource.Source.Map[lineNumber].Line + 1;
            //    }

            //    frame.Line = lineNumber;
            //    frame.Source = new Source()
            //    {
            //        Name = Path.GetFileName(source.Name),
            //        Path = source.Path,
            //        SourceReference = source.ReferenceId,
            //        Origin = source.Origin.ToString()
            //    };
            //}
            //else
            //{
            //// hunt backward for a symbol6
            var thisAddress = debuggerAddress;
            string? huntSymbol = null;
            for (var i = 0; i < 256; i++) // 256 is a bit arbitary...?
            {
                if ((thisAddress & 0xff0000) != ((thisAddress - 1) & 0xff0000))
                {
                    break;
                }

                huntSymbol = _sourceMapManager.GetSymbol(thisAddress);
                if (!string.IsNullOrWhiteSpace(huntSymbol))
                    break;

                thisAddress--;
            }

            huntSymbol = string.IsNullOrWhiteSpace(huntSymbol) ? "???" : $"{huntSymbol} +0x{debuggerAddress - thisAddress:X2}"; // todo adjust 

            frame.Name = $"{prefix}{huntSymbol} {addressString}";
            var (source, lineNumber) = GetSource(address, ramBank, romBank);
            frame.Source = source;
            frame.Line = lineNumber;
            //}
        }

        return toReturn;
    }

    private (Source? Source, int LineNumber) GetSource(int address, int ramBank, int romBank)
    {
        var sourceId = _dissassemblerManager.GetDisassemblyId(address, ramBank, romBank);
        if (sourceId != 0)
        {
            var sourceFile = _idManager.GetObject<DecompileReturn>(sourceId);
            if (sourceFile != null)
            {
                var lineNumber = 0;
                if (!sourceFile.Items.Any())
                {
                    sourceFile.GetContent(); // force disassembly
                }

                foreach (var i in sourceFile.Items.Where(i => i.Value.HasInstruction))
                {
                    if (i.Value.Address >= address)
                    {
                        lineNumber = i.Key;
                        break;
                    }
                }

                return (new Source()
                {
                    Name = sourceFile.Name,
                    Path = sourceFile.Path,
                    Origin = sourceFile.Origin.ToString(),
                    SourceReference = sourceFile.ReferenceId
                }, lineNumber);
            }
        }

        return (null, 0);
    }

    private (byte OpCode, int Address, int RamBank, int RomBank) GetOpCode(uint stackInfo)
    {
        var rawAddress = stackInfo & 0xffff;

        if (rawAddress >= 0xc000)
        {
            var romBank = (int)((stackInfo & 0xff000000) >> 24);
            return (_emulator.RomBank[romBank * 0x4000 + (int)rawAddress - 0xc000], (int)rawAddress, 0, romBank);
        }

        if (rawAddress >= 0xa000)
        {
            var ramBank = (int)((stackInfo & 0xff0000) >> 16);
            return (_emulator.RamBank[ramBank * 0x2000 + (int)rawAddress - 0xa000], (int)rawAddress, ramBank, 0);

        }

        return (_emulator.Memory[(int)rawAddress], (int)rawAddress, 0, 0);
    }
}

/// <summary>
/// A call or interrupt on the stack. ReturnSlot is where the last byte its return pulls is, as an index into the emulator's
/// StackInfo and StackBreakpoints. ReturnsTo is where the stack says it'll go back to, and Expected where it should.
/// </summary>
internal record StackItem(string Prefix, int Address, int RamBank, int RomBank, int ReturnSlot = -1, int? Expected = null, int? ReturnsTo = null);

public class StackFrameState
{
    public StackFrame StackFrame { get; }
    public IScope? Scope { get; internal set; } = null;

    public StackFrameState(StackFrame stackFrame)
    {
        StackFrame = stackFrame;
    }
}
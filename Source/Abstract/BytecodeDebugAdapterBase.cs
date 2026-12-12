using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Vibrissa;
using Vibrissa.Generators.Bytecode;
using Vibrissa.Compiler;
using Vibrissa.Parsing;
using Vibrissa.Runtime;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Vibrissa.Runtime.Bytecode;
using Vibrissa.Runtime.Debug;
using Vibrissa.Parsing.AST;

namespace Vibrissa.DebugHost;

public abstract partial class BytecodeDebugAdapterBase : DebugAdapterBase
{
    protected readonly Lock SyncLock = new();
    protected UniqueIds BreakpointIds;

    protected readonly Logger _log;
    protected readonly ExtLogger _extLog;
    protected abstract bool IsStopped { get; }
    protected RuntimeException? CrashReason;
    protected bool NoDebug;

    protected Logger Log => Protocol.IsRunning ? _extLog : _log;

    protected abstract CompilerResult Compiled { get; }
    protected abstract ReadOnlyProcessorState Processor { get; }
    protected abstract CompiledDebugInformation DebugInformation { get; }

    protected readonly Dictionary<Uri, List<Breakpoint>> _invalidBreakpoints = new();
    protected readonly Dictionary<Uri, List<CompiledBreakpoint>> _breakpoints = new();
    protected readonly List<(Breakpoint Breakpoint, InstructionBreakpoint InstructionBreakpoint, int Address)> _instructionBreakpoints = new();

    protected class CompiledBreakpoint
    {
        public Breakpoint Breakpoint { get; }
        public int Instruction { get; }
        public SourceBreakpoint SourceBreakpoint { get; }
        public string Condition { get; }
        public string HitCondition { get; }
        public string? LogMessage { get; }
        public int HitCount { get; set; }

        public CompiledBreakpoint(Breakpoint breakpoint, int instruction, SourceBreakpoint sourceBreakpoint, string condition, string hitCondition, string? logMessage)
        {
            Breakpoint = breakpoint;
            Instruction = instruction;
            SourceBreakpoint = sourceBreakpoint;
            Condition = condition;
            HitCondition = hitCondition;
            LogMessage = logMessage;
        }
    }

    protected readonly struct FetchedVariable
    {
        public readonly StackElementInformation Value;

        public FetchedVariable(StackElementInformation value) => Value = value;
    }

    protected enum FetchedScopeKind
    {
        ReturnValue,
        Locals,
        Arguments,
        Internals,
        Globals,
    }

    protected readonly struct FetchedScope
    {
        public readonly int Id;
        public readonly FetchedScopeKind Kind;
        public readonly ImmutableArray<FetchedVariable> Variables;
        public readonly SourceCodeLocation Location;

        public FetchedScope(int id, FetchedScopeKind kind, ImmutableArray<FetchedVariable> variables, SourceCodeLocation location)
        {
            Id = id;
            Kind = kind;
            Variables = variables;
            Location = location;
        }
    }

    protected readonly struct FetchedFrame
    {
        public readonly int Id;
        public readonly CallTraceItem Raw;
        public readonly FunctionInformation Function;
        public readonly ImmutableArray<ScopeInformation> RawScopes;
        public readonly ImmutableArray<FetchedScope> Scopes;
        public readonly FetchedVariable? GlobalVariablesAddress;

        public FetchedFrame(int id, CallTraceItem raw, FunctionInformation function, ImmutableArray<ScopeInformation> rawScopes, ImmutableArray<FetchedScope> scopes, FetchedVariable? globalVariablesAddress)
        {
            Id = id;
            Raw = raw;
            Function = function;
            RawScopes = rawScopes;
            Scopes = scopes;
            GlobalVariablesAddress = globalVariablesAddress;
        }
    }

    protected readonly List<FetchedFrame> StackFrames = new();
    protected readonly List<(GeneralType Type, int Id, int Address, string ParentName)> IndirectVariables = new();
    protected UniqueIds CurrentUniqueIds;

    public BytecodeDebugAdapterBase(Stream stdIn, Stream stdOut, Logger log)
    {
        InitializeProtocolClient(stdIn, stdOut);
        _log = log;
        _extLog = new ExtLogger(Protocol);
    }

    protected virtual void ResetSession()
    {
        StackFrames.Clear();
        IndirectVariables.Clear();
        CrashReason = null;
    }

    protected virtual void DisposeSession()
    {
        ResetSession();

        _invalidBreakpoints.Clear();
        _breakpoints.Clear();
        _instructionBreakpoints.Clear();
        NoDebug = false;
    }

    protected Variable ToVariable(int address, GeneralType type, ReadOnlySpan<byte> memory, string name, ref UniqueIds ids)
    {
        if (!StatementCompiler.FindSize(type, out int size, out _, CodeGeneratorForMain.DefaultCompilerSettings.RuntimeInfo))
        {
            return new Variable()
            {
                Type = type.ToString(),
                Value = "?",
            };
        }
        else
        {
            return ToVariable(new Range<int>(address, address + size), type, memory, name, ref ids);
        }
    }

    protected static bool TryGetInteger(Range<int> address, ReadOnlySpan<byte> memory, GeneralType type, out int integer)
    {
        integer = default;
        if (type.FinalValue is not PrimitiveType primitiveType) return false;

        switch (primitiveType.Type)
        {
            case PrimitiveTypeKind.U8:
                integer = memory.Get<byte>(address.Start);
                return true;
            case PrimitiveTypeKind.I8:
                integer = memory.Get<sbyte>(address.Start);
                return true;
            case PrimitiveTypeKind.U16:
                integer = memory.Get<ushort>(address.Start);
                return true;
            case PrimitiveTypeKind.I16:
                integer = memory.Get<short>(address.Start);
                return true;
            case PrimitiveTypeKind.U32:
                integer = (int)memory.Get<uint>(address.Start);
                return true;
            case PrimitiveTypeKind.I32:
                integer = memory.Get<int>(address.Start);
                return true;
            case PrimitiveTypeKind.U64:
            case PrimitiveTypeKind.I64:
            case PrimitiveTypeKind.F32:
            default:
                return false;
        }
    }

    protected static bool TryGetValue(Range<int> address, ReadOnlySpan<byte> memory, GeneralType type, out CompiledValue value)
    {
        value = CompiledValue.Null;
        if (type.FinalValue is not PrimitiveType primitiveType) return false;

        switch (primitiveType.Type)
        {
            case PrimitiveTypeKind.U8:
                value = new(memory.Get<byte>(address.Start));
                return true;
            case PrimitiveTypeKind.I8:
                value = new(memory.Get<sbyte>(address.Start));
                return true;
            case PrimitiveTypeKind.U16:
                value = new(memory.Get<ushort>(address.Start));
                return true;
            case PrimitiveTypeKind.I16:
                value = new(memory.Get<short>(address.Start));
                return true;
            case PrimitiveTypeKind.U32:
                value = new((int)memory.Get<uint>(address.Start));
                return true;
            case PrimitiveTypeKind.I32:
                value = new(memory.Get<int>(address.Start));
                return true;
            case PrimitiveTypeKind.F32:
                value = new(memory.Get<float>(address.Start));
                return true;
            case PrimitiveTypeKind.U64:
            case PrimitiveTypeKind.I64:
            default:
                return false;
        }
    }

    protected static string? GetInternalType(GeneralType type) => type is AliasType aliasType
        && aliasType.Definition.Definition.Attributes.TryGetAttribute(AttributeConstants.InternalType, out AttributeDecorator? attribute)
        && attribute.TryGetValue(out string? internalType)
        ? internalType
        : null;

    protected Variable ToVariable(Range<int> address, GeneralType type, ReadOnlySpan<byte> memory, string name, ref UniqueIds ids)
    {
        Variable variable = new()
        {
            Type = type.ToString(),
            Name = name,
            Value = "?",
            MemoryReference = address.Start.ToString(),
        };

        if (address.Start < 0 || address.End >= memory.Length)
        {
            variable.Value = "<invalid>";
        }
        else
        {
            EndlessCheck endlessCheck = new(67);
            while (true)
            {
                endlessCheck.Step();

                string? internalType = GetInternalType(type);

                switch (type.FinalValue)
                {
                    case UnknownType v:
                        throw new InvalidOperationException();
                    case AnyType:
                        variable.Value = "?";
                        break;
                    case VoidType:
                        variable.Value = "void";
                        break;
                    case PrimitiveType v:
                        if (internalType == InternalTypes.Boolean && TryGetInteger(address, memory, type, out int integer))
                        {
                            variable.Value = integer == 0 ? "false" : "true";
                            break;
                        }
                        else if (internalType == InternalTypes.Char && TryGetInteger(address, memory, type, out integer))
                        {
                            variable.Value = $"'{((char)integer).Escape()}'";
                            break;
                        }

                        variable.Value = v.Type switch
                        {
                            PrimitiveTypeKind.U8 => memory.Get<byte>(address.Start).ToString(),
                            PrimitiveTypeKind.I8 => memory.Get<sbyte>(address.Start).ToString(),
                            PrimitiveTypeKind.U16 => memory.Get<ushort>(address.Start).ToString(),
                            PrimitiveTypeKind.I16 => memory.Get<short>(address.Start).ToString(),
                            PrimitiveTypeKind.U32 => memory.Get<uint>(address.Start).ToString(),
                            PrimitiveTypeKind.I32 => memory.Get<int>(address.Start).ToString(),
                            PrimitiveTypeKind.U64 => memory.Get<ulong>(address.Start).ToString(),
                            PrimitiveTypeKind.I64 => memory.Get<long>(address.Start).ToString(),
                            PrimitiveTypeKind.F32 => memory.Get<float>(address.Start).ToString(),
                            _ => throw new UnreachableException(v.Type.ToString()),
                        };
                        break;
                    case IReferenceType v:
                    {
                        int pointerValue = memory.Get<int>(address.Start);
                        variable.Value = $"0x{Convert.ToString(pointerValue, 16)}";

                        if (pointerValue != 0
                            && v.To.Is(out ArrayType? toArray)
                            && (internalType == InternalTypes.String || GetInternalType(toArray.Of) == InternalTypes.Char)
                            && StatementCompiler.FindSize(toArray.Of, out int elementSize, out _, CodeGeneratorForMain.DefaultCompilerSettings.RuntimeInfo))
                        {
                            StringBuilder valueBuilder = new();
                            bool finished = false;
                            for (int i = 0; i < 16; i++)
                            {
                                if (TryGetInteger(new Range<int>(pointerValue + (i * elementSize), pointerValue + ((i + 1) * elementSize) - 1), memory, toArray.Of, out int element))
                                {
                                    if (element == 0)
                                    {
                                        finished = true;
                                        break;
                                    }
                                    else
                                    {
                                        _ = valueBuilder.Append((char)element);
                                    }
                                }
                                else
                                {
                                    goto failed;
                                }
                            }
                            variable.Value = $"{variable.Value} \"{valueBuilder.ToString().Escape()}{(finished ? "\"" : "...")}";
                        }
                    failed:

                        if (StatementCompiler.FindSize(v.To, out _, out _, CodeGeneratorForMain.DefaultCompilerSettings.RuntimeInfo))
                        {
                            variable.VariablesReference = DiscoverIndirectVariables(pointerValue, v.To, memory, name, ref ids);
                        }
                        break;
                    }
                    case ArrayType v:
                    {
                        if (v.TryGetLength(out int l) && StatementCompiler.FindSize(v.Of, out int elementSize, out _, CodeGeneratorForMain.DefaultCompilerSettings.RuntimeInfo))
                        {
                            variable.Value = "[...]";

                            if (internalType == InternalTypes.String || GetInternalType(v.Of) == InternalTypes.Char)
                            {
                                StringBuilder valueBuilder = new();
                                for (int i = 0; i < l; i++)
                                {
                                    if (TryGetInteger(new Range<int>(address.Start + (i * elementSize), address.Start + ((i + 1) * elementSize) - 1), memory, v.Of, out int element))
                                    {
                                        _ = valueBuilder.Append((char)element);
                                    }
                                    else
                                    {
                                        goto failed;
                                    }
                                }
                                variable.Value = $"\"{valueBuilder.ToString().Escape()}\"";
                            }
                        failed:

                            variable.IndexedVariables = l;
                            variable.VariablesReference = DiscoverIndirectVariables(address.Start, v, memory, name, ref ids);
                        }
                        else
                        {
                            variable.Value = "[?]";
                        }
                        break;
                    }
                    case StructType v:
                    {
                        variable.Value = "{...}";
                        variable.VariablesReference = DiscoverIndirectVariables(address.Start, v, memory, name, ref ids);
                        variable.NamedVariables = v.Struct.Fields.Length;
                        break;
                    }
                    case FunctionType:
                    {
                        int pointerValue = memory.Get<int>(address.Start);
                        variable.Value = $"0x{Convert.ToString(pointerValue, 16)}";
                        break;
                    }
                    case EnumType v:
                        if (TryGetValue(address, memory, v.Definition.Type.FinalValue, out CompiledValue w))
                        {
                            variable.Value = v.ToString();
                            foreach (CompiledEnumMember member in v.Definition.Members)
                            {
                                if (member.Value is CompiledConstantValue x && x.Value == w)
                                {
                                    variable.Value = $"{v.Definition.Identifier}.{member.Identifier}";
                                    break;
                                }
                            }
                        }
                        type = v.Definition.Type;
                        continue;
                    case AliasType:
                        throw new UnreachableException();
                    case UnresolvedTemplateType v:
                        variable.Type = v.Identifier;
                        break;
                    case TupleType:
                        // TODO
                        variable.Value = "(...)";
                        break;
                    default:
                        throw new UnreachableException();
                }

                break;
            }
        }

        return variable;
    }

    protected int DiscoverIndirectVariables(int pointerValue, GeneralType type, ReadOnlySpan<byte> memory, string parentName, ref UniqueIds ids)
    {
        if (pointerValue > 0 && pointerValue < memory.Length)
        {
            foreach ((GeneralType Type, int Id, int Address, string ParentName) indirectVariable in IndirectVariables)
            {
                if (indirectVariable.Address != pointerValue || indirectVariable.ParentName != parentName || !indirectVariable.Type.Equals(type)) continue;
                return indirectVariable.Id;
            }
            int id = ids.Next();
            IndirectVariables.Add((type, id, pointerValue, parentName));
            return id;
        }
        else
        {
            return 0;
        }
    }

    protected void GatherInformation()
    {
        bool logs = true;
        StackFrames.Clear();
        IndirectVariables.Clear();
        CurrentUniqueIds = new UniqueIds();

        if (!Processor.IsValid) return;

        List<CallTraceItem> trace = new();
        DebugUtils.TraceStack(Processor.Memory, Processor.Registers.BasePointer, DebugInformation.StackOffsets, trace);
        trace.Insert(0, new CallTraceItem(Processor.Registers.BasePointer, Processor.Registers.CodePointer));

        if (logs) Log.Trace($"Analyzing {trace.Count} stack frames ...");

        foreach (CallTraceItem frame in trace)
        {
            if (frame.InstructionPointer < 0 || frame.InstructionPointer >= Processor.Code.Length)
            {
                if (logs) Log.Trace($"Skipping invalid stack frame {frame} (IP out of range [0..{Processor.Code.Length - 1}])");
                continue;
            }

            if (logs) Log.Trace($"Analysing stack frame {frame}");

            FunctionInformation f = DebugInformation.GetFunctionInformation(frame.InstructionPointer);

            if (!f.IsValid)
            {
                if (logs) Log.Trace($"Invalid stack frame {frame} (invalid function)");
                StackFrames.Add(new FetchedFrame(
                    CurrentUniqueIds.Next(),
                    frame,
                    f,
                    ImmutableArray<ScopeInformation>.Empty,
                    ImmutableArray<FetchedScope>.Empty,
                    null
                ));
                continue;
            }

            ImmutableArray<ScopeInformation> _scopes = DebugInformation.GetScopes(frame.InstructionPointer);

            if (_scopes.IsDefaultOrEmpty)
            {
                if (logs) Log.Trace($"Invalid stack frame {frame} (no scopes)");
                StackFrames.Add(new FetchedFrame(
                    CurrentUniqueIds.Next(),
                    frame,
                    f,
                    ImmutableArray<ScopeInformation>.Empty,
                    ImmutableArray<FetchedScope>.Empty,
                    null
                ));
                continue;
            }

            if (logs) Log.Trace($"Analyzing {_scopes.Length} scopes ...");

            List<FetchedScope> frameScopes = new();
            FetchedVariable? globalVariablesAddress = null;

            List<FetchedVariable> globals = new();
            List<FetchedVariable> locals = new();
            List<FetchedVariable> arguments = new();
            List<FetchedVariable> internals = new();
            List<FetchedVariable> returnValue = new();
            SourceCodeLocation sourceCodeLocation = default;

            foreach (ScopeInformation scope in _scopes)
            {
                foreach (StackElementInformation item in scope.Stack)
                {
                    if (item.Valid != 0 && !item.Valid.Contains(Processor.Registers.CodePointer)) continue;
                    if (sourceCodeLocation.Equals(default))
                    {
                        sourceCodeLocation = scope.Location;
                    }

                    //Log.Trace($"{item.Type} {item.Identifier}");
                    (item.Kind switch
                    {
                        StackElementKind.Internal => item.Identifier is "Return Value" or "Exit Code" ? returnValue : internals,
                        StackElementKind.Variable => locals,
                        StackElementKind.GlobalVariable => globals,
                        StackElementKind.Parameter => arguments,
                        _ => throw new UnreachableException(),
                    }).Add(new FetchedVariable(item));
                }
            }

            foreach (FetchedVariable item in internals)
            {
                if (item.Value.Identifier == "Absolute Global Offset")
                {
                    globalVariablesAddress = item;
                    //Log.Trace($"Global variable offset captured");
                }
                //Log.Trace($"Ignoring internal stack item {item.Value.Type} {item.Value.Identifier} ({item.Value.Size} bytes at {(item.Value.BasePointerRelative ? "BP+" : "ABS+")}{item.Value.Address})");
            }

            if (locals.Count > 0)
            {
                frameScopes.Add(new FetchedScope(
                    CurrentUniqueIds.Next(),
                    FetchedScopeKind.Locals,
                    locals.ToImmutableArray(),
                    sourceCodeLocation
                ));
            }

            if (arguments.Count > 0)
            {
                frameScopes.Add(new FetchedScope(
                    CurrentUniqueIds.Next(),
                    FetchedScopeKind.Arguments,
                    arguments.ToImmutableArray(),
                    sourceCodeLocation
                ));
            }

            if (globals.Count > 0)
            {
                frameScopes.Add(new FetchedScope(
                    CurrentUniqueIds.Next(),
                    FetchedScopeKind.Globals,
                    globals.ToImmutableArray(),
                    sourceCodeLocation
                ));
            }

            //if (returnValue.Count > 0)
            //{
            //    frameScopes.Add(new FetchedScope(
            //        CurrentUniqueIds.Next(),
            //        FetchedScopeKind.ReturnValue,
            //        returnValue.ToImmutableArray(),
            //        scope
            //    ));
            //}

            if (internals.Count > 0)
            {
                frameScopes.Add(new FetchedScope(
                    CurrentUniqueIds.Next(),
                    FetchedScopeKind.Internals,
                    internals.ToImmutableArray(),
                    sourceCodeLocation
                ));
            }

            StackFrames.Add(new FetchedFrame(
                CurrentUniqueIds.Next(),
                frame,
                f,
                _scopes,
                frameScopes.ToImmutableArray(),
                globalVariablesAddress
            ));
        }
    }

    protected virtual Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages.Source ToSource(Uri uri) => new()
    {
        Name = Path.GetFileName(uri.ToString()),
        Path = uri.ToString(),
    };

    protected virtual Uri ToUri(Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages.Source source) =>
        source.Path.Contains("//:")
        ? new Uri(source.Path)
        : new Uri($"file://{source.Path}");

    protected int ClientsFirstLine { get; private set; }
    protected int ClientsFirstColumn { get; private set; }

    protected int LineToClient(int line) => line + ClientsFirstLine;
    protected int LineFromClient(int line) => line - ClientsFirstLine;

    protected int ColumnToClient(int column) => column + ClientsFirstColumn;
    protected int ColumnFromClient(int column) => column - ClientsFirstColumn;

    public abstract void Run();
}

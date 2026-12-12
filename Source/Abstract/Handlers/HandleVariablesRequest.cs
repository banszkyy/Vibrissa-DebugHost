using System.Collections.Generic;
using System.Diagnostics;
using Vibrissa;
using Vibrissa.Generators.Bytecode;
using Vibrissa.Compiler;
using Vibrissa.Runtime;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Vibrissa.Runtime.Debug;
using Vibrissa.Runtime.Bytecode;
using System;

namespace Vibrissa.DebugHost;

partial class BytecodeDebugAdapterBase
{
    protected override VariablesResponse HandleVariablesRequest(VariablesArguments arguments)
    {
        Log.Trace($"[Handler] Variables (ref: {arguments.VariablesReference}, start: {arguments.Start}, count: {arguments.Count}, filter: {arguments.Filter}, format: {arguments.Format})");

        if (!Processor.IsValid) return new VariablesResponse();

        List<Variable> result = new();

        using (SyncLock.EnterScope())
        {
            if (arguments.VariablesReference == int.MaxValue)
            {
                result.Add(new Variable("Base Pointer", Processor.Registers.BasePointer.ToString(), 0));
                result.Add(new Variable("Stack Pointer", Processor.Registers.StackPointer.ToString(), 0));
                result.Add(new Variable("Code Pointer", Processor.Registers.CodePointer.ToString(), 0));
                result.Add(new Variable("Meow", Processor.Registers.MEow.ToString(), 0));
                result.Add(new Variable("Flags", Processor.Registers.Flags.ToString(), 0));
                result.Add(new Variable("A", Processor.Registers.EAX.ToString(), 0));
                result.Add(new Variable("B", Processor.Registers.EBX.ToString(), 0));
                result.Add(new Variable("C", Processor.Registers.ECX.ToString(), 0));
                result.Add(new Variable("D", Processor.Registers.EDX.ToString(), 0));
            }

            foreach (FetchedFrame frame in StackFrames)
            {
                foreach (FetchedScope scope in frame.Scopes)
                {
                    if (scope.Id != arguments.VariablesReference) continue;

                    foreach (FetchedVariable variable in scope.Variables.Slice(arguments.Start, arguments.Count))
                    {
                        Range<int> address;
                        if (variable.Value.Kind == StackElementKind.GlobalVariable)
                        {
                            if (frame.GlobalVariablesAddress.HasValue)
                            {
                                int _v = frame.GlobalVariablesAddress.Value.Value.AbsoluteAddress(frame.Raw.BasePointer, Processor.StackStart);
                                if (_v < 0 || _v + sizeof(int) >= Processor.Memory.Length) continue;
                                int o = Processor.Memory.Get<int>(_v);
                                address = new Range<int>(variable.Value.Address + o, variable.Value.Address + variable.Value.Size + o);
                            }
                            else
                            {
                                Log.Warn($"Trying to handle global variable but no offset has been captured");
                                continue;
                            }
                        }
                        else if (variable.Value.Kind == StackElementKind.Internal && variable.Value.Identifier == "Exit Code")
                        {
                            address = new Range<int>(Processor.StackStart, Processor.StackStart + (ProcessorState.StackDirection * 4));
                        }
                        else
                        {
                            address = variable.Value.GetRange(frame.Raw.BasePointer, Processor.StackStart);
                        }

                        result.Add(ToVariable(address, variable.Value.Type, Processor.Memory, variable.Value.Identifier, ref CurrentUniqueIds));
                    }
                    goto end;
                }
            }

            foreach ((GeneralType Type, int Id, int Address, string ParentName) indirectVariable in IndirectVariables)
            {
                if (indirectVariable.Id != arguments.VariablesReference) continue;
                switch (indirectVariable.Type.FinalValue)
                {
                    case UnknownType:
                        throw new InvalidOperationException();
                    case AnyType:
                    case VoidType:
                    case PrimitiveType:
                    case PointerType:
                    case ReferenceType:
                    {
                        result.Add(ToVariable(indirectVariable.Address, indirectVariable.Type, Processor.Memory, $"*{indirectVariable.ParentName}", ref CurrentUniqueIds));
                        break;
                    }
                    case FunctionType v:
                    {
                        if (!v.HasClosure) throw new UnreachableException();
                        result.Add(ToVariable(indirectVariable.Address, indirectVariable.Type, Processor.Memory, $"*{indirectVariable.ParentName}", ref CurrentUniqueIds));
                        break;
                    }
                    case ArrayType v:
                    {
                        if (v.TryGetLength(out int l) && StatementCompiler.FindSize(v.Of, out int elementSize, out _, CodeGeneratorForMain.DefaultCompilerSettings.RuntimeInfo))
                        {
                            for (int i = 0; i < l; i++)
                            {
                                result.Add(ToVariable(indirectVariable.Address + (i * elementSize), v.Of, Processor.Memory, $"{indirectVariable.ParentName}[{i}]", ref CurrentUniqueIds));
                            }
                        }
                        break;
                    }
                    case StructType v:
                    {
                        int offset = 0;
                        foreach (CompiledField item in v.Struct.Fields)
                        {
                            GeneralType fieldType = GeneralType.TryInsertTemplateParameters(item.Type, v.TemplateArguments);
                            if (!StatementCompiler.FindSize(fieldType, out int fieldSize, out _, CodeGeneratorForMain.DefaultCompilerSettings.RuntimeInfo))
                            {
                                break;
                            }
                            result.Add(ToVariable(indirectVariable.Address + offset, fieldType, Processor.Memory, $"{indirectVariable.ParentName}.{item.Identifier}", ref CurrentUniqueIds));
                            offset += fieldSize;
                        }
                        break;
                    }
                    case TupleType v:
                    {
                        result.Add(ToVariable(indirectVariable.Address, indirectVariable.Type, Processor.Memory, $"*{indirectVariable.ParentName}", ref CurrentUniqueIds));
                        break;
                    }
                    case UnresolvedTemplateType:
                    case AliasType:
                    case EnumType:
                    default:
                        throw new UnreachableException();
                }
                goto end;
            }
        }

    end:
        return new VariablesResponse(result);
    }
}

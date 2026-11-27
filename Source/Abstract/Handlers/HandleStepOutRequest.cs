using System;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace Vibrissa.DebugHost;

partial class BytecodeDebugAdapterBase
{
    protected override StepOutResponse HandleStepOutRequest(StepOutArguments arguments)
    {
        Log.Trace($"[Handler] StepOut");

        if (NoDebug) throw new InvalidOperationException($"Cannot handle request StepOut in no-debug mode");

        Continue(StopReason_StepOut.Instance);
        return new StepOutResponse();
    }
}

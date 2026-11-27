using System;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace Vibrissa.DebugHost;

partial class BytecodeDebugAdapter
{
    protected override ConfigurationDoneResponse HandleConfigurationDoneRequest(ConfigurationDoneArguments arguments)
    {
        Log.Trace("[Handler] ConfigurationDone");

        if (RuntimeThread is null) throw new InvalidOperationException($"{nameof(RuntimeThread)} is null");
        RuntimeThread.Start();

        return new ConfigurationDoneResponse();
    }
}

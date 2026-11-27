using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace Vibrissa.DebugHost;

partial class BytecodeDebugAdapterBase
{
    protected override ContinueResponse HandleContinueRequest(ContinueArguments arguments)
    {
        Log.Trace("[Handler] Continue");

        Continue(null);
        return new ContinueResponse();
    }
}

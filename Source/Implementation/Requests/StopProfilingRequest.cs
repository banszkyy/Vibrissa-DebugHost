using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace Vibrissa.DebugHost;

class StopProfilingArguments
{

}

class StopProfilingRequest : DebugRequest<StopProfilingArguments>
{
    public StopProfilingRequest() : base("stopProfiling") { }
}

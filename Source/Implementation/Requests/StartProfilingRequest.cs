using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;

namespace Vibrissa.DebugHost;

class StartProfilingArguments
{

}

class StartProfilingRequest : DebugRequest<StartProfilingArguments>
{
    public StartProfilingRequest() : base("startProfiling") { }
}

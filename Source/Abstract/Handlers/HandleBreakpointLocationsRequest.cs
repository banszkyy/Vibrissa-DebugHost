using System.Collections.Generic;
using Vibrissa;
using Vibrissa.Runtime;
using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Vibrissa.Runtime.Debug;

namespace Vibrissa.DebugHost;

partial class BytecodeDebugAdapterBase
{
    protected override BreakpointLocationsResponse HandleBreakpointLocationsRequest(BreakpointLocationsArguments arguments)
    {
        Log.Trace($"[Handler] BreakpointLocations");

        List<BreakpointLocation> result = new();
        HashSet<SinglePosition> set = new();
        foreach (SourceCodeLocation item in DebugInformation.SourceCodeLocations)
        {
            if (item.Location.File != ToUri(arguments.Source)) continue;
            if (item.Location.Position.Range.Start.Line != LineFromClient(arguments.Line)) continue;
            if (!set.Add(item.Location.Position.Range.Start)) continue;
            result.Add(new BreakpointLocation()
            {
                Line = LineToClient(item.Location.Position.Range.Start.Line),
                EndLine = LineToClient(item.Location.Position.Range.End.Line),
                Column = LineToClient(item.Location.Position.Range.Start.Character),
                EndColumn = LineToClient(item.Location.Position.Range.End.Character),
            });
        }
        return new BreakpointLocationsResponse(result);
    }
}

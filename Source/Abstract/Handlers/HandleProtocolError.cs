using System;

namespace Vibrissa.DebugHost;

partial class BytecodeDebugAdapterBase
{
    protected override void HandleProtocolError(Exception ex) => Log.Error(ex);
}

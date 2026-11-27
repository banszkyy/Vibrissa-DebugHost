using System.Threading;

namespace Vibrissa.DebugHost;

public struct UniqueIds
{
    int v;
    public int Next() => Interlocked.Increment(ref v);
}

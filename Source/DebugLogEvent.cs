using Microsoft.VisualStudio.Shared.VSCodeDebugProtocol.Messages;
using Newtonsoft.Json;

namespace Vibrissa.DebugHost;

public class DebugLogEvent : DebugEvent
{
    [JsonProperty("message", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string Message { get; set; } = string.Empty;

    [JsonProperty("level", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string? Level { get; set; } = null;

    public DebugLogEvent() : base("adapterLog") { }
}

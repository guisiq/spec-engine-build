using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace SpecEngine;

/// <summary>Standard .NET telemetry; consumers attach listeners/exporters. Nothing is exported by default.</summary>
public static class Telemetry
{
    public const string Name = "SpecEngine";
    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);
    public static readonly Counter<long> AgentInvocations = Meter.CreateCounter<long>("specengine.agent.invocations");
    public static readonly Counter<long> ToolCalls = Meter.CreateCounter<long>("specengine.tool.calls");
    public static readonly Counter<long> ToolFailures = Meter.CreateCounter<long>("specengine.tool.failures");
    public static readonly Counter<long> GateFailures = Meter.CreateCounter<long>("specengine.gate.failures");
    public static readonly Counter<long> Recoveries = Meter.CreateCounter<long>("specengine.recoveries");
    public static readonly Histogram<long> ContextChars = Meter.CreateHistogram<long>("specengine.context.chars");
    public static readonly Histogram<double> AgentSeconds = Meter.CreateHistogram<double>("specengine.agent.seconds", "s");
}

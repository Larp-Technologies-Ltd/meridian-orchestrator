using System.Diagnostics.Metrics;

namespace Meridian.Application;

public static class RoutingMetrics
{
    private static readonly Meter Meter = new("Meridian.Routing");
    private static readonly Counter<long> Requests = Meter.CreateCounter<long>("meridian.requests");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("meridian.duration", "s");
    private static readonly Counter<long> Retries = Meter.CreateCounter<long>("meridian.nvidia.retries");

    public static void Record(AskResult result, TimeSpan elapsed)
    {
        var agent = new KeyValuePair<string, object?>("agent", result.Agent ?? "unresolved");
        var status = new KeyValuePair<string, object?>("status", result.Status.ToString());
        Requests.Add(1, agent, status);
        Duration.Record(elapsed.TotalSeconds, agent, status);
    }

    public static void RecordRetry() => Retries.Add(1);
}

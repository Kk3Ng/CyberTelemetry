namespace CyberTelemetry.Models;

public sealed record QuotaMetric(string Label, double? RemainingPercent, DateTimeOffset? ResetsAt);

public sealed record QuotaSourceSnapshot(
    string Id,
    string Name,
    string Origin,
    QuotaMetric Weekly,
    QuotaMetric Session,
    string Status,
    DateTimeOffset ReceivedAt);

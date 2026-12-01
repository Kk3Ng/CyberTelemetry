namespace CyberTelemetry.Models;

public sealed record QuotaWindow(
    double UsedPercent,
    int WindowDurationMinutes,
    DateTimeOffset? ResetsAt,
    string? BucketName = null)
{
    public double RemainingPercent => Math.Clamp(100 - UsedPercent, 0, 100);
}

public sealed record CodexQuotaSnapshot(
    string? PlanType,
    QuotaWindow? Primary,
    QuotaWindow? Secondary,
    int? AvailableResetCredits,
    DateTimeOffset ReceivedAt);

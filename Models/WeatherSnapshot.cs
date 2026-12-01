namespace CyberTelemetry.Models;

public sealed record WeatherSnapshot(
    string Location,
    double Temperature,
    string Condition,
    string Wind,
    string Humidity,
    DateTimeOffset ObservedAt,
    DateTimeOffset RetrievedAt)
{
    public bool IsStale => DateTimeOffset.Now - ObservedAt > TimeSpan.FromHours(2);
}

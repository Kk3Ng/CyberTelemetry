namespace CyberTelemetry.Models;

public sealed record MediaPlaybackSnapshot(
    bool HasSession,
    string SourceAppId,
    string Title,
    string Artist,
    string AlbumTitle,
    byte[]? AlbumArt,
    TimeSpan Position,
    TimeSpan Duration,
    bool IsPlaying,
    DateTimeOffset ReceivedAt)
{
    public static MediaPlaybackSnapshot Empty { get; } = new(
        false,
        string.Empty,
        string.Empty,
        string.Empty,
        string.Empty,
        null,
        TimeSpan.Zero,
        TimeSpan.Zero,
        false,
        DateTimeOffset.Now);

    public string Identity => $"{SourceAppId}\u001f{Title}\u001f{Artist}\u001f{AlbumTitle}";
}

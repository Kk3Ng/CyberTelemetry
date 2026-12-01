using CyberTelemetry.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace CyberTelemetry.Services;

public sealed class SystemMediaSessionClient
{
    private const int MetadataRefreshSeconds = 4;

    private GlobalSystemMediaTransportControlsSession? _activeSession;
    private string _sourceAppId = string.Empty;
    private string _title = string.Empty;
    private string _artist = string.Empty;
    private string _albumTitle = string.Empty;
    private byte[]? _albumArt;
    private DateTimeOffset _lastMetadataRead = DateTimeOffset.MinValue;
    private int _metadataDirty = 1;

    public event Action<MediaPlaybackSnapshot>? SnapshotReceived;
    public event Action<string>? StatusChanged;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        StatusChanged?.Invoke("READY");

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var session = manager.GetCurrentSession();
                SwitchSession(session);

                if (session is null)
                {
                    SnapshotReceived?.Invoke(MediaPlaybackSnapshot.Empty with { ReceivedAt = DateTimeOffset.Now });
                }
                else
                {
                    await RefreshMetadataIfNeededAsync(session);
                    SnapshotReceived?.Invoke(BuildSnapshot(session));
                }

                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                StatusChanged?.Invoke("RETRYING");
                await Task.Delay(TimeSpan.FromSeconds(3), cancellationToken);
            }
        }

        SwitchSession(null);
    }

    private void SwitchSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (ReferenceEquals(_activeSession, session))
        {
            return;
        }

        if (_activeSession is not null)
        {
            _activeSession.MediaPropertiesChanged -= Session_MediaPropertiesChanged;
        }

        _activeSession = session;
        ResetMetadata();

        if (_activeSession is not null)
        {
            _activeSession.MediaPropertiesChanged += Session_MediaPropertiesChanged;
        }
    }

    private void Session_MediaPropertiesChanged(
        GlobalSystemMediaTransportControlsSession sender,
        MediaPropertiesChangedEventArgs args)
    {
        Interlocked.Exchange(ref _metadataDirty, 1);
    }

    private async Task RefreshMetadataIfNeededAsync(GlobalSystemMediaTransportControlsSession session)
    {
        var now = DateTimeOffset.Now;
        var isDirty = Interlocked.Exchange(ref _metadataDirty, 0) == 1;
        if (!isDirty && now - _lastMetadataRead < TimeSpan.FromSeconds(MetadataRefreshSeconds))
        {
            return;
        }

        var properties = await session.TryGetMediaPropertiesAsync();
        var sourceAppId = session.SourceAppUserModelId ?? string.Empty;
        var title = properties.Title ?? string.Empty;
        var artist = properties.Artist ?? properties.AlbumArtist ?? string.Empty;
        var albumTitle = properties.AlbumTitle ?? string.Empty;
        var metadataChanged = !string.Equals(_sourceAppId, sourceAppId, StringComparison.Ordinal) ||
                              !string.Equals(_title, title, StringComparison.Ordinal) ||
                              !string.Equals(_artist, artist, StringComparison.Ordinal) ||
                              !string.Equals(_albumTitle, albumTitle, StringComparison.Ordinal);

        _sourceAppId = sourceAppId;
        _title = title;
        _artist = artist;
        _albumTitle = albumTitle;
        _lastMetadataRead = now;

        if (metadataChanged)
        {
            _albumArt = null;
        }

        if (metadataChanged || isDirty || _albumArt is null)
        {
            var refreshedAlbumArt = await ReadThumbnailAsync(properties.Thumbnail);
            if (refreshedAlbumArt is { Length: > 0 } &&
                (_albumArt is null || !refreshedAlbumArt.AsSpan().SequenceEqual(_albumArt)))
            {
                _albumArt = refreshedAlbumArt;
            }
        }
    }

    private MediaPlaybackSnapshot BuildSnapshot(GlobalSystemMediaTransportControlsSession session)
    {
        var playbackInfo = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();
        var isPlaying = playbackInfo.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var duration = timeline.EndTime > timeline.StartTime
            ? timeline.EndTime - timeline.StartTime
            : TimeSpan.Zero;
        var position = timeline.Position - timeline.StartTime;

        if (isPlaying && timeline.LastUpdatedTime != default)
        {
            position += DateTimeOffset.Now - timeline.LastUpdatedTime;
        }

        position = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, Math.Max(0, duration.TotalSeconds)));

        return new MediaPlaybackSnapshot(
            true,
            _sourceAppId,
            _title,
            _artist,
            _albumTitle,
            _albumArt,
            position,
            duration,
            isPlaying,
            DateTimeOffset.Now);
    }

    private static async Task<byte[]?> ReadThumbnailAsync(IRandomAccessStreamReference? thumbnail)
    {
        if (thumbnail is null)
        {
            return null;
        }

        using var stream = await thumbnail.OpenReadAsync();
        if (stream.Size is 0 or > 16_777_216)
        {
            return null;
        }

        var size = (uint)stream.Size;
        using var input = stream.GetInputStreamAt(0);
        using var reader = new DataReader(input);
        await reader.LoadAsync(size);
        var bytes = new byte[size];
        reader.ReadBytes(bytes);
        return bytes;
    }

    private void ResetMetadata()
    {
        _sourceAppId = string.Empty;
        _title = string.Empty;
        _artist = string.Empty;
        _albumTitle = string.Empty;
        _albumArt = null;
        _lastMetadataRead = DateTimeOffset.MinValue;
        Interlocked.Exchange(ref _metadataDirty, 1);
    }
}

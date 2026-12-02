namespace Windows.Foundation { }

namespace Windows.Media.Control
{
    internal sealed class GlobalSystemMediaTransportControlsSessionManager(params MediaSession[] sessions)
    {
        public static Task<GlobalSystemMediaTransportControlsSessionManager> RequestAsync() =>
            throw new PlatformNotSupportedException();

        public IReadOnlyList<MediaSession> GetSessions() => sessions;
    }

    internal sealed class MediaSession(string sourceAppUserModelId, GlobalSystemMediaTransportControlsSessionPlaybackStatus status)
    {
        public string SourceAppUserModelId => sourceAppUserModelId;
        public PlaybackInfo GetPlaybackInfo() => new(status);
    }

    internal sealed class PlaybackInfo(GlobalSystemMediaTransportControlsSessionPlaybackStatus status)
    {
        public GlobalSystemMediaTransportControlsSessionPlaybackStatus PlaybackStatus => status;
    }

    internal enum GlobalSystemMediaTransportControlsSessionPlaybackStatus { Playing, Paused }
}

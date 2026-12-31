using Robust.Shared.Serialization;
using Robust.Shared.Map;

namespace Content.Shared.SS220.StationMusic;

public static class StationMusicLimits
{
    public const int Chunk = 24 * 1024;
    public const int Burst = 6;
    public const int Input = 10 * 1024 * 1024;
    public const int Output = 3 * 1024 * 1024;
    public const int Seconds = 300;
    public const int SampleRate = 32000;
    public const int Channels = 1;
    public const int Active = 3;
}

[Serializable, NetSerializable]
public enum StationMusicResult : byte { Idle, Busy, Disabled, TooLarge, Invalid, MissingEncoder, Timeout, Uploading, Encoding, Playing, Stopped, Cooldown, Denied, Selected, Loading, TooLong, FileReadFailed, UnsupportedFormat, UploadInterrupted, DecodeFailed, EncodedFormatInvalid, PlaybackFailed }

[Serializable, NetSerializable]
public sealed class StationMusicOffer(NetEntity jukebox, int size) : EntityEventArgs
{
    public NetEntity Jukebox { get; } = jukebox;
    public int Size { get; } = size;
}

[Serializable, NetSerializable]
public sealed class StationMusicGrant(NetEntity jukebox, int id, int offset) : EntityEventArgs
{
    public NetEntity Jukebox { get; } = jukebox;
    public int Id { get; } = id;
    public int Offset { get; } = offset;
}

[Serializable, NetSerializable]
public sealed class StationMusicUpload(int id, int offset, byte[] bytes) : EntityEventArgs
{
    public int Id { get; } = id;
    public int Offset { get; } = offset;
    public byte[] Bytes { get; } = bytes;
}

[Serializable, NetSerializable]
public sealed class StationMusicReply(NetEntity jukebox, StationMusicResult result) : EntityEventArgs
{
    public NetEntity Jukebox { get; } = jukebox;
    public StationMusicResult Result { get; } = result;
}

[Serializable, NetSerializable]
public sealed class StationMusicPlayback(NetEntity jukebox, int id, TimeSpan reference, float position, float duration, float gain, bool paused, int revision) : EntityEventArgs
{
    public NetEntity Jukebox { get; } = jukebox;
    public int Id { get; } = id;
    public TimeSpan Reference { get; } = reference;
    public float Position { get; } = position;
    public float Duration { get; } = duration;
    public float Gain { get; } = gain;
    public bool Paused { get; } = paused;
    public int Revision { get; } = revision;
}

[Serializable, NetSerializable]
public sealed class StationMusicBegin(NetCoordinates coordinates, int size, StationMusicPlayback state) : EntityEventArgs
{
    public NetCoordinates Coordinates { get; } = coordinates;
    public int Size { get; } = size;
    public StationMusicPlayback State { get; } = state;
}

[Serializable, NetSerializable]
public sealed class StationMusicReady(int id) : EntityEventArgs { public int Id { get; } = id; }

[Serializable, NetSerializable]
public sealed class StationMusicPart(int id, int offset, byte[] bytes) : EntityEventArgs
{
    public int Id { get; } = id;
    public int Offset { get; } = offset;
    public byte[] Bytes { get; } = bytes;
}

[Serializable, NetSerializable]
public sealed class StationMusicEnd(int id) : EntityEventArgs { public int Id { get; } = id; }

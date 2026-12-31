namespace Content.Shared.SS220.StationMusic;

public enum ChunkReceipt : byte { Invalid, Duplicate, Accepted }

public sealed class StationMusicBuffer
{
    private const int WindowSize = StationMusicLimits.Burst * StationMusicLimits.Chunk;
    private readonly bool[] _chunks;
    public byte[] Data { get; }
    public int Received { get; private set; }
    public bool Complete => Received == Data.Length;
    public int GrantedEnd => Math.Min(Data.Length, (Received / WindowSize + 1) * WindowSize);

    public StationMusicBuffer(int size)
    {
        if (size is <= 0 or > StationMusicLimits.Input)
            throw new ArgumentOutOfRangeException(nameof(size));

        Data = new byte[size];
        _chunks = new bool[(size + StationMusicLimits.Chunk - 1) / StationMusicLimits.Chunk];
    }

    public ChunkReceipt Accept(int offset, byte[]? bytes, int end)
    {
        if (bytes == null || offset < 0 || offset >= Data.Length || offset >= end ||
            offset % StationMusicLimits.Chunk != 0 ||
            bytes.Length != Math.Min(StationMusicLimits.Chunk, Data.Length - offset))
            return ChunkReceipt.Invalid;

        var index = offset / StationMusicLimits.Chunk;
        if (_chunks[index])
            return ChunkReceipt.Duplicate;

        bytes.CopyTo(Data, offset);
        _chunks[index] = true;
        Received += bytes.Length;
        return ChunkReceipt.Accepted;
    }
}

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.SS220.StationMusic;
using Content.Shared.SS220.StationMusic;

internal static class Program
{
    private static void Check(bool pass, string label)
    {
        if (!pass)
            throw new InvalidOperationException(label);
    }

    private static byte[] Transfer(byte[] data, bool upload)
    {
        var receiver = new StationMusicBuffer(data.Length);
        var window = upload ? StationMusicLimits.Burst * StationMusicLimits.Chunk : data.Length;
        Check(receiver.Accept(-1, [], data.Length) == ChunkReceipt.Invalid, "Negative offset accepted");
        Check(receiver.Accept(1, [], data.Length) == ChunkReceipt.Invalid, "Unaligned chunk accepted");
        Check(receiver.Accept(0, null, data.Length) == ChunkReceipt.Invalid, "Missing payload accepted");
        Check(receiver.Accept(0, [], data.Length) == ChunkReceipt.Invalid, "Empty chunk accepted");
        for (var start = 0; start < data.Length; start += window)
        {
            var end = Math.Min(data.Length, start + window);
            if (end < data.Length)
            {
                var future = data.AsSpan(end, Math.Min(StationMusicLimits.Chunk, data.Length - end)).ToArray();
                Check(receiver.Accept(end, future, receiver.GrantedEnd) == ChunkReceipt.Invalid,
                    "Chunk outside the current grant accepted");
            }

            for (var idx = (end - 1) / StationMusicLimits.Chunk; idx >= start / StationMusicLimits.Chunk; idx--)
            {
                var offset = idx * StationMusicLimits.Chunk;
                var part = data.AsSpan(offset, Math.Min(StationMusicLimits.Chunk, data.Length - offset)).ToArray();
                var limit = upload ? receiver.GrantedEnd : data.Length;
                var previous = receiver.Received;
                Check(receiver.Accept(offset, part, limit) == ChunkReceipt.Accepted, "Out-of-order chunk rejected");
                Check(receiver.Accept(offset, part, limit) == ChunkReceipt.Duplicate, "Duplicate not ignored");
                Check(receiver.Received == previous + part.Length, "Chunk counted twice");
                Check(receiver.Complete == (receiver.Received == data.Length), "Premature completion");
            }
        }
        Check(receiver.Complete && data.AsSpan().SequenceEqual(receiver.Data), "Reassembled bytes differ");
        return receiver.Data;
    }

    public static async Task Main(string[] args)
    {
        var input = await File.ReadAllBytesAsync(args[0]);
        Check(StationMusicFile.HasLayerThreeHeader(input), "Generated MP3 not recognized");
        Check(!StationMusicFile.HasLayerThreeHeader([0xff, 0xf5, 0x80, 0]), "Layer II accepted");
        Check(!StationMusicFile.HasLayerThreeHeader([73,68,51,4,0,0,127,127,127,127]), "Oversized ID3 accepted");
        var fixture = new byte[StationMusicLimits.Input];
        new Random(481).NextBytes(fixture);
        Transfer(fixture, true);
        Transfer(fixture.AsSpan(0, StationMusicLimits.Output).ToArray(), false);
        Check(input.Length > StationMusicLimits.Chunk * StationMusicLimits.Burst, "Fixture too short to exercise multiple grants");
        var good = await StationMusicEncoder.EncodeAsync(Transfer(input, true), CancellationToken.None);
        Check(good.Status == StationMusicResult.Playing && good.Data is { Length: > 100 } &&
            good.Duration is > 12.1 and < 12.5, $"MP3 conversion: {good.Status}, duration {good.Duration}");
        Check(StationMusicFile.BroadcastDuration(Transfer(good.Data!, false)) > 12,
            "Encoded file not playable after reassembly");
        Check(StationMusicEncoder.GetDuration(new byte[16]) == 0, "Truncated Ogg accepted");
        Check(StationMusicEncoder.GetDuration(good.Data.AsSpan(0, good.Data!.Length-1)) == 0, "Truncated page accepted");
        var bad = await StationMusicEncoder.EncodeAsync([1,2,3,4], CancellationToken.None);
        Check(bad.Status == StationMusicResult.UnsupportedFormat, "Non-audio accepted");
        byte[] prefix = [0x45,0x6e,0x63,0x6f,0x64,0x65,0x72,0x20,0x70,0x61,0x64,0,0];
        var tagged = new byte[prefix.Length + input.Length];
        prefix.CopyTo(tagged, 0);
        input.CopyTo(tagged, prefix.Length);
        Check(StationMusicFile.HasLayerThreeHeader(tagged), "Valid MP3 with preamble not recognized");
        var prefixed = await StationMusicEncoder.EncodeAsync(tagged, CancellationToken.None);
        Check(prefixed.Status == StationMusicResult.Playing && prefixed.Duration > 1, "Prefixed MP3 did not decode");
        Check(!StationMusicFile.HasLayerThreeHeader([0xff,0xfb,0x90,0x64,0,0,0,0]), "Single fake frame accepted");
        var longInput = await File.ReadAllBytesAsync(args[1]);
        var tooLong = await StationMusicEncoder.EncodeAsync(longInput, CancellationToken.None);
        Check(tooLong.Status == StationMusicResult.TooLong, $"303 sec track: {tooLong.Status}");
        var path = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", Path.GetDirectoryName(args[0]));
            var noFfmpeg = await StationMusicEncoder.EncodeAsync(input, CancellationToken.None);
            Check(noFfmpeg.Status == StationMusicResult.MissingEncoder, "Missing FFmpeg status");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
        Console.WriteLine($"MP3 encoder tests passed. {input.Length} bytes -> {good.Data!.Length} bytes, {good.Duration:F3} s.");
    }
}

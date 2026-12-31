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

    public static async Task Main(string[] args)
    {
        var input = await File.ReadAllBytesAsync(args[0]);
        Check(StationMusicFile.HasLayerThreeHeader(input), "Generated MP3 not recognized");
        Check(!StationMusicFile.HasLayerThreeHeader([0xff, 0xf5, 0x80, 0]), "Layer II accepted");
        Check(!StationMusicFile.HasLayerThreeHeader([73,68,51,4,0,0,127,127,127,127]), "Oversized ID3 accepted");
        var good = await StationMusicEncoder.EncodeAsync(input, CancellationToken.None);
        Check(good.Status == StationMusicResult.Playing && good.Data is { Length: > 100 } &&
            good.Duration is > 1.1 and < 1.5, $"MP3 conversion: {good.Status}, duration {good.Duration}");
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

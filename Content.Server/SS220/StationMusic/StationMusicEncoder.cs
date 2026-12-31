using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared.SS220.StationMusic;

namespace Content.Server.SS220.StationMusic;

internal static class StationMusicEncoder
{
    internal sealed record Result(StationMusicResult Status, byte[]? Data = null, double Duration = 0, int ExitCode = 0);

    public static async Task<Result> EncodeAsync(byte[] input, CancellationToken stop)
    {
        if (!StationMusicFile.HasLayerThreeHeader(input))
            return new(StationMusicResult.UnsupportedFormat);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "ffmpeg", UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            },
        };
        // Only an MP3 demuxer on stdin and a Vorbis encoder on stdout. Metadata, covers and external URLs never propagate.
        string[] arguments = ["-nostdin", "-hide_banner", "-loglevel", "error", "-max_alloc", "25165824",
            "-protocol_whitelist", "pipe", "-threads", "1", "-f", "mp3", "-i", "pipe:0",
            "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-t", "301",
            "-threads", "1", "-ac", "1", "-ar", "32000", "-c:a", "libvorbis", "-q:a", "0", "-f", "ogg", "pipe:1"];
        foreach (var arg in arguments)
            process.StartInfo.ArgumentList.Add(arg);

        try
        {
            if (!process.Start())
                return new(StationMusicResult.MissingEncoder);
        }
        catch (Win32Exception)
        {
            return new(StationMusicResult.MissingEncoder);
        }

        using var kill = token.Register(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        });
        try
        {
            using var output = new MemoryStream();
            async Task Feed()
            {
                try
                {
                    await using var stdin = process.StandardInput.BaseStream;
                    await stdin.WriteAsync(input, token);
                }
                catch (IOException) when (!token.IsCancellationRequested)
                {
                    // The decoder may legitimately close stdin once its duration bound is reached.
                    // Its exit status and validated output determine the final result.
                }
            }

            async Task Drain()
            {
                var buffer = new byte[16384];
                var stdout = process.StandardOutput.BaseStream;
                int count;
                while ((count = await stdout.ReadAsync(buffer, token)) > 0)
                {
                    if (output.Length + count > StationMusicLimits.Output)
                    {
                        deadline.Cancel();
                        throw new InvalidDataException("Encoded track exceeds the transfer limit.");
                    }
                    output.Write(buffer, 0, count);
                }
            }

            var missingCodec = false;
            async Task DrainErrors()
            {
                // Never log metadata or raw stderr from a user-supplied file. Capture only a bounded
                // prefix to distinguish an unavailable encoder from a file FFmpeg cannot decode.
                var stderr = process.StandardError;
                var prefix = new System.Text.StringBuilder();
                var buffer = new char[1024];
                int count;
                while ((count = await stderr.ReadAsync(buffer.AsMemory(), token)) > 0)
                {
                    var room = Math.Min(count, 8192 - prefix.Length);
                    if (room > 0)
                        prefix.Append(buffer, 0, room);
                }
                var diagnostic = prefix.ToString();
                missingCodec = diagnostic.Contains("Unknown encoder", StringComparison.OrdinalIgnoreCase) ||
                    diagnostic.Contains("Encoder not found", StringComparison.OrdinalIgnoreCase);
            }
            await Task.WhenAll(Feed(), Drain(), DrainErrors(), process.WaitForExitAsync(token));
            if (process.ExitCode != 0)
                return new(missingCodec ? StationMusicResult.MissingEncoder : StationMusicResult.DecodeFailed,
                    ExitCode: process.ExitCode);

            var data = output.ToArray();
            var duration = GetDuration(data);
            return duration <= 0 ? new(StationMusicResult.EncodedFormatInvalid)
                : duration > StationMusicLimits.Seconds ? new(StationMusicResult.TooLong)
                : new(StationMusicResult.Playing, data, duration);
        }
        catch (InvalidDataException) { return new(StationMusicResult.TooLarge); }
        catch (OperationCanceledException) { return new(StationMusicResult.Timeout); }
        catch (IOException) { return new(token.IsCancellationRequested ? StationMusicResult.Timeout : StationMusicResult.DecodeFailed); }
    }

    internal static double GetDuration(ReadOnlySpan<byte> data) => StationMusicFile.BroadcastDuration(data);
}

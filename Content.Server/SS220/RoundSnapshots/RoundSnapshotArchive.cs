using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Content.Server.SS220.RoundSnapshots;

internal sealed record SnapshotPlayer(Guid User, bool HasBody, bool IsVisiting);
internal sealed record SnapshotRule(long Ticks, string Name);
internal sealed record SnapshotHeader(
    int Version, string Build, long RoundTicks, string Preset, string? Map, bool LateJoinLocked,
    int Maps, int Grids, SnapshotPlayer[] Players, SnapshotRule[] Rules, string WorldHash);

internal static class RoundSnapshotArchive
{
    internal const int Version = 1;
    private const long MaxWorldBytes = 512L * 1024 * 1024;
    private const int MaxHeaderBytes = 1024 * 1024;
    private const string World = "world.yml";
    private const string Header = "header.json";

    internal static bool ValidSlot(string name) =>
        name.Length is >= 1 and <= 32 && name.All(c =>
            c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

    private static string FileName(string root, string name)
    {
        if (string.IsNullOrEmpty(root) || !Path.IsPathFullyQualified(root) || !ValidSlot(name))
            throw new InvalidDataException("Invalid slot or user data directory.");

        return Path.Combine(root, "round-snapshots", $"round-{name.ToLowerInvariant()}.ssround");
    }

    private static void RejectLink(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Snapshot locations must not be symbolic links.");
    }

    internal static void Save(string root, string slot, SnapshotHeader header, Action<TextWriter> write)
    {
        var target = FileName(root, slot);
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        RejectLink(folder);
        RejectLink(target);
        RejectLink(target + ".previous");
        var temp = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = zip.CreateEntry(World, CompressionLevel.Fastest);
                    using var sha = SHA256.Create();
                    using (var stream = entry.Open())
                    using (var digest = new CryptoStream(stream, sha, CryptoStreamMode.Write))
                    using (var writer = new StreamWriter(digest, new UTF8Encoding(false), 64 * 1024))
                        write(writer);

                    using var manifest = zip.CreateEntry(Header, CompressionLevel.Fastest).Open();
                    JsonSerializer.Serialize(manifest, header with { WorldHash = Convert.ToHexString(sha.Hash!) });
                }
                file.Flush(flushToDisk: true);
            }

            using (var check = File.OpenRead(temp))
            using (var zip = new ZipArchive(check, ZipArchiveMode.Read))
                Verify(zip, header.Build);

            if (File.Exists(target))
                File.Replace(temp, target, target + ".previous");
            else
                File.Move(temp, target);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    internal static void Read(string root, string slot, string build, Action<SnapshotHeader, Stream> load)
    {
        var target = FileName(root, slot);
        RejectLink(Path.GetDirectoryName(target)!);
        RejectLink(target);
        using var file = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var zip = new ZipArchive(file, ZipArchiveMode.Read);
        var header = Verify(zip, build);
        using var world = zip.GetEntry(World)!.Open();
        load(header, world);
    }

    private static SnapshotHeader Verify(ZipArchive zip, string build)
    {
        if (zip.Entries.Count != 2 || zip.GetEntry(Header) is not {} manifest ||
            zip.GetEntry(World) is not {} world || manifest.Length is < 2 or > MaxHeaderBytes ||
            world.Length is < 1 or > MaxWorldBytes)
            throw new InvalidDataException("Invalid snapshot archive or size.");

        using var metadata = manifest.Open();
        var json = new byte[checked((int) manifest.Length)];
        metadata.ReadExactly(json);
        if (metadata.ReadByte() != -1)
            throw new InvalidDataException("Invalid manifest length.");
        var h = JsonSerializer.Deserialize<SnapshotHeader>(json);
        if (h is null || h.Version != Version || h.Build != build || h.RoundTicks < 0 ||
            h.RoundTicks > TimeSpan.FromDays(3650).Ticks || string.IsNullOrWhiteSpace(h.Preset) ||
            h.Maps < 1 || h.Grids < 0 || h.Players == null || h.Rules == null ||
            h.Players.Any(p => p == null || p.User == Guid.Empty) ||
            h.Players.Select(p => p.User).Distinct().Count() != h.Players.Length ||
            h.Rules.Any(r => r == null || r.Ticks < 0 || string.IsNullOrWhiteSpace(r.Name)))
            throw new InvalidDataException("Incompatible snapshot version, build or metadata.");

        using var stream = world.Open();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            total += read;
            if (total > world.Length)
                throw new InvalidDataException("Invalid world size.");
            hash.AppendData(buffer, 0, read);
        }

        if (total != world.Length || Convert.ToHexString(hash.GetHashAndReset()) != h.WorldHash)
            throw new InvalidDataException("World checksum mismatch.");

        return h;
    }
}

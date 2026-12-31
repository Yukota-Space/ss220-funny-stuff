using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Content.Server.SS220.RoundSnapshots;

internal static class ArchiveTests
{
    private static int _checks;
    private static void Check(bool result, string message)
    {
        _checks++;
        if (!result)
            throw new Exception(message);
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { _checks++; return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    public static void Main(string[] args)
    {
        var dir = args[0];
        var h = new SnapshotHeader(1, "test", 150, "extended", "Saltern", false, 1, 1,
            [new(Guid.NewGuid(), true, false)], [], "");
        foreach (var bad in new[] { "", ".", "..", "a/b", @"a\b", "/x", @"C:\abc",
            ":", " hello", "abc ", "*", "a.b", "🚀", new string('x', 33) })
            Check(!RoundSnapshotArchive.ValidSlot(bad), "Invalid slot accepted.");
        foreach (var good in new[] { "a", "latest", "A-24_b", "CON", new string('x', 32) })
            Check(RoundSnapshotArchive.ValidSlot(good), "Valid safe prefixed slot rejected.");

        void Save(string value) => RoundSnapshotArchive.Save(dir, "slot", h, w => w.Write(value));
        string Read(string version = "test")
        {
            var result = "";
            RoundSnapshotArchive.Read(dir, "slot", version, (header, data) =>
            {
                Check(header.Players.SequenceEqual(h.Players), "Roster did not round-trip.");
                result = new StreamReader(data).ReadToEnd();
            });
            return result;
        }
        Save("world 1 снег");
        Check(Read() == "world 1 снег", "UTF8 round-trip failed.");
        Throws<InvalidDataException>(() => Read("other-build"));
        Throws<IOException>(() => RoundSnapshotArchive.Save(dir, "slot", h,
            w => { w.Write("partial"); throw new IOException("fixture disk failure"); }));
        Check(Read() == "world 1 снег", "Failed save overwrote good slot.");
        Save("world 2 🍹");
        Check(Read() == "world 2 🍹", "Replacing slot failed.");
        var path = Path.Combine(dir, "round-snapshots", "round-slot.ssround");
        Check(File.Exists(path + ".previous"), "Missing previous generation.");
        Check(!Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").Any(), "Temporary generation leaked.");
        Throws<InvalidDataException>(() => RoundSnapshotArchive.Save(dir, "slot",
            h with { Players = [h.Players[0], h.Players[0]] }, w => w.Write("bad")));
        Check(Read() == "world 2 🍹", "Invalid roster published.");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            zip.GetEntry("world.yml")!.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("world.yml").Open(), Encoding.UTF8);
            writer.Write("corruption");
        }
        var called = false;
        Throws<InvalidDataException>(() => RoundSnapshotArchive.Read(dir, "slot", "test", (_, _) => called = true));
        Check(!called, "Corrupt world reached loader.");
        Console.WriteLine($"{_checks} archive assertions passed.");
    }
}

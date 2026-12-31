// © SS220, An EULA/CLA with a hosting restriction, full text: https://raw.githubusercontent.com/SerbiaStrong-220/space-station-14/master/CLA.txt
using Content.Shared.SS220.CCVars;
using Content.Shared.SS220.TTS;
using Robust.Shared.Configuration;
using Robust.Shared.ContentPack;
using Robust.Shared.Log;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Content.Server.SS220.TTS;

/// <summary>
/// Persistent on-disk cache for generated TTS audio. Stores processed audio files in the server user data directory.
/// </summary>
internal sealed class TtsDiskCache
{
    public const int MaxClipBytes = 8 * 1024 * 1024;

    private const string CacheFolder = "tts_cache";
    private const string ProviderFolder = "ntts";
    private const string FileExtension = ".ogg";

    private readonly ISawmill _log;
    private readonly string? _directory;
    private readonly object _sync = new();

    private volatile bool _enabled;
    private long _maxBytes;
    private long _totalBytes;
    private long _generation;

    public long Generation => Interlocked.Read(ref _generation);

    public bool Available => _enabled && _directory != null && Interlocked.Read(ref _maxBytes) > 0;

    public TtsDiskCache(IResourceManager resources, IConfigurationManager cfg, ISawmill log)
    {
        _log = log;

        var root = resources.UserData.RootDir;
        if (!string.IsNullOrEmpty(root))
        {
            _directory = Path.Combine(root, CacheFolder, ProviderFolder);
            try
            {
                Directory.CreateDirectory(_directory);
            }
            catch (Exception e)
            {
                _log.Warning($"Failed to create TTS disk cache directory '{_directory}': {e.Message}");
                _directory = null;
            }
        }

        cfg.OnValueChanged(CCVars220.TtsDiskCacheEnabled, v => _enabled = v, true);
        cfg.OnValueChanged(CCVars220.TtsDiskCacheMaxSizeMb, v =>
        {
            Interlocked.Exchange(ref _maxBytes, Math.Max(0, v) * 1024L * 1024L);
            if (_directory != null)
                Trim();
        }, true);

        if (_directory != null)
            RecalculateSize();
    }

    public bool TryLoad(TtsCacheKey key, TtsSystem.TtsResponse response)
    {
        if (!_enabled || _directory == null)
            return false;

        var path = GetPath(key);
        try
        {
            if (!File.Exists(path))
                return false;

            var size = new FileInfo(path).Length;
            if (size is <= 0 or > MaxClipBytes)
                return false;

            var length = (int)size;
            TtsSystem.TtsResponseManager.AllocBuffer(response, length);
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16 * 1024, FileOptions.SequentialScan))
            {
                var read = 0;
                while (read < length)
                {
                    var count = stream.Read(response.Value.Buffer, read, length - read);
                    if (count == 0)
                        break;

                    read += count;
                }

                if (read != length)
                {
                    TtsSystem.TtsResponseManager.FreeBuffer(response);
                    return false;
                }
            }

            try
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch
            {
                // Updating the access timestamp is best effort only.
            }

            return true;
        }
        catch (Exception e)
        {
            _log.Warning($"Failed to read TTS disk cache file '{path}': {e.Message}");
            TtsSystem.TtsResponseManager.FreeBuffer(response);
            return false;
        }
    }

    public void Save(TtsCacheKey key, byte[] buffer, int length, long generation)
    {
        if (!_enabled || _directory == null || length <= 0 || generation != Generation)
            return;

        if (length > Math.Min(MaxClipBytes, Interlocked.Read(ref _maxBytes)))
            return;

        var path = GetPath(key);
        var tempPath = Path.Combine(_directory, $".tmp-{Guid.NewGuid():N}");

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 16 * 1024, FileOptions.SequentialScan))
            {
                stream.Write(buffer, 0, length);
            }

            lock (_sync)
            {
                var limit = Interlocked.Read(ref _maxBytes);
                if (!_enabled || length > limit || generation != Generation)
                {
                    File.Delete(tempPath);
                    return;
                }

                long oldLength = 0;
                if (File.Exists(path))
                    oldLength = new FileInfo(path).Length;

                File.Move(tempPath, path, true);
                _totalBytes += length - oldLength;

                // Evict in batches so a full cache does not rescan the directory per phrase.
                if (_totalBytes > limit)
                    TrimCore(Math.Max(length, limit - limit / 10));
            }
        }
        catch (Exception e)
        {
            _log.Warning($"Failed to write TTS disk cache file '{path}': {e.Message}");
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Ignore cleanup errors.
            }
        }
    }

    public void Clear()
    {
        if (_directory == null)
            return;

        lock (_sync)
        {
            Interlocked.Increment(ref _generation);
            try
            {
                foreach (var file in Directory.EnumerateFiles(_directory, "*" + FileExtension))
                    File.Delete(file);
            }
            catch (Exception e)
            {
                _log.Warning($"Failed to clear TTS disk cache: {e.Message}");
            }

            _totalBytes = 0;
        }
    }

    private void RecalculateSize()
    {
        if (_directory == null)
            return;

        lock (_sync)
        {
            long total = 0;
            try
            {
                foreach (var file in new DirectoryInfo(_directory).EnumerateFiles())
                {
                    if (file.Name.StartsWith(".tmp-", StringComparison.Ordinal))
                    {
                        try
                        {
                            file.Delete();
                        }
                        catch
                        {
                            // Ignore stale temporary files.
                        }

                        continue;
                    }

                    if (!file.Extension.Equals(FileExtension, StringComparison.OrdinalIgnoreCase))
                        continue;

                    total += file.Length;
                }
            }
            catch (Exception e)
            {
                _log.Warning($"Failed to scan TTS disk cache: {e.Message}");
            }

            _totalBytes = total;
            if (_totalBytes > Interlocked.Read(ref _maxBytes))
                TrimCore();
        }
    }

    private void Trim()
    {
        lock (_sync)
        {
            TrimCore();
        }
    }

    private void TrimCore(long? target = null)
    {
        if (_directory == null)
            return;

        var maxBytes = target ?? Interlocked.Read(ref _maxBytes);
        if (_totalBytes <= maxBytes)
            return;

        try
        {
            var files = new DirectoryInfo(_directory).GetFiles("*" + FileExtension);
            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

            foreach (var file in files)
            {
                if (_totalBytes <= maxBytes)
                    break;

                var length = file.Length;
                try
                {
                    file.Delete();
                    _totalBytes = Math.Max(0, _totalBytes - length);
                }
                catch (Exception e)
                {
                    _log.Warning($"Failed to delete old TTS cache file '{file.FullName}': {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            _log.Warning($"Failed to trim TTS disk cache: {e.Message}");
        }
    }

    private string GetPath(TtsCacheKey key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key.Key));
        return Path.Combine(_directory!, Convert.ToHexString(hash) + FileExtension);
    }
}

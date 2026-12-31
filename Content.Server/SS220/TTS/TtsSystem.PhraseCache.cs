using Content.Shared.SS220.TTS;
using System.Linq;
using System.Threading.Tasks;

namespace Content.Server.SS220.TTS;

public sealed partial class TtsSystem
{
    internal sealed class TtsCache
    {
        private const int MaxBytes = 32 * 1024 * 1024;
        private const int MaxInFlight = 32;

        private sealed record Entry(TtsResponse.Reference Reference, int Bytes);
        private sealed record Flight(TtsResponse Response, TaskCompletionSource<bool> Ready);

        private readonly object _sync = new();
        private readonly Dictionary<TtsCacheKey, Entry> _cache = new();
        private readonly Queue<TtsCacheKey> _order = new();
        private readonly Dictionary<TtsCacheKey, Flight> _pending = new();
        private int _limit = 1;
        private int _bytes;
        private long _epoch;

        public int Limit
        {
            set
            {
                lock (_sync)
                {
                    _limit = Math.Max(0, value);
                    Trim();
                }
            }
        }

        public static TtsCacheKey Key(params string[] parts) =>
            new(string.Concat(parts.Select(part => $"{part.Length}:{part}")));

        public async Task<TtsResponse.Reference?> GetOrGenerate(TtsCacheKey key,
            Func<TtsResponse, Task<bool>> generate, Action onReuse)
        {
            Flight flight;
            bool owner;
            long epoch;
            TtsResponse.Reference lease;
            lock (_sync)
            {
                if (_cache.TryGetValue(key, out var entry))
                {
                    onReuse();
                    return entry.Reference.GetReference();
                }

                epoch = _epoch;
                owner = !_pending.TryGetValue(key, out flight!);
                if (owner)
                {
                    if (_pending.Count >= MaxInFlight)
                        return null;
                    flight = new(TtsResponseManager.Rent(), new(TaskCreationOptions.RunContinuationsAsynchronously));
                    _pending.Add(key, flight);
                }
                else
                    onReuse();

                lease = flight.Response.GetReference();
            }

            using (lease)
            {
                if (owner)
                {
                    bool success = false;
                    try
                    {
                        success = await generate(flight.Response);
                    }
                    finally
                    {
                        lock (_sync)
                        {
                            try
                            {
                                if (success && epoch == _epoch)
                                    Store(key, flight.Response);
                            }
                            finally
                            {
                                _pending.Remove(key);
                                flight.Ready.TrySetResult(success);
                            }
                        }
                    }
                }

                return await flight.Ready.Task ? lease.GetReference() : null;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _epoch++;
                while (_order.TryDequeue(out var key))
                    Evict(key);
            }
        }

        private void Store(TtsCacheKey key, TtsResponse response)
        {
            var bytes = response.Value.Buffer.Length;
            if (_limit == 0 || bytes > MaxBytes)
                return;

            _cache.Add(key, new(response.GetReference(), bytes));
            _order.Enqueue(key);
            _bytes += bytes;
            Trim();
        }

        private void Trim()
        {
            while (_cache.Count > _limit || _bytes > MaxBytes)
                Evict(_order.Dequeue());
        }

        private void Evict(TtsCacheKey key)
        {
            var entry = _cache[key];
            _cache.Remove(key);
            _bytes -= entry.Bytes;
            entry.Reference.Dispose();
        }
    }
}

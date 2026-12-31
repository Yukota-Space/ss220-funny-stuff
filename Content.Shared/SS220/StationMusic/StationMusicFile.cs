namespace Content.Shared.SS220.StationMusic;

public static class StationMusicFile
{
    // Accept the single bounded Vorbis stream our encoder emits before passing data to the engine.
    public static double BroadcastDuration(ReadOnlySpan<byte> pages)
    {
        if (pages.Length is < 58 or > StationMusicLimits.Output)
            return 0;
        var first = true;
        uint serial = 0, expectedPage = 0;
        long lastSample = 0;
        while (pages.Length >= 27)
        {
            if (pages[0] != 'O' || pages[1] != 'g' || pages[2] != 'g' || pages[3] != 'S' || pages[4] != 0)
                return 0;
            var header = 27 + pages[26];
            var length = header;
            if (length > pages.Length)
                return 0;
            for (var i = 27; i < header; i++)
                length += pages[i];
            if (length > pages.Length || U32(pages, 18) != expectedPage++)
                return 0;
            if (first)
            {
                serial = U32(pages, 14);
                if (pages[5] != 2 || length - header != 30)
                    return 0;
                var id = pages.Slice(header, 30);
                if (id[0] != 1 || id[1] != 'v' || id[2] != 'o' || id[3] != 'r' ||
                    id[4] != 'b' || id[5] != 'i' || id[6] != 's' || U32(id, 7) != 0 ||
                    id[11] != StationMusicLimits.Channels || U32(id, 12) != StationMusicLimits.SampleRate)
                    return 0;
                first = false;
            }
            else if (serial != U32(pages, 14) || (pages[5] & 2) != 0)
                return 0;

            var high = U32(pages, 10);
            var low = U32(pages, 6);
            if (high != uint.MaxValue || low != uint.MaxValue)
            {
                if (high != 0 || low < lastSample || low > (StationMusicLimits.Seconds + 2) * StationMusicLimits.SampleRate)
                    return 0;
                lastSample = low;
            }
            if ((pages[5] & 4) != 0)
                return length == pages.Length && high == 0 ? (double) low / StationMusicLimits.SampleRate : 0;
            pages = pages[length..];
        }
        return 0;
    }

    private static uint U32(ReadOnlySpan<byte> bytes, int at) =>
        (uint) (bytes[at] | bytes[at + 1] << 8 | bytes[at + 2] << 16 | bytes[at + 3] << 24);

    public static bool HasLayerThreeHeader(byte[] data)
    {
        if (data.Length is < 4 or > StationMusicLimits.Input)
            return false;
        var offset = 0;
        if (data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            if (data.Length < 10 || data[3] is < 2 or > 4 ||
                ((data[6] | data[7] | data[8] | data[9]) & 0x80) != 0)
                return false;
            var tagSize = data[6] << 21 | data[7] << 14 | data[8] << 7 | data[9];
            offset = 10 + tagSize + (data[3] == 4 && (data[5] & 0x10) != 0 ? 10 : 0);
        }
        // MP3 is a frame stream. A tagger may leave a nonzero preamble. Confirm at least two
        // consecutive Layer III frames with consistent sample rate/version, not mere sync bytes.
        // FFmpeg's restricted MP3 demuxer also validates the entire recording.
        var limit = Math.Min(data.Length - 4, offset + 256 * 1024);
        for (; offset <= limit; offset++)
        {
            if (TryFrame(data, offset, out var length, out var profile) &&
                TryFrame(data, offset + length, out _, out var nextProfile) && profile == nextProfile)
                return true;
        }
        return false;
    }

    private static readonly int[] Mpeg1Rates = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Rates = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];
    private static readonly int[] SampleRates = [44100, 48000, 32000];

    private static bool TryFrame(byte[] data, int offset, out int length, out int profile)
    {
        length = profile = 0;
        if (offset < 0 || offset > data.Length - 4 || data[offset] != 0xff ||
            (data[offset + 1] & 0xe6) != 0xe2)
            return false;
        var version = (data[offset + 1] >> 3) & 3;
        var bitrate = data[offset + 2] >> 4;
        var rate = (data[offset + 2] >> 2) & 3;
        if (version == 1 || bitrate is 0 or 15 || rate == 3)
            return false;
        var isMpeg1 = version == 3;
        var sampleRate = SampleRates[rate] / (isMpeg1 ? 1 : version == 2 ? 2 : 4);
        var kbps = (isMpeg1 ? Mpeg1Rates : Mpeg2Rates)[bitrate];
        length = (isMpeg1 ? 144000 : 72000) * kbps / sampleRate + ((data[offset + 2] >> 1) & 1);
        profile = version * 4 + rate;
        return length > 4 && length <= data.Length - offset;
    }
}

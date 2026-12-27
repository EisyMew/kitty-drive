using System.Buffers.Binary;
using System.Security.Cryptography;

namespace KittyDrive.Sync.Safety;

// A tag-independent signature of encoded audio, not an authorization to merge.
// Bounded range reads; never decode or fetch an entire remote library.
internal static class AudioFingerprint
{
    internal static bool Supports(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".flac";

    internal static async Task<string?> ReadAsync(string path, long length, Func<long, int, Task<byte[]>> read)
    {
        if (!Supports(path) || length < 2048) return null;
        var header = await read(0, (int)Math.Min(length, 4096)).ConfigureAwait(false);
        long start = 0;
        bool mp3 = path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase);
        if (mp3 && header.AsSpan(0, 3).SequenceEqual("ID3"u8))
        {
            if (header[3] is < 2 or > 4) return null;
            for (int k = 6; k < 10; k++)
            {
                if (header[k] >= 128) return null;
                start = (start << 7) | header[k];
            }
            start += header[3] == 4 && (header[5] & 16) != 0 ? 20 : 10;
        }
        if (!mp3)
        {
            if (!header.AsSpan(0, 4).SequenceEqual("fLaC"u8)) return null;
            start = 4;
            for (int block = 0; ; block++)
            {
                if (block >= 12 || start > length - 4) return null;
                var bytes = start + 4 <= header.Length ? header[(int)start..((int)start+4)]
                    : await read(start, 4).ConfigureAwait(false);
                start += 4 + (BinaryPrimitives.ReadUInt32BigEndian(bytes) & 0xffffff);
                if ((bytes[0] & 128) != 0) break;
            }
        }
        // Ignore a possible ID3v1 tail. Sample from frame start so changing
        // cover art and metadata padding cannot shift the sample.
        long available = length - start;
        if (mp3 && available is >= 128 and < 65664)
        {
            var tail = await read(length - 128, 3).ConfigureAwait(false);
            if (tail.AsSpan().SequenceEqual("TAG"u8)) available -= 128;
        }
        if (available < 1024) return null;
        int count = (int)Math.Min(available, 65536);
        var audio = await read(start, count).ConfigureAwait(false);
        if (audio[0] != 255 || (audio[1] & (mp3 ? 224 : 252)) != (mp3 ? 224 : 248)) return null;
        int skip = mp3 ? SeekHeaderLength(audio) : 0;
        if (audio.Length - skip < 512) return null;
        return (mp3 ? "mp3:" : "flac:") + Convert.ToHexString(SHA256.HashData(audio.AsSpan(skip)));
    }

    // MP3 remuxers can rewrite the Xing/Info seek table and encoder name
    // without changing any audio frame. Skip only a validated Layer III frame.
    private static int SeekHeaderLength(ReadOnlySpan<byte> data)
    {
        int version = (data[1] >> 3) & 3;
        if (version == 1 || (data[1] & 6) != 2) return 0;
        bool mono = (data[3] >> 6) == 3;
        int side = version == 3 ? (mono ? 17 : 32) : (mono ? 9 : 17);
        int offset = 4 + ((data[1] & 1) == 0 ? 2 : 0) + side;
        var marker = data.Slice(offset, 4);
        if (!marker.SequenceEqual("Info"u8) && !marker.SequenceEqual("Xing"u8)) return 0;
        ReadOnlySpan<int> rates = version == 3
            ? [0,32,40,48,56,64,80,96,112,128,160,192,224,256,320,0]
            : [0,8,16,24,32,40,48,56,64,80,96,112,128,144,160,0];
        int hz = ((data[2] >> 2) & 3) switch { 0 => 44100, 1 => 48000, 2 => 32000, _ => 0 };
        if (hz == 0) return 0;
        hz >>= version == 3 ? 0 : version == 2 ? 1 : 2;
        int size = (version == 3 ? 144000 : 72000) * rates[data[2] >> 4] / hz + ((data[2] >> 1) & 1);
        return size > offset + 4 && size + 1 < data.Length && data[size] == 255 &&
            (data[size + 1] & 0xfe) == (data[1] & 0xfe) ? size : 0;
    }
}

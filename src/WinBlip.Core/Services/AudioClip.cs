using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Concentus;
using NAudio.Wave;

namespace WinBlip.Core.Services;

/// <summary>Local 16-bit PCM only. Never give a remote URL or a sender's playlist to the player.</summary>
public sealed record AudioClip(byte[] Pcm, WaveFormat Format)
{
    private const int MaxPcm = 64 << 20;
    public TimeSpan Duration => TimeSpan.FromSeconds((double)Pcm.Length / Format.AverageBytesPerSecond);
    private static readonly SemaphoreSlim Decoders = new(2);

    public static async Task<AudioClip> ReadAsync(string path, CancellationToken ct)
    {
        await Decoders.WaitAsync(ct).ConfigureAwait(false);
        try { return await Task.Run(() => Decode(path, ct), ct).ConfigureAwait(false); }
        finally { Decoders.Release(); }
    }

    private static AudioClip Decode(string path, CancellationToken ct)
    {
        using var file = File.OpenRead(path);
        if (file.Length is < 12 or > 104857600) throw new InvalidDataException();
        Span<byte> h = stackalloc byte[12];
        file.ReadExactly(h);
        file.Position = 0;
        if (h.StartsWith("caff"u8)) return DecodeCaf(file, ct);
        bool wav = h.StartsWith("RIFF"u8) && h[8..].StartsWith("WAVE"u8);
        if (!wav && !h[4..].StartsWith("ftyp"u8) && !h.StartsWith("ID3"u8) && !h.StartsWith("fLaC"u8)
            && !h.StartsWith("OggS"u8) && !h.StartsWith("#!AMR"u8) && !(h[0] == 255 && (h[1] & 224) == 224))
            throw new InvalidDataException();
        if (wav)
        {
            using var wave = new WaveFileReader(file);
            if (wave.WaveFormat.Encoding == WaveFormatEncoding.Pcm && wave.WaveFormat.BitsPerSample == 16)
                return ReadPcm(wave, ct);
            file.Position = 0;
        }
        NAudio.MediaFoundation.MediaFoundationApi.Startup();
        using var reader = new StreamMediaFoundationReader(file, new MediaFoundationReader.MediaFoundationReaderSettings());
        return ReadPcm(reader, ct);
    }

    private static AudioClip ReadPcm(WaveStream reader, CancellationToken ct)
    {
        var f = reader.WaveFormat;
        if (f.BitsPerSample != 16 || f.Channels is < 1 or > 2 || f.SampleRate is < 8000 or > 192000
            || f.BlockAlign != 2 * f.Channels) throw new InvalidDataException();
        using var output = new MemoryStream();
        byte[] block = new byte[32768];
        int count;
        while ((count = reader.Read(block, 0, block.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            if (output.Length + count > MaxPcm) throw new InvalidDataException();
            output.Write(block, 0, count);
        }
        if (output.Length == 0) throw new InvalidDataException();
        return new(output.ToArray(), new WaveFormat(f.SampleRate, 16, f.Channels));
    }

    // Core Audio stores variable-length Opus packet sizes in a separate big-endian packet table.
    private static AudioClip DecodeCaf(Stream file, CancellationToken ct)
    {
        file.Position = 8;
        byte[] desc = [], table = [];
        long offset = 0;
        int length = 0;
        Span<byte> header = stackalloc byte[12];
        while (file.Position < file.Length)
        {
            ct.ThrowIfCancellationRequested();
            file.ReadExactly(header);
            long size = BinaryPrimitives.ReadInt64BigEndian(header[4..]);
            if (size == -1 && header.StartsWith("data"u8)) size = file.Length - file.Position;
            if (size < 0 || size > file.Length - file.Position) throw new InvalidDataException();
            var end = file.Position + size;
            if (header.StartsWith("desc"u8) && size == 32) file.ReadExactly(desc = new byte[32]);
            if (header.StartsWith("pakt"u8) && size is >= 24 and <= 2097152) file.ReadExactly(table = new byte[size]);
            if (header.StartsWith("data"u8) && size > 4) { offset = file.Position + 4; length = (int)size - 4; }
            file.Position = end;
        }
        if (desc.Length != 32 || length == 0) throw new InvalidDataException();
        int channels = BinaryPrimitives.ReadInt32BigEndian(desc.AsSpan(24));
        if (channels is not (1 or 2)) throw new InvalidDataException();
        file.Position = offset;
        if (desc.AsSpan(8, 4).SequenceEqual("lpcm"u8))
        {
            var rate = BinaryPrimitives.ReadDoubleBigEndian(desc);
            int flags = BinaryPrimitives.ReadInt32BigEndian(desc.AsSpan(12));
            if (length > MaxPcm || !double.IsFinite(rate) || rate is < 8000 or > 192000 || (flags & 1) != 0
                || BinaryPrimitives.ReadInt32BigEndian(desc.AsSpan(28)) != 16 || length % (2 * channels) != 0)
                throw new InvalidDataException();
            byte[] pcm = new byte[length];
            file.ReadExactly(pcm);
            if ((flags & 2) == 0)
                for (int i = 0; i < length; i += 2) (pcm[i], pcm[i+1]) = (pcm[i+1], pcm[i]);
            return new(pcm, new WaveFormat((int)rate, 16, channels));
        }
        if (!desc.AsSpan(8, 4).SequenceEqual("opus"u8)) throw new InvalidDataException();
        int fixedSize = BinaryPrimitives.ReadInt32BigEndian(desc.AsSpan(16));
        if (fixedSize == 0 && table.Length == 0) throw new InvalidDataException();
        long packets = table.Length > 0 ? BinaryPrimitives.ReadInt64BigEndian(table) : length / fixedSize;
        if (packets is < 1 or > 500000) throw new InvalidDataException();
        using var decoder = OpusCodecFactory.CreateDecoder(48000, channels);
        using var output = new MemoryStream();
        var samples = new short[5760 * channels];
        byte[] packet = new byte[8192];
        int cursor = 24;
        for (int i = 0; i < packets; i++)
        {
            ct.ThrowIfCancellationRequested();
            int size = fixedSize;
            if (size == 0)
            {
                byte next;
                do
                {
                    if (cursor >= table.Length || size > 64) throw new InvalidDataException();
                    next = table[cursor++];
                    size = (size << 7) | (next & 127);
                } while ((next & 128) != 0);
            }
            if (size <= 0 || size > packet.Length || size > length) throw new InvalidDataException();
            file.ReadExactly(packet.AsSpan(0, size));
            length -= size;
            int frames = decoder.Decode(packet.AsSpan(0, size), samples, 5760, false);
            if (frames <= 0 || output.Length + frames * channels * 2 > MaxPcm) throw new InvalidDataException();
            output.Write(MemoryMarshal.AsBytes(samples.AsSpan(0, frames * channels)));
        }
        return new(output.ToArray(), new WaveFormat(48000, 16, channels));
    }

    public double[] Peaks(int bars)
    {
        var levels = new double[bars];
        var samples = MemoryMarshal.Cast<byte, short>(Pcm);
        for (int i = 0; i < samples.Length; i++)
        {
            int bar = (int)((long)i * bars / samples.Length);
            levels[bar] = Math.Max(levels[bar], Math.Abs((int)samples[i]));
        }
        var peak = Math.Max(1, levels.Max());
        return levels.Select(level => Math.Sqrt(level / peak)).ToArray();
    }
}

using System.Buffers.Binary;
using System.Text;
using NLayer;
using NVorbis;

namespace Fensalir.Audio;

public enum AudioFormat
{
    Auto,
    Wav,
    Ogg,
    Mp3
}

/// <summary>
/// Pure-managed decoder for WAV (PCM 8/16/24/32, IEEE Float32, WAVE_FORMAT_EXTENSIBLE),
/// OGG Vorbis (via NVorbis), and MP3 (via NLayer).
/// </summary>
public static class AudioDecoder
{
    private const ushort WaveFormatPcm = 1;
    private const ushort WaveFormatIeeeFloat = 3;
    private const ushort WaveFormatExtensible = 0xFFFE;

    private static readonly Guid SubTypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubTypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    public static AudioClip LoadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var hint = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" => AudioFormat.Wav,
            ".ogg" => AudioFormat.Ogg,
            ".mp3" => AudioFormat.Mp3,
            _ => AudioFormat.Auto
        };

        using var stream = File.OpenRead(path);
        return Decode(stream, hint);
    }

    public static AudioClip Decode(Stream stream, AudioFormat formatHint = AudioFormat.Auto)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Stream workingStream = stream;
        MemoryStream? ownedMemory = null;
        try
        {
            if (!stream.CanSeek)
            {
                ownedMemory = new MemoryStream();
                stream.CopyTo(ownedMemory);
                ownedMemory.Position = 0;
                workingStream = ownedMemory;
            }

            var format = formatHint == AudioFormat.Auto ? SniffFormat(workingStream) : formatHint;
            return format switch
            {
                AudioFormat.Wav => DecodeWavStream(workingStream),
                AudioFormat.Ogg => DecodeOgg(workingStream),
                AudioFormat.Mp3 => DecodeMp3(workingStream),
                _ => throw new InvalidDataException("Unable to determine audio format.")
            };
        }
        finally
        {
            ownedMemory?.Dispose();
        }
    }

    public static AudioClip DecodeWav(ReadOnlySpan<byte> data)
    {
        if (data.Length < 12)
        {
            throw new InvalidDataException("WAV data is truncated: missing RIFF/WAVE header.");
        }

        if (!data[..4].SequenceEqual("RIFF"u8) || !data.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            throw new InvalidDataException("Invalid WAV header: expected RIFF/WAVE signature.");
        }

        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4, 4));
        if (riffSize < 4 || 8L + riffSize > data.Length)
        {
            throw new InvalidDataException("WAV RIFF container size is invalid or truncated.");
        }

        var seenFmt = false;
        var seenData = false;
        var isFloat = false;
        ushort channels = 0;
        uint sampleRate = 0;
        ushort blockAlign = 0;
        ushort bitsPerSample = 0;
        ReadOnlySpan<byte> pcmData = default;

        var offset = 12;
        var riffEnd = (int)Math.Min(data.Length, 8L + riffSize);
        while (offset + 8 <= riffEnd)
        {
            var chunkId = data.Slice(offset, 4);
            var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 4, 4));
            var payloadStart = offset + 8;
            if (payloadStart + (long)chunkSize > data.Length)
            {
                throw new InvalidDataException($"WAV chunk '{Encoding.ASCII.GetString(chunkId)}' is truncated.");
            }

            var payload = data.Slice(payloadStart, (int)chunkSize);
            if (chunkId.SequenceEqual("fmt "u8))
            {
                ParseFmtChunk(payload, out isFloat, out channels, out sampleRate, out blockAlign, out bitsPerSample);
                seenFmt = true;
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                pcmData = payload;
                seenData = true;
            }

            var paddedSize = (long)chunkSize + (chunkSize & 1u);
            var nextOffset = payloadStart + paddedSize;
            if (nextOffset > data.Length)
            {
                nextOffset = payloadStart + (long)chunkSize;
            }

            offset = (int)nextOffset;
        }

        if (!seenFmt || !seenData)
        {
            throw new InvalidDataException("WAV data is missing required 'fmt ' or 'data' chunk.");
        }

        if (pcmData.Length % blockAlign != 0)
        {
            throw new InvalidDataException("WAV 'data' chunk length is not aligned to blockAlign (truncated frame).");
        }

        var frameCount = pcmData.Length / blockAlign;
        var bytesPerSample = bitsPerSample / 8;
        var decoded = new float[frameCount * channels];

        var sampleIndex = 0;
        for (var frame = 0; frame < frameCount; frame++)
        {
            var frameBase = frame * blockAlign;
            for (var ch = 0; ch < channels; ch++)
            {
                var sampleOffset = frameBase + ch * bytesPerSample;
                decoded[sampleIndex++] = ReadWavSample(pcmData.Slice(sampleOffset, bytesPerSample), bitsPerSample, isFloat);
            }
        }

        return BuildClipWithChannelFold(decoded, (int)sampleRate, channels);
    }

    public static AudioClip DecodeOgg(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Stream workingStream = stream;
        MemoryStream? ownedMemory = null;
        try
        {
            if (!stream.CanSeek)
            {
                ownedMemory = new MemoryStream();
                stream.CopyTo(ownedMemory);
                ownedMemory.Position = 0;
                workingStream = ownedMemory;
            }

            using var reader = new VorbisReader(workingStream, closeOnDispose: false);
            var sampleRate = reader.SampleRate;
            var channels = reader.Channels;
            if (sampleRate <= 0 || channels <= 0)
            {
                throw new InvalidDataException("Invalid OGG Vorbis stream metadata.");
            }

            var buffer = new float[4096 * channels];
            var allSamples = new List<float>();
            while (true)
            {
                var read = reader.ReadSamples(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                allSamples.AddRange(buffer.AsSpan(0, read));
            }

            if (allSamples.Count == 0)
            {
                throw new InvalidDataException("OGG Vorbis stream contained no audio frames.");
            }

            var raw = allSamples.ToArray();
            return BuildClipWithChannelFold(raw, sampleRate, channels);
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or FormatException)
        {
            throw new InvalidDataException($"Failed to decode OGG Vorbis stream: {ex.Message}", ex);
        }
        finally
        {
            ownedMemory?.Dispose();
        }
    }

    public static AudioClip DecodeMp3(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Stream workingStream = stream;
        MemoryStream? ownedMemory = null;
        try
        {
            if (!stream.CanSeek)
            {
                ownedMemory = new MemoryStream();
                stream.CopyTo(ownedMemory);
                ownedMemory.Position = 0;
                workingStream = ownedMemory;
            }

            using var nonClosing = new NonClosingStream(workingStream);
            using var mpeg = new MpegFile(nonClosing);
            var sampleRate = mpeg.SampleRate;
            var channels = mpeg.Channels;
            if (sampleRate <= 0 || channels <= 0)
            {
                throw new InvalidDataException("Invalid MP3 stream metadata.");
            }

            var buffer = new float[4096 * channels];
            var allSamples = new List<float>();
            while (true)
            {
                var read = mpeg.ReadSamples(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                allSamples.AddRange(buffer.AsSpan(0, read));
            }

            if (allSamples.Count == 0)
            {
                throw new InvalidDataException("MP3 stream contained no audio frames.");
            }

            var raw = allSamples.ToArray();
            return BuildClipWithChannelFold(raw, sampleRate, channels);
        }
        catch (Exception ex) when (ex is EndOfStreamException or ArgumentException or FormatException)
        {
            throw new InvalidDataException($"Failed to decode MP3 stream: {ex.Message}", ex);
        }
        finally
        {
            ownedMemory?.Dispose();
        }
    }

    private static AudioClip DecodeWavStream(Stream stream)
    {
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return DecodeWav(ms.ToArray());
    }

    private static AudioFormat SniffFormat(Stream stream)
    {
        var origin = stream.Position;
        var probeLen = (int)Math.Min(4096, Math.Max(0, stream.Length - origin));
        var header = new byte[probeLen];
        var totalRead = 0;
        while (totalRead < probeLen)
        {
            var n = stream.Read(header, totalRead, probeLen - totalRead);
            if (n <= 0)
            {
                break;
            }

            totalRead += n;
        }

        stream.Position = origin;
        var span = header.AsSpan(0, totalRead);

        if (span.Length >= 12 && span[..4].SequenceEqual("RIFF"u8) && span.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            return AudioFormat.Wav;
        }

        if (span.Length >= 4 && span[..4].SequenceEqual("OggS"u8))
        {
            return AudioFormat.Ogg;
        }

        if (span.Length >= 3 && span[..3].SequenceEqual("ID3"u8))
        {
            return AudioFormat.Mp3;
        }

        for (var i = 0; i + 1 < span.Length; i++)
        {
            if (span[i] == 0xFF && (span[i + 1] & 0xE0) == 0xE0)
            {
                return AudioFormat.Mp3;
            }
        }

        throw new InvalidDataException("Unrecognized audio stream format.");
    }

    private static void ParseFmtChunk(
        ReadOnlySpan<byte> fmt,
        out bool isFloat,
        out ushort channels,
        out uint sampleRate,
        out ushort blockAlign,
        out ushort bitsPerSample)
    {
        if (fmt.Length < 16)
        {
            throw new InvalidDataException("WAV 'fmt ' chunk is truncated.");
        }

        var formatTag = BinaryPrimitives.ReadUInt16LittleEndian(fmt[..2]);
        channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(2, 2));
        sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(fmt.Slice(4, 4));
        blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(12, 2));
        bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(14, 2));

        if (channels == 0 || sampleRate == 0 || sampleRate > int.MaxValue)
        {
            throw new InvalidDataException("WAV 'fmt ' chunk has invalid channel count or sample rate.");
        }

        switch (formatTag)
        {
            case WaveFormatPcm:
                isFloat = false;
                break;
            case WaveFormatIeeeFloat:
                isFloat = true;
                break;
            case WaveFormatExtensible:
            {
                if (fmt.Length < 40)
                {
                    throw new InvalidDataException("WAVE_FORMAT_EXTENSIBLE 'fmt ' chunk is truncated.");
                }

                var cbSize = BinaryPrimitives.ReadUInt16LittleEndian(fmt.Slice(16, 2));
                if (cbSize < 22)
                {
                    throw new InvalidDataException($"WAVE_FORMAT_EXTENSIBLE cbSize ({cbSize}) must be at least 22.");
                }

                var subFormat = new Guid(fmt.Slice(24, 16));
                if (subFormat == SubTypePcm)
                {
                    isFloat = false;
                }
                else if (subFormat == SubTypeIeeeFloat)
                {
                    isFloat = true;
                }
                else
                {
                    throw new InvalidDataException($"Unsupported WAVE_FORMAT_EXTENSIBLE SubFormat GUID: {subFormat}.");
                }

                break;
            }
            default:
                throw new InvalidDataException($"Unsupported or compressed WAV format tag: 0x{formatTag:X4}.");
        }

        if (isFloat)
        {
            if (bitsPerSample != 32)
            {
                throw new InvalidDataException($"Unsupported IEEE Float WAV bit depth: {bitsPerSample}.");
            }
        }
        else if (bitsPerSample is not (8 or 16 or 24 or 32))
        {
            throw new InvalidDataException($"Unsupported PCM WAV bit depth: {bitsPerSample}.");
        }

        var minBlockAlign = channels * (bitsPerSample / 8);
        if (blockAlign < minBlockAlign)
        {
            throw new InvalidDataException($"Invalid WAV blockAlign {blockAlign} for {channels} channels at {bitsPerSample}-bit.");
        }
    }

    private static float ReadWavSample(ReadOnlySpan<byte> bytes, ushort bitsPerSample, bool isFloat)
    {
        if (isFloat)
        {
            var value = BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(bytes));
            return float.IsFinite(value) ? value : 0.0f;
        }

        return bitsPerSample switch
        {
            8 => (bytes[0] - 128) / 128.0f,
            16 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768.0f,
            24 => ReadInt24LittleEndian(bytes) / 8388608.0f,
            32 => (float)(BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648.0),
            _ => throw new InvalidDataException($"Unsupported PCM bit depth: {bitsPerSample}.")
        };
    }

    private static int ReadInt24LittleEndian(ReadOnlySpan<byte> bytes)
    {
        var value = bytes[0] | (bytes[1] << 8) | (bytes[2] << 16);
        if ((value & 0x800000) != 0)
        {
            value |= unchecked((int)0xFF000000);
        }

        return value;
    }

    internal static AudioClip BuildClipWithChannelFold(float[] interleaved, int sampleRate, int channels)
    {
        if (channels is 1 or 2)
        {
            return new AudioClip(interleaved, sampleRate, channels);
        }

        var frameCount = interleaved.Length / channels;
        var stereo = new float[frameCount * 2];
        const float centerWeight = 0.70710677f;

        if (channels == 6)
        {
            // Standard 5.1 layout: 0=FL, 1=FR, 2=FC, 3=LFE, 4=BL/SL, 5=BR/SR.
            // Fold LFE equally (0.5/0.5) and normalize by total channel weights so correlated full-scale input stays <= 1.0f.
            const float lfeWeight = 0.5f;
            const float invTotalWeight = 1.0f / (1.0f + centerWeight + lfeWeight + centerWeight);
            for (var f = 0; f < frameCount; f++)
            {
                var baseIdx = f * 6;
                var fl = interleaved[baseIdx];
                var fr = interleaved[baseIdx + 1];
                var fc = interleaved[baseIdx + 2] * centerWeight;
                var lfe = interleaved[baseIdx + 3] * lfeWeight;
                var bl = interleaved[baseIdx + 4] * centerWeight;
                var br = interleaved[baseIdx + 5] * centerWeight;
                stereo[f * 2] = (fl + fc + lfe + bl) * invTotalWeight;
                stereo[f * 2 + 1] = (fr + fc + lfe + br) * invTotalWeight;
            }

            return new AudioClip(stereo, sampleRate, 2);
        }

        // General multichannel (>2ch) stereo fold normalized per side so correlated full-scale input stays <= 1.0f.
        var leftWeightSum = 0.0f;
        var rightWeightSum = 0.0f;
        for (var ch = 0; ch < channels; ch++)
        {
            if (ch == 2)
            {
                leftWeightSum += centerWeight;
                rightWeightSum += centerWeight;
            }
            else if ((ch & 1) == 0)
            {
                leftWeightSum += 1.0f;
            }
            else
            {
                rightWeightSum += 1.0f;
            }
        }

        var invLeft = 1.0f / MathF.Max(1.0f, leftWeightSum);
        var invRight = 1.0f / MathF.Max(1.0f, rightWeightSum);
        for (var f = 0; f < frameCount; f++)
        {
            var baseIdx = f * channels;
            var left = 0.0f;
            var right = 0.0f;
            for (var ch = 0; ch < channels; ch++)
            {
                var s = interleaved[baseIdx + ch];
                if (ch == 2)
                {
                    left += s * centerWeight;
                    right += s * centerWeight;
                }
                else if ((ch & 1) == 0)
                {
                    left += s;
                }
                else
                {
                    right += s;
                }
            }

            stereo[f * 2] = left * invLeft;
            stereo[f * 2 + 1] = right * invRight;
        }

        return new AudioClip(stereo, sampleRate, 2);
    }

    private sealed class NonClosingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

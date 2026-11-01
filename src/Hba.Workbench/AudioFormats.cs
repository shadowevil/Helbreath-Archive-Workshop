using System;
using System.Buffers.Binary;
using Hba.Core;

namespace Hba.Workbench;

// Audio format detection by content (WB-0060), free of any window or device state. The player
// picks its decoder from this, the viewer decides from it whether a Data entry is audio, Add File
// decides from it which sounds become Audio entries, and automation reports it from get_entry.
public enum AudioFormat { Unknown, WavPcm, WavFloat, WavOther, Mp3, OggVorbis, OggOpus, Flac, Mp4Aac, Wma }

// Name: a short lowercase label ("wav pcm", "wav float", "wav adpcm", "mp3", "ogg vorbis", "ogg opus",
// "flac", "aac (mp4)", "wma"). DurationSec is null when it is not cheap to know from the header.
public sealed record AudioInfo(AudioFormat Format, string Name, int SampleRate, int Channels, double? DurationSec);

// The player's state, as reported to automation.
// State: "opening" (decoder not open yet) | "playing" | "paused" | "stopped". Error: why it cannot
// play, or null.
public sealed record AudioStatus(string Path, string Format, int SampleRate, int Channels,
    double DurationSec, double PositionSec, string State, string? Error);

public static class AudioProbe
{
    // Detection by content (magic bytes) first; pathHint (the extension) breaks ties only.
    // Returns null when the bytes are not audio. Only headers are read (plus, for Ogg, the last
    // page's granule position), so this is cheap enough for the UI thread. Total: it never throws -
    // a malformed header is "not audio", never a crash of the viewer or of Add File.
    public static AudioInfo? Detect(ReadOnlySpan<byte> data, string? pathHint)
    {
        try
        {
            return DetectCore(data, pathHint);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return null; // every bound is checked; this is the guard for one that is not
        }
    }

    // Detect without the guard: internal so tests can prove no input reaches it (any exception
    // here is a missing bound check).
    internal static AudioInfo? DetectCore(ReadOnlySpan<byte> data, string? pathHint)
    {
        if (data.Length < 4)
        {
            return null;
        }
        if (Is(data, 0, "RIFF") && data.Length >= 12 && Is(data, 8, "WAVE"))
        {
            return TryReadWav(data, out var wav) ? WavInfo(wav) : null;
        }
        if (Is(data, 0, "OggS"))
        {
            return DetectOgg(data);
        }
        if (Is(data, 0, "fLaC"))
        {
            return DetectFlac(data, 0);
        }
        if (data.Length >= 8 && Is(data, 4, "ftyp"))
        {
            return DetectMp4(data, pathHint);
        }
        if (data.Length >= 16 && data[..16].SequenceEqual(AsfHeaderGuid))
        {
            return DetectAsf(data);
        }
        if (Is(data, 0, "ID3") && data.Length >= 10)
        {
            // An ID3v2 tag fronts mp3 (and sometimes flac): skip it, then look at what follows.
            int size = (data[6] & 0x7F) << 21 | (data[7] & 0x7F) << 14 | (data[8] & 0x7F) << 7 | (data[9] & 0x7F);
            int after = 10 + size + ((data[5] & 0x10) != 0 ? 10 : 0); // footer flag
            if (after + 4 <= data.Length && Is(data, after, "fLaC"))
            {
                return DetectFlac(data, after);
            }
            // A tag is evidence enough: one valid frame header after it makes it mp3.
            return DetectMpeg(data, SkipPadding(data, after), requireTwoFrames: false, pathHint);
        }
        if (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0)
        {
            // A bare frame sync is weak evidence (any binary can start 0xFF 0xEx): ask for a second
            // frame where the first says it ends, unless the extension already says mp3 / aac.
            return DetectMpeg(data, 0, requireTwoFrames: !HasExtension(pathHint, ".mp3", ".mp2", ".mpga", ".aac"), pathHint);
        }
        return null;
    }

    // The header fields a WAV file's fmt and data chunks give.
    internal readonly record struct WavHeader(int Tag, int Channels, int SampleRate, int ByteRate,
        int BlockAlign, int BitsPerSample, long DataBytes);

    // Reads a RIFF/WAVE fmt chunk (and the data chunk's length, when present). For
    // WAVE_FORMAT_EXTENSIBLE the tag is the subformat's (the first two bytes of its GUID).
    internal static bool TryReadWav(ReadOnlySpan<byte> data, out WavHeader header)
    {
        header = default;
        bool haveFmt = false;
        long dataBytes = -1;
        int pos = 12;
        while (pos + 8 <= data.Length)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[(pos + 4)..]);
            int body = pos + 8;
            if (Is(data, pos, "fmt ") && size >= 16 && body + 16 <= data.Length)
            {
                int tag = BinaryPrimitives.ReadUInt16LittleEndian(data[body..]);
                if (tag == 0xFFFE && size >= 40 && body + 26 <= data.Length)
                {
                    tag = BinaryPrimitives.ReadUInt16LittleEndian(data[(body + 24)..]);
                }
                header = new WavHeader(
                    tag,
                    BinaryPrimitives.ReadUInt16LittleEndian(data[(body + 2)..]),
                    (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(data[(body + 4)..])),
                    (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(data[(body + 8)..])),
                    BinaryPrimitives.ReadUInt16LittleEndian(data[(body + 12)..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(data[(body + 14)..]),
                    -1);
                haveFmt = true;
            }
            else if (Is(data, pos, "data"))
            {
                // A streamed writer may leave 0 or 0xFFFFFFFF: then the data runs to the end.
                long avail = data.Length - body;
                dataBytes = size == 0 || size == uint.MaxValue || size > avail ? avail : size;
                break;
            }
            long next = (long)body + size + (size & 1); // chunks are word-aligned
            if (next > int.MaxValue)
            {
                break;
            }
            pos = (int)next;
        }
        if (!haveFmt)
        {
            return false;
        }
        header = header with { DataBytes = dataBytes };
        return true;
    }

    private static AudioInfo WavInfo(WavHeader h)
    {
        (AudioFormat format, string name) = h.Tag switch
        {
            1 => (AudioFormat.WavPcm, "wav pcm"),
            3 => (AudioFormat.WavFloat, "wav float"),
            2 or 0x11 => (AudioFormat.WavOther, "wav adpcm"),
            6 => (AudioFormat.WavOther, "wav a-law"),
            7 => (AudioFormat.WavOther, "wav mu-law"),
            0x55 => (AudioFormat.WavOther, "wav mp3"),
            _ => (AudioFormat.WavOther, $"wav format 0x{h.Tag:x4}"),
        };
        double? duration = h.DataBytes >= 0 && h.ByteRate > 0 ? (double)h.DataBytes / h.ByteRate : null;
        return new AudioInfo(format, name, h.SampleRate, h.Channels, duration);
    }

    // The first packet of an Ogg stream names its codec: "\x01vorbis" (identification header) or
    // "OpusHead". Other Ogg streams (Theora video, Speex, Ogg FLAC) are not detected.
    private static AudioInfo? DetectOgg(ReadOnlySpan<byte> data)
    {
        if (data.Length < 27)
        {
            return null;
        }
        int segments = data[26];
        int packet = 27 + segments;
        if (packet + 8 > data.Length)
        {
            return null;
        }
        if (data[packet] == 0x01 && Is(data, packet + 1, "vorbis") && packet + 16 <= data.Length)
        {
            int channels = data[packet + 11];
            int rate = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(data[(packet + 12)..]));
            long? granule = LastOggGranule(data);
            double? duration = granule is long g && rate > 0 ? (double)g / rate : null;
            return new AudioInfo(AudioFormat.OggVorbis, "ogg vorbis", rate, channels, duration);
        }
        if (Is(data, packet, "OpusHead") && packet + 12 <= data.Length)
        {
            // Opus always decodes at 48 kHz; the header's "input sample rate" is informational.
            int channels = data[packet + 9];
            int preSkip = BinaryPrimitives.ReadUInt16LittleEndian(data[(packet + 10)..]);
            long? granule = LastOggGranule(data);
            double? duration = granule is long g ? Math.Max(0, g - preSkip) / 48000.0 : null;
            return new AudioInfo(AudioFormat.OggOpus, "ogg opus", 48000, channels, duration);
        }
        return null;
    }

    // The granule position (sample frames, for Vorbis and Opus) of the last Ogg page of the first
    // page's logical stream (its serial), found by scanning back from the end. Pages of other
    // streams and pages with no granule (-1, no packet ends there) are skipped. Null when no such
    // page is found in the last 64 KB.
    internal static long? LastOggGranule(ReadOnlySpan<byte> data)
    {
        if (data.Length < 27 || !Is(data, 0, "OggS"))
        {
            return null;
        }
        uint serial = BinaryPrimitives.ReadUInt32LittleEndian(data[14..]);
        int stop = Math.Max(0, data.Length - 65536);
        for (int i = data.Length - 27; i >= stop; i--)
        {
            if (data[i] == (byte)'O' && Is(data, i, "OggS") && data[i + 4] == 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(data[(i + 14)..]) == serial)
            {
                long granule = BinaryPrimitives.ReadInt64LittleEndian(data[(i + 6)..]);
                if (granule >= 0)
                {
                    return granule;
                }
            }
        }
        return null;
    }

    // STREAMINFO is the first metadata block: 20 bits rate, 3 bits channels-1, 5 bits bps-1,
    // 36 bits total samples, starting 10 bytes into the block.
    private static AudioInfo? DetectFlac(ReadOnlySpan<byte> data, int start)
    {
        int si = start + 8;
        if (si + 18 > data.Length || (data[start + 4] & 0x7F) != 0)
        {
            return new AudioInfo(AudioFormat.Flac, "flac", 0, 0, null);
        }
        int rate = data[si + 10] << 12 | data[si + 11] << 4 | data[si + 12] >> 4;
        int channels = ((data[si + 12] >> 1) & 0x07) + 1;
        long samples = (long)(data[si + 13] & 0x0F) << 32 | (long)data[si + 14] << 24 | (long)data[si + 15] << 16 |
                       (long)data[si + 16] << 8 | data[si + 17];
        double? duration = samples > 0 && rate > 0 ? (double)samples / rate : null;
        return new AudioInfo(AudioFormat.Flac, "flac", rate, channels, duration);
    }

    // MPEG audio frame header tables (layer III unless noted). Index [version][layer][bitrateIndex].
    private static readonly int[,] BitratesV1 =
    {
        { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 }, // layer I
        { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 },    // layer II
        { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 },     // layer III
    };
    private static readonly int[,] BitratesV2 =
    {
        { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 },
        { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 },
        { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 },
    };
    private static readonly int[] RatesV1 = { 44100, 48000, 32000 };
    private static readonly int[] AdtsRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

    private readonly record struct MpegFrame(int Version, int Layer, int Bitrate, int SampleRate, int Channels,
        int Length, int SamplesPerFrame, int SideInfo);

    // Parses an MPEG-1/2/2.5 audio frame header at `pos`; null when it is not a valid one.
    // version: 1, 2 or 25; layer: 1..3.
    private static MpegFrame? ReadMpegFrame(ReadOnlySpan<byte> data, int pos)
    {
        if (pos < 0 || pos + 4 > data.Length || data[pos] != 0xFF || (data[pos + 1] & 0xE0) != 0xE0)
        {
            return null;
        }
        int versionBits = (data[pos + 1] >> 3) & 3;   // 0 = 2.5, 1 = reserved, 2 = 2, 3 = 1
        int layerBits = (data[pos + 1] >> 1) & 3;     // 0 = reserved, 1 = III, 2 = II, 3 = I
        int bitrateIndex = data[pos + 2] >> 4;
        int rateIndex = (data[pos + 2] >> 2) & 3;
        if (versionBits == 1 || layerBits == 0 || bitrateIndex is 0 or 15 || rateIndex == 3)
        {
            return null; // free-format bitrate (0) is not accepted: its frame length is not in the header
        }
        int version = versionBits == 3 ? 1 : versionBits == 2 ? 2 : 25;
        int layer = 4 - layerBits;
        int bitrate = (version == 1 ? BitratesV1 : BitratesV2)[layer - 1, bitrateIndex] * 1000;
        int rate = RatesV1[rateIndex] / (version == 1 ? 1 : version == 2 ? 2 : 4);
        int padding = (data[pos + 2] >> 1) & 1;
        int channels = (data[pos + 3] >> 6) == 3 ? 1 : 2;
        int samples = layer == 1 ? 384 : layer == 2 || version == 1 ? 1152 : 576;
        int length = layer == 1
            ? (12 * bitrate / rate + padding) * 4
            : samples / 8 * bitrate / rate + padding;
        int sideInfo = version == 1 ? (channels == 1 ? 17 : 32) : (channels == 1 ? 9 : 17);
        return new MpegFrame(version, layer, bitrate, rate, channels, length, samples, sideInfo);
    }

    private static AudioInfo? DetectMpeg(ReadOnlySpan<byte> data, int pos, bool requireTwoFrames, string? pathHint)
    {
        if (pos + 4 > data.Length)
        {
            return null;
        }
        // ADTS (raw AAC) shares the 12-bit sync but has the "reserved" layer 00.
        if (data[pos] == 0xFF && (data[pos + 1] & 0xF6) == 0xF0 && pos + 7 <= data.Length)
        {
            int rateIndex = (data[pos + 2] >> 2) & 0x0F;
            int channelConfig = (data[pos + 2] & 1) << 2 | data[pos + 3] >> 6;
            int frameLength = (data[pos + 3] & 3) << 11 | data[pos + 4] << 3 | data[pos + 5] >> 5;
            if (rateIndex >= AdtsRates.Length || frameLength < 7)
            {
                return null;
            }
            if (requireTwoFrames)
            {
                int next = pos + frameLength;
                if (next + 2 > data.Length || data[next] != 0xFF || (data[next + 1] & 0xF6) != 0xF0)
                {
                    return null;
                }
            }
            return new AudioInfo(AudioFormat.Mp4Aac, "aac (adts)", AdtsRates[rateIndex], channelConfig, null);
        }

        if (ReadMpegFrame(data, pos) is not { } frame)
        {
            return null;
        }
        if (requireTwoFrames && ReadMpegFrame(data, pos + frame.Length) is null)
        {
            return null;
        }
        string name = frame.Layer == 3 ? "mp3" : frame.Layer == 2 ? "mp2" : "mp1";

        // Duration: exact from a Xing / Info / VBRI header when the encoder wrote one; otherwise a
        // constant-bitrate estimate, only when the first two frames agree on the bitrate.
        double? duration = null;
        int xing = pos + 4 + frame.SideInfo;
        int vbri = pos + 4 + 32;
        if (xing + 12 <= data.Length && (Is(data, xing, "Xing") || Is(data, xing, "Info")) && (data[xing + 7] & 1) != 0)
        {
            uint frames = BinaryPrimitives.ReadUInt32BigEndian(data[(xing + 8)..]);
            duration = (double)frames * frame.SamplesPerFrame / frame.SampleRate;
        }
        else if (vbri + 18 <= data.Length && Is(data, vbri, "VBRI"))
        {
            uint frames = BinaryPrimitives.ReadUInt32BigEndian(data[(vbri + 14)..]);
            duration = (double)frames * frame.SamplesPerFrame / frame.SampleRate;
        }
        else if (ReadMpegFrame(data, pos + frame.Length) is { } next && next.Bitrate == frame.Bitrate)
        {
            duration = (data.Length - pos) * 8.0 / frame.Bitrate;
        }
        return new AudioInfo(AudioFormat.Mp3, name, frame.SampleRate, frame.Channels, duration);
    }

    private static int SkipPadding(ReadOnlySpan<byte> data, int pos)
    {
        // Some taggers pad after the ID3 tag with zeros; the first frame follows.
        int limit = Math.Min(data.Length, pos + 4096);
        while (pos < limit && data[pos] == 0)
        {
            pos++;
        }
        return pos;
    }

    // ISO BMFF (mp4 / m4a / 3gp / mov with ftyp). Audio when the major or a compatible brand is an
    // audio brand, when the extension says audio, or when a track's handler is 'soun'. A video mp4
    // with a sound track counts: its audio is what the player can play.
    private static AudioInfo? DetectMp4(ReadOnlySpan<byte> data, string? pathHint)
    {
        bool audioBrand = false;
        uint ftypSize = BinaryPrimitives.ReadUInt32BigEndian(data);
        int ftypEnd = (int)Math.Min(data.Length, Math.Max(8, ftypSize));
        for (int b = 8; b + 4 <= ftypEnd; b += 4)
        {
            if (b == 12)
            {
                continue; // minor_version, not a brand
            }
            if (Is(data, b, "M4A ") || Is(data, b, "M4B ") || Is(data, b, "M4P ") || Is(data, b, "F4A ") || Is(data, b, "F4B "))
            {
                audioBrand = true;
            }
        }

        AudioInfo? track = FindSoundTrack(data);
        if (track is not null)
        {
            return track;
        }
        if (audioBrand || HasExtension(pathHint, ".m4a", ".m4b", ".m4p", ".aac", ".f4a"))
        {
            return new AudioInfo(AudioFormat.Mp4Aac, "aac (mp4)", 0, 0, null);
        }
        return null;
    }

    // Walks moov / trak / mdia for a track whose hdlr is 'soun'; reads its mdhd duration and its
    // first sample entry (codec fourcc, channels, rate).
    private static AudioInfo? FindSoundTrack(ReadOnlySpan<byte> data)
    {
        foreach (var (moov, moovEnd) in Boxes(data, 0, data.Length, "moov"))
        {
            foreach (var (trak, trakEnd) in Boxes(data, moov, moovEnd, "trak"))
            {
                foreach (var (mdia, mdiaEnd) in Boxes(data, trak, trakEnd, "mdia"))
                {
                    bool sound = false;
                    double? duration = null;
                    foreach (var (hdlr, hdlrEnd) in Boxes(data, mdia, mdiaEnd, "hdlr"))
                    {
                        sound |= hdlr + 12 <= hdlrEnd && Is(data, hdlr + 8, "soun");
                    }
                    if (!sound)
                    {
                        continue;
                    }
                    foreach (var (mdhd, mdhdEnd) in Boxes(data, mdia, mdiaEnd, "mdhd"))
                    {
                        if (mdhd + 4 > mdhdEnd)
                        {
                            continue; // too short to hold even its version
                        }
                        int version = data[mdhd];
                        int at = mdhd + (version == 1 ? 20 : 12);
                        if (at + (version == 1 ? 12 : 8) <= mdhdEnd)
                        {
                            uint scale = BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
                            ulong length = version == 1
                                ? BinaryPrimitives.ReadUInt64BigEndian(data[(at + 4)..])
                                : BinaryPrimitives.ReadUInt32BigEndian(data[(at + 4)..]);
                            duration = scale > 0 && length != ulong.MaxValue && length != uint.MaxValue ? (double)length / scale : null;
                        }
                    }
                    string codec = "aac";
                    int rate = 0, channels = 0;
                    foreach (var (minf, minfEnd) in Boxes(data, mdia, mdiaEnd, "minf"))
                    foreach (var (stbl, stblEnd) in Boxes(data, minf, minfEnd, "stbl"))
                    foreach (var (stsd, stsdEnd) in Boxes(data, stbl, stblEnd, "stsd"))
                    {
                        int entry = stsd + 8; // version/flags, entry_count
                        if (entry + 36 <= stsdEnd)
                        {
                            string fourcc = System.Text.Encoding.ASCII.GetString(data.Slice(entry + 4, 4));
                            codec = fourcc == "mp4a" ? "aac" : fourcc.Trim().ToLowerInvariant();
                            channels = BinaryPrimitives.ReadUInt16BigEndian(data[(entry + 24)..]);
                            rate = BinaryPrimitives.ReadUInt16BigEndian(data[(entry + 32)..]); // 16.16 fixed
                        }
                    }
                    return new AudioInfo(AudioFormat.Mp4Aac, $"{codec} (mp4)", rate, channels, duration);
                }
            }
        }
        return null;
    }

    // At most this many boxes are looked at in one parent, and this many matches kept: a real file
    // has a handful of top-level boxes and a few tracks; a crafted one cannot make the walk long.
    private const int MaxBoxesPerParent = 1024;
    private const int MaxMatches = 16;

    // The child boxes of type `type` in [start, end): yields each body's [start, end). A size
    // past the parent's end is clamped to it (a truncated file), and every step moves strictly
    // forward, so the walk always ends. Sizes are compared, never added, so a 64-bit size cannot
    // overflow the position.
    private static System.Collections.Generic.List<(int Start, int End)> Boxes(ReadOnlySpan<byte> data, int start, int end, string type)
    {
        var found = new System.Collections.Generic.List<(int, int)>();
        end = Math.Min(end, data.Length);
        int pos = Math.Max(0, start);
        for (int seen = 0; seen < MaxBoxesPerParent && found.Count < MaxMatches && end - pos >= 8; seen++)
        {
            int remaining = end - pos;
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(data[pos..]);
            int header = 8;
            if (size == 1)
            {
                if (remaining < 16)
                {
                    break;
                }
                size = BinaryPrimitives.ReadUInt64BigEndian(data[(pos + 8)..]);
                header = 16;
            }
            else if (size == 0)
            {
                size = (ulong)remaining; // runs to the end of its parent
            }
            if (size < (ulong)header)
            {
                break; // a box smaller than its own header: nothing after it can be trusted
            }
            int length = size > (ulong)remaining ? remaining : (int)size; // truncated: read what there is
            if (Is(data, pos + 4, type))
            {
                found.Add((pos + header, pos + length));
            }
            pos += length; // length >= header >= 8: strictly forward
        }
        return found;
    }

    private static readonly byte[] AsfHeaderGuid =
        { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C };
    private static readonly byte[] AsfAudioMediaGuid =
        { 0x40, 0x9E, 0x69, 0xF8, 0x4D, 0x5B, 0xCF, 0x11, 0xA8, 0xFD, 0x00, 0x80, 0x5F, 0x5C, 0x44, 0x2B };
    private static readonly byte[] AsfFilePropertiesGuid =
        { 0xA1, 0xDC, 0xAB, 0x8C, 0x47, 0xA9, 0xCF, 0x11, 0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65 };

    // ASF (wma / wmv): audio when the header object holds an audio stream properties object. Its
    // type-specific data is a WAVEFORMATEX (channels, rate); the file properties object gives the
    // play duration (100 ns units) less the preroll (ms).
    private static AudioInfo? DetectAsf(ReadOnlySpan<byte> data)
    {
        long headerSize = data.Length >= 24 ? (long)BinaryPrimitives.ReadUInt64LittleEndian(data[16..]) : 0;
        var header = data[..(int)Math.Min(data.Length, Math.Max(30, headerSize))];
        int audio = header.IndexOf(AsfAudioMediaGuid);
        if (audio < 24)
        {
            return null;
        }
        int rate = 0, channels = 0;
        int wfx = audio + 54;
        if (wfx + 8 <= header.Length)
        {
            channels = BinaryPrimitives.ReadUInt16LittleEndian(header[(wfx + 2)..]);
            rate = (int)Math.Min(int.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(header[(wfx + 4)..]));
        }
        double? duration = null;
        int props = header.IndexOf(AsfFilePropertiesGuid);
        if (props >= 0 && props + 88 <= header.Length)
        {
            ulong play = BinaryPrimitives.ReadUInt64LittleEndian(header[(props + 64)..]);
            ulong preroll = BinaryPrimitives.ReadUInt64LittleEndian(header[(props + 80)..]);
            double seconds = play / 1e7 - preroll / 1000.0;
            duration = seconds > 0 ? seconds : null;
        }
        return new AudioInfo(AudioFormat.Wma, "wma", rate, channels, duration);
    }

    // The AudioMeta an Audio entry stores for these bytes, when Hba.Core has a codec for the format
    // (WAV PCM and Ogg Vorbis); null for every other format, which stays a Data entry. FrameCount is
    // in sample frames (spec sect. 5: 0 when unknown without a decode).
    // Total, like Detect: a malformed header gives null (the file is stored as Data).
    internal static AudioMeta? MetaFor(ReadOnlySpan<byte> data, AudioInfo info)
    {
        try
        {
            return MetaForCore(data, info);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return null;
        }
    }

    // MetaFor without the guard, internal for the same tests as DetectCore.
    internal static AudioMeta? MetaForCore(ReadOnlySpan<byte> data, AudioInfo info)
    {
        switch (info.Format)
        {
            case AudioFormat.WavPcm when TryReadWav(data, out var wav):
                long frames = wav.DataBytes > 0 && wav.BlockAlign > 0 ? wav.DataBytes / wav.BlockAlign : 0;
                return new AudioMeta
                {
                    SampleRate = (uint)Math.Max(0, wav.SampleRate),
                    Channels = (ushort)wav.Channels,
                    Codec = AudioCodec.WavPcm,
                    FrameCount = (uint)Math.Min(uint.MaxValue, frames),
                };
            case AudioFormat.OggVorbis:
                long granule = LastOggGranule(data) ?? 0;
                return new AudioMeta
                {
                    SampleRate = (uint)Math.Max(0, info.SampleRate),
                    Channels = (ushort)info.Channels,
                    Codec = AudioCodec.OggVorbis,
                    FrameCount = (uint)Math.Min(uint.MaxValue, granule),
                };
            default:
                return null;
        }
    }

    private static bool Is(ReadOnlySpan<byte> data, int pos, string ascii)
    {
        if (pos < 0 || pos + ascii.Length > data.Length)
        {
            return false;
        }
        for (int i = 0; i < ascii.Length; i++)
        {
            if (data[pos + i] != (byte)ascii[i])
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasExtension(string? path, params string[] extensions)
    {
        if (path is null)
        {
            return false;
        }
        foreach (string ext in extensions)
        {
            if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}

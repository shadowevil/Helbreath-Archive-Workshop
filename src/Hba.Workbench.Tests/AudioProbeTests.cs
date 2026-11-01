using System.Buffers.Binary;
using System.Text;
using Concentus;
using Concentus.Oggfile;
using Hba.Core;
using Xunit;

namespace Hba.Workbench.Tests;

// Audio detection by content, header parsing and decoder choice (WB-0060). Every sample is built
// here from bytes; no audio file is in the repository.
public sealed class AudioProbeTests
{
    // --- builders -----------------------------------------------------------------------------------

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] Concat(params byte[][] parts)
    {
        var all = new List<byte>();
        foreach (var p in parts) all.AddRange(p);
        return all.ToArray();
    }

    private static byte[] U16(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, (ushort)v); return b; }
    private static byte[] U32(long v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)v); return b; }
    private static byte[] U64(long v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64LittleEndian(b, (ulong)v); return b; }
    private static byte[] B32(long v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, (uint)v); return b; }

    // A RIFF/WAVE file: fmt (plain, or WAVE_FORMAT_EXTENSIBLE with `subTag`), optional chunks
    // before it, then `dataBytes` of silence.
    private static byte[] Wav(int tag, int channels, int rate, int bits, int dataBytes, int? subTag = null, byte[]? before = null)
    {
        int blockAlign = Math.Max(1, channels * bits / 8);
        var fmt = Concat(U16(subTag is null ? tag : 0xFFFE), U16(channels), U32(rate), U32(rate * blockAlign), U16(blockAlign), U16(bits));
        if (subTag is int sub)
        {
            // cbSize 22, valid bits, channel mask, then the subformat GUID (tag in its first two bytes).
            var guid = new byte[16];
            BinaryPrimitives.WriteUInt16LittleEndian(guid, (ushort)sub);
            fmt = Concat(fmt, U16(22), U16(bits), U32(3), guid);
        }
        var body = Concat(Ascii("WAVE"), before ?? Array.Empty<byte>(), Ascii("fmt "), U32(fmt.Length), fmt,
            Ascii("data"), U32(dataBytes), new byte[dataBytes]);
        return Concat(Ascii("RIFF"), U32(body.Length), body);
    }

    // One Ogg page holding one packet (no CRC: detection does not check it).
    private static byte[] OggPage(byte[] packet, long granule, byte headerType = 0)
    {
        return Concat(Ascii("OggS"), new byte[] { 0, headerType }, U64(granule), U32(1), U32(0), U32(0),
            new byte[] { 1, (byte)packet.Length }, packet);
    }

    private static byte[] VorbisIdent(int channels, int rate) =>
        Concat(new byte[] { 1 }, Ascii("vorbis"), U32(0), new byte[] { (byte)channels }, U32(rate),
            U32(0), U32(128000), U32(0), new byte[] { 0xB8, 1 });

    private static byte[] OpusHead(int channels, int preSkip, int inputRate) =>
        Concat(Ascii("OpusHead"), new byte[] { 1, (byte)channels }, U16(preSkip), U32(inputRate), U16(0), new byte[] { 0 });

    // An MPEG-1 layer III frame header: 128 kbit/s, 44.1 kHz, joint stereo; 417 bytes long.
    private static byte[] Mp3Frame(byte[]? body = null)
    {
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x64;
        body?.CopyTo(frame, 4);
        return frame;
    }

    private static byte[] Box(string type, params byte[][] body)
    {
        var content = Concat(body);
        return Concat(B32(content.Length + 8), Ascii(type), content);
    }

    // An ISO BMFF file: ftyp(brand) then a moov with one track whose handler is `handler`.
    private static byte[] Mp4(string brand, string handler, int rate = 44100, int channels = 2, int timescale = 44100, int duration = 88200)
    {
        var ftyp = Box("ftyp", Ascii(brand), B32(0), Ascii(brand), Ascii("isom"));
        var hdlr = Box("hdlr", new byte[4], new byte[4], Ascii(handler), new byte[12], new byte[] { 0 });
        var mdhd = Box("mdhd", new byte[4], new byte[4], new byte[4], B32(timescale), B32(duration), new byte[4]);
        var entry = Concat(B32(36), Ascii("mp4a"), new byte[6], new byte[] { 0, 1 }, new byte[8],
            new byte[] { 0, (byte)channels }, new byte[] { 0, 16 }, new byte[4], B32(rate << 16));
        var stsd = Box("stsd", new byte[4], B32(1), entry);
        var mdia = Box("mdia", mdhd, hdlr, Box("minf", Box("stbl", stsd)));
        var moov = Box("moov", Box("trak", mdia));
        return Concat(ftyp, Box("mdat", new byte[64]), moov);
    }

    private static readonly byte[] AsfHeader = { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0xA6, 0xD9, 0x00, 0xAA, 0x00, 0x62, 0xCE, 0x6C };
    private static readonly byte[] AsfFileProps = { 0xA1, 0xDC, 0xAB, 0x8C, 0x47, 0xA9, 0xCF, 0x11, 0x8E, 0xE4, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65 };
    private static readonly byte[] AsfStreamProps = { 0x91, 0x07, 0xDC, 0xB7, 0xB7, 0xA9, 0xCF, 0x11, 0x8E, 0xE6, 0x00, 0xC0, 0x0C, 0x20, 0x53, 0x65 };
    private static readonly byte[] AsfAudio = { 0x40, 0x9E, 0x69, 0xF8, 0x4D, 0x5B, 0xCF, 0x11, 0xA8, 0xFD, 0x00, 0x80, 0x5F, 0x5C, 0x44, 0x2B };
    private static readonly byte[] AsfVideo = { 0xC0, 0xEF, 0x19, 0xBC, 0x4D, 0x5B, 0xCF, 0x11, 0xA8, 0xFD, 0x00, 0x80, 0x5F, 0x5C, 0x44, 0x2B };

    // An ASF header object with file properties (3 s play, 1000 ms preroll) and one stream.
    private static byte[] Asf(byte[] streamType, int channels = 2, int rate = 44100)
    {
        var fileProps = Concat(AsfFileProps, U64(104), new byte[16], U64(0), U64(0), U64(0),
            U64(40_000_000), U64(0), U64(1000), U32(2), U32(0), U32(0), U32(0));
        var wfx = Concat(U16(0x161), U16(channels), U32(rate), U32(16000), U16(2), U16(16), U16(0));
        var streamProps = Concat(AsfStreamProps, U64(78 + wfx.Length), streamType, new byte[16], U64(0),
            U32(wfx.Length), U32(0), U16(1), U32(0), wfx);
        var children = Concat(fileProps, streamProps);
        return Concat(AsfHeader, U64(30 + children.Length), U32(2), new byte[] { 1, 2 }, children);
    }

    private static byte[] Flac(int rate, int channels, int bits, long samples)
    {
        var si = new byte[34];
        si[10] = (byte)(rate >> 12);
        si[11] = (byte)(rate >> 4);
        si[12] = (byte)((rate & 0x0F) << 4 | (channels - 1) << 1 | (bits - 1) >> 4);
        si[13] = (byte)(((bits - 1) & 0x0F) << 4 | (int)(samples >> 32) & 0x0F);
        BinaryPrimitives.WriteUInt32BigEndian(si.AsSpan(14), (uint)samples);
        return Concat(Ascii("fLaC"), new byte[] { 0x80, 0, 0, 34 }, si);
    }

    // --- WAV ------------------------------------------------------------------------------------------

    [Fact]
    public void Wav_pcm_reads_the_fmt_chunk_and_the_duration_from_the_data_chunk()
    {
        var info = AudioProbe.Detect(Wav(1, 2, 44100, 16, 44100 * 4), "a.wav");
        Assert.Equal(new AudioInfo(AudioFormat.WavPcm, "wav pcm", 44100, 2, 1.0), info);
    }

    [Fact]
    public void Wav_float_and_adpcm_and_unknown_tags_are_named()
    {
        Assert.Equal(AudioFormat.WavFloat, AudioProbe.Detect(Wav(3, 1, 48000, 32, 400), null)!.Format);
        var adpcm = AudioProbe.Detect(Wav(2, 1, 22050, 4, 400), null)!;
        Assert.Equal((AudioFormat.WavOther, "wav adpcm"), (adpcm.Format, adpcm.Name));
        var odd = AudioProbe.Detect(Wav(0x1234, 1, 8000, 8, 400), null)!;
        Assert.Equal((AudioFormat.WavOther, "wav format 0x1234"), (odd.Format, odd.Name));
    }

    [Fact]
    public void Wav_extensible_takes_the_subformat()
    {
        Assert.Equal(AudioFormat.WavPcm, AudioProbe.Detect(Wav(0, 2, 44100, 24, 600, subTag: 1), null)!.Format);
        Assert.Equal(AudioFormat.WavFloat, AudioProbe.Detect(Wav(0, 2, 44100, 32, 800, subTag: 3), null)!.Format);
    }

    [Fact]
    public void Wav_skips_chunks_before_fmt_including_an_odd_sized_one()
    {
        var list = Concat(Ascii("LIST"), U32(3), new byte[] { 1, 2, 3, 0 }); // padded to even
        var info = AudioProbe.Detect(Wav(1, 1, 8000, 8, 8000, before: list), null);
        Assert.Equal(new AudioInfo(AudioFormat.WavPcm, "wav pcm", 8000, 1, 1.0), info);
    }

    [Fact]
    public void Riff_wave_without_a_fmt_chunk_or_riff_avi_is_not_audio()
    {
        Assert.Null(AudioProbe.Detect(Concat(Ascii("RIFF"), U32(12), Ascii("WAVEdata"), U32(0)), "a.wav"));
        Assert.Null(AudioProbe.Detect(Concat(Ascii("RIFF"), U32(4), Ascii("AVI LIST")), null));
    }

    [Fact]
    public void Wav_pcm_meta_counts_sample_frames()
    {
        byte[] wav = Wav(1, 2, 22050, 16, 22050 * 4 * 3);
        var meta = AudioProbe.MetaFor(wav, AudioProbe.Detect(wav, null)!)!;
        Assert.Equal((22050u, (ushort)2, AudioCodec.WavPcm, 66150u), (meta.SampleRate, meta.Channels, meta.Codec, meta.FrameCount));
    }

    // --- Ogg ------------------------------------------------------------------------------------------

    [Fact]
    public void Ogg_vorbis_reads_the_identification_header_and_the_last_granule()
    {
        byte[] ogg = Concat(OggPage(VorbisIdent(2, 44100), 0, 2), OggPage(new byte[10], 88200, 4));
        var info = AudioProbe.Detect(ogg, "x.ogg");
        Assert.Equal(new AudioInfo(AudioFormat.OggVorbis, "ogg vorbis", 44100, 2, 2.0), info);
        var meta = AudioProbe.MetaFor(ogg, info!)!;
        Assert.Equal((44100u, (ushort)2, AudioCodec.OggVorbis, 88200u), (meta.SampleRate, meta.Channels, meta.Codec, meta.FrameCount));
    }

    [Fact]
    public void Ogg_opus_reads_opushead_at_48k_less_the_preskip()
    {
        byte[] ogg = Concat(OggPage(OpusHead(1, 312, 44100), 0, 2), OggPage(new byte[10], 48000 + 312, 4));
        var info = AudioProbe.Detect(ogg, null);
        Assert.Equal(new AudioInfo(AudioFormat.OggOpus, "ogg opus", 48000, 1, 1.0), info);
        Assert.Null(AudioProbe.MetaFor(ogg, info!)); // no Hba.Core codec: stays Data
    }

    [Fact]
    public void Ogg_with_another_codec_is_not_audio()
    {
        Assert.Null(AudioProbe.Detect(OggPage(Concat(new byte[] { 0x80 }, Ascii("theora"), new byte[20]), 0, 2), "v.ogg"));
    }

    // --- MPEG audio / ADTS -----------------------------------------------------------------------------

    [Fact]
    public void Id3_then_a_frame_is_mp3()
    {
        byte[] data = Concat(Ascii("ID3"), new byte[] { 4, 0, 0, 0, 0, 0, 2 }, new byte[2], Mp3Frame(), Mp3Frame());
        var info = AudioProbe.Detect(data, null)!;
        Assert.Equal((AudioFormat.Mp3, "mp3", 44100, 2), (info.Format, info.Name, info.SampleRate, info.Channels));
        Assert.NotNull(info.DurationSec); // constant bitrate estimate: two frames agree
    }

    [Fact]
    public void A_bare_frame_sync_needs_a_second_frame_or_the_extension()
    {
        byte[] one = Mp3Frame();
        Assert.Null(AudioProbe.Detect(one, null));
        Assert.Null(AudioProbe.Detect(one, "x.bin"));
        Assert.Equal(AudioFormat.Mp3, AudioProbe.Detect(one, "x.MP3")!.Format);
        Assert.Equal(AudioFormat.Mp3, AudioProbe.Detect(Concat(Mp3Frame(), Mp3Frame()), null)!.Format);
    }

    [Fact]
    public void A_xing_header_gives_the_exact_duration()
    {
        // MPEG-1 stereo: side info is 32 bytes, so "Xing" sits at 4 + 32 = 36 from the frame start.
        var body = Concat(new byte[32], Ascii("Xing"), B32(1), B32(100));
        var info = AudioProbe.Detect(Concat(Mp3Frame(body), Mp3Frame()), null)!;
        Assert.Equal(100 * 1152 / 44100.0, info.DurationSec!.Value, 6);
    }

    [Fact]
    public void Adts_is_aac()
    {
        // profile LC, 44.1 kHz (index 4), 2 channels, frame length 64.
        int len = 64;
        var frame = new byte[len];
        frame[0] = 0xFF; frame[1] = 0xF1; frame[2] = 0x50;
        frame[3] = (byte)(0x80 | (len >> 11) & 3); frame[4] = (byte)(len >> 3); frame[5] = (byte)((len & 7) << 5 | 0x1F); frame[6] = 0xFC;
        var info = AudioProbe.Detect(Concat(frame, frame), null)!;
        Assert.Equal((AudioFormat.Mp4Aac, "aac (adts)", 44100, 2), (info.Format, info.Name, info.SampleRate, info.Channels));
    }

    // --- FLAC / MP4 / ASF --------------------------------------------------------------------------------

    [Fact]
    public void Flac_reads_streaminfo()
    {
        Assert.Equal(new AudioInfo(AudioFormat.Flac, "flac", 44100, 2, 2.0), AudioProbe.Detect(Flac(44100, 2, 16, 88200), null));
        // An ID3 tag in front of fLaC is skipped.
        var tagged = Concat(Ascii("ID3"), new byte[] { 3, 0, 0, 0, 0, 0, 0 }, Flac(48000, 1, 24, 48000));
        Assert.Equal(new AudioInfo(AudioFormat.Flac, "flac", 48000, 1, 1.0), AudioProbe.Detect(tagged, null));
    }

    [Fact]
    public void Mp4_with_a_sound_track_reads_the_track()
    {
        var info = AudioProbe.Detect(Mp4("isom", "soun"), "clip.mp4");
        Assert.Equal(new AudioInfo(AudioFormat.Mp4Aac, "aac (mp4)", 44100, 2, 2.0), info);
    }

    [Fact]
    public void Mp4_without_a_sound_track_is_audio_only_by_brand_or_extension()
    {
        Assert.Null(AudioProbe.Detect(Mp4("isom", "vide"), "clip.mp4"));
        Assert.Equal(AudioFormat.Mp4Aac, AudioProbe.Detect(Mp4("M4A ", "vide"), null)!.Format);
        Assert.Equal(AudioFormat.Mp4Aac, AudioProbe.Detect(Mp4("isom", "vide"), "song.m4a")!.Format);
    }

    [Fact]
    public void Asf_with_an_audio_stream_is_wma()
    {
        var info = AudioProbe.Detect(Asf(AsfAudio, 2, 44100), null);
        Assert.Equal(new AudioInfo(AudioFormat.Wma, "wma", 44100, 2, 3.0), info);
        Assert.Null(AudioProbe.Detect(Asf(AsfVideo), "v.wmv"));
    }

    // --- not audio ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("{\"frames\": []}")]
    [InlineData("ID")]
    [InlineData("hello world, plain text")]
    public void Text_and_short_input_are_not_audio(string text)
    {
        Assert.Null(AudioProbe.Detect(Encoding.UTF8.GetBytes(text), "x.json"));
    }

    [Fact]
    public void Png_and_random_binary_are_not_audio()
    {
        byte[] png = Concat(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, Box("IHDR", new byte[13]));
        Assert.Null(AudioProbe.Detect(png, "a.png"));
        Assert.Null(AudioProbe.Detect(Concat(new byte[] { 0xFF, 0xFB, 0x90, 0x64 }, new byte[1000]), "a.bin")); // one frame, no second
        Assert.Null(AudioProbe.Detect(Array.Empty<byte>(), null));
    }

    [Fact]
    public void Mp3_and_other_formats_get_no_hba_core_meta()
    {
        byte[] mp3 = Concat(Mp3Frame(), Mp3Frame());
        Assert.Null(AudioProbe.MetaFor(mp3, AudioProbe.Detect(mp3, null)!));
        byte[] flt = Wav(3, 1, 8000, 32, 32);
        Assert.Null(AudioProbe.MetaFor(flt, AudioProbe.Detect(flt, null)!));
    }

    // --- decoders ----------------------------------------------------------------------------------------

    [Fact]
    public void Wav_pcm_decodes_to_16_bit_pcm_and_seeks()
    {
        byte[] wav = Wav(1, 2, 8000, 16, 8000 * 4 * 2);
        using var d = AudioDecoders.Open(wav, AudioProbe.Detect(wav, null)!);
        Assert.Equal(2.0, d.Reader.TotalTime.TotalSeconds, 3);
        Assert.Equal(16, d.Output.WaveFormat.BitsPerSample);
        d.Reader.CurrentTime = TimeSpan.FromSeconds(1);
        Assert.Equal(1.0, d.Reader.CurrentTime.TotalSeconds, 3);
    }

    [Fact]
    public void Wav_float_is_converted_to_16_bit_for_the_output()
    {
        byte[] wav = Wav(3, 1, 8000, 32, 8000 * 4);
        using var d = AudioDecoders.Open(wav, AudioProbe.Detect(wav, null)!);
        Assert.Equal(NAudio.Wave.WaveFormatEncoding.IeeeFloat, d.Reader.WaveFormat.Encoding);
        Assert.Equal((NAudio.Wave.WaveFormatEncoding.Pcm, 16), (d.Output.WaveFormat.Encoding, d.Output.WaveFormat.BitsPerSample));
    }

    [Fact]
    public void Ogg_opus_decodes_with_concentus()
    {
        var ms = new MemoryStream();
        var encoder = OpusCodecFactory.CreateEncoder(48000, 1, Concentus.Enums.OpusApplication.OPUS_APPLICATION_AUDIO);
        var writer = new OpusOggWriteStream(encoder, ms, null, 48000);
        var pcm = new short[48000];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(Math.Sin(2 * Math.PI * 440 * i / 48000) * 8000);
        writer.WriteSamples(pcm, 0, pcm.Length);
        writer.Finish();
        byte[] ogg = ms.ToArray();

        var info = AudioProbe.Detect(ogg, null)!;
        Assert.Equal((AudioFormat.OggOpus, 48000, 1), (info.Format, info.SampleRate, info.Channels));
        using var d = AudioDecoders.Open(ogg, info);
        var buffer = new byte[16384];
        long total = 0;
        int n;
        while ((n = d.Output.Read(buffer, 0, buffer.Length)) > 0) total += n;
        Assert.InRange(total / 2 / 48000.0, 0.95, 1.1); // measured 1.02 s for 1.00 s in (encoder padding)
    }

    [Fact]
    public void An_undecodable_format_is_refused_with_a_reason_not_a_crash()
    {
        // A WAV tag no ACM codec knows.
        byte[] odd = Wav(0x1234, 1, 8000, 8, 400);
        var ex = Assert.Throws<AudioDecodeException>(() => AudioDecoders.Open(odd, AudioProbe.Detect(odd, null)!));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        // Multistream Opus (more than two channels).
        byte[] surround = Concat(OggPage(OpusHead(6, 312, 48000), 0, 2), OggPage(new byte[10], 48312, 4));
        Assert.Throws<AudioDecodeException>(() => AudioDecoders.Open(surround, AudioProbe.Detect(surround, null)!));
        // A header-only WAV.
        byte[] empty = Wav(1, 1, 8000, 16, 0);
        Assert.Throws<AudioDecodeException>(() => AudioDecoders.Open(empty, AudioProbe.Detect(empty, null)!));
    }

    [Fact]
    public void An_unknown_wav_tag_names_its_format_in_the_refusal()
    {
        byte[] odd = Wav(0x1234, 1, 8000, 8, 400);
        Assert.Equal("wav format 0x1234", AudioProbe.Detect(odd, null)!.Name);
    }

    // --- robustness (review of WB-0060): Detect is total and fast on any input -------------------------

    // Review repro 1: a 64-bit box size that overflowed the walk and looped forever.
    private static readonly byte[] HugeBoxRepro = Concat(
        B32(16), Ascii("ftyp"), Ascii("M4A "), B32(0),
        B32(8), Ascii("free"),
        B32(1), Ascii("skip"), new byte[] { 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xF8 });

    // Review repro 2: a sound track whose mdhd is an empty 8-byte box at the very end of the file.
    private static byte[] EmptyMdhdRepro()
    {
        var hdlr = Box("hdlr", new byte[4], new byte[4], Ascii("soun"), new byte[12], new byte[] { 0 });
        var mdia = Box("mdia", hdlr, Box("mdhd"));
        return Concat(Box("ftyp", Ascii("isom"), B32(0), Ascii("isom")), Box("moov", Box("trak", mdia)));
    }

    [Fact]
    public void A_64_bit_box_size_past_the_end_does_not_hang()
    {
        Assert.Equal(40, HugeBoxRepro.Length);
        var info = RunBounded(() => AudioProbe.DetectCore(HugeBoxRepro, null));
        Assert.Equal(AudioFormat.Mp4Aac, info!.Format); // the M4A brand still says audio
    }

    [Fact]
    public void An_empty_mdhd_at_the_end_of_the_file_does_not_throw()
    {
        var info = RunBounded(() => AudioProbe.DetectCore(EmptyMdhdRepro(), "x.mp4"));
        Assert.Equal(AudioFormat.Mp4Aac, info!.Format);
        Assert.Null(info.DurationSec);
    }

    [Fact]
    public void Ogg_duration_comes_from_the_last_page_of_the_first_stream_with_a_granule()
    {
        // Last page of another stream (serial 2), then a page of ours with no granule (-1).
        byte[] other = OggPage(new byte[10], 999_999, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(other.AsSpan(14), 2);
        byte[] ogg = Concat(OggPage(VorbisIdent(1, 8000), 0, 2), OggPage(new byte[10], 16000, 0),
            OggPage(new byte[10], -1, 0), other);
        Assert.Equal(2.0, AudioProbe.Detect(ogg, null)!.DurationSec);
    }

    // Every sample, then truncated at every length, extended with random bytes, and with random
    // bytes overwritten; plus random input behind each magic. The unguarded DetectCore (and
    // MetaForCore) must neither throw nor take more than 2 s on any of them.
    [Fact]
    public void Detect_is_total_and_fast_on_truncated_extended_and_mutated_samples()
    {
        var samples = new List<byte[]>
        {
            Wav(1, 2, 44100, 16, 400), Wav(0, 2, 44100, 24, 600, subTag: 1), Wav(2, 1, 22050, 4, 256),
            Concat(OggPage(VorbisIdent(2, 44100), 0, 2), OggPage(new byte[10], 88200, 4)),
            Concat(OggPage(OpusHead(2, 312, 48000), 0, 2), OggPage(new byte[10], 48312, 4)),
            Concat(Ascii("ID3"), new byte[] { 4, 0, 0, 0, 0, 0, 2 }, new byte[2], Mp3Frame(Concat(new byte[32], Ascii("Xing"), B32(1), B32(100))), Mp3Frame()),
            Concat(Mp3Frame(), Mp3Frame()),
            Flac(44100, 2, 16, 88200),
            Concat(Ascii("ID3"), new byte[] { 3, 0, 0, 0, 0, 0, 0 }, Flac(48000, 1, 24, 48000)),
            Mp4("isom", "soun"), Mp4("M4A ", "vide"),
            Asf(AsfAudio), Asf(AsfVideo),
            HugeBoxRepro, EmptyMdhdRepro(),
        };
        var magics = new[]
        {
            Concat(Ascii("RIFF"), U32(100), Ascii("WAVE")), Ascii("OggS"), Ascii("fLaC"), Ascii("ID3"),
            Concat(B32(16), Ascii("ftyp")), AsfHeader, new byte[] { 0xFF, 0xFB }, new byte[] { 0xFF, 0xF1 },
        };

        var rng = new Random(60);
        var inputs = new List<(byte[] Data, string? Hint)>();
        string?[] hints = { null, "a.mp3", "a.m4a", "a.aac", "a.bin" };
        foreach (var sample in samples)
        {
            for (int len = 0; len <= sample.Length; len++)
            {
                inputs.Add((sample[..len], hints[len % hints.Length]));
            }
            for (int i = 0; i < 64; i++)
            {
                var tail = new byte[rng.Next(1, 256)];
                rng.NextBytes(tail);
                inputs.Add((Concat(sample, tail), hints[i % hints.Length]));
            }
            for (int i = 0; i < 300; i++)
            {
                var mutated = (byte[])sample.Clone();
                int flips = rng.Next(1, 9);
                for (int f = 0; f < flips; f++)
                {
                    // Bias toward 0x00 / 0xFF / 0x01: the values that make sizes and sentinels interesting.
                    int pick = rng.Next(4);
                    mutated[rng.Next(mutated.Length)] = pick switch { 0 => 0x00, 1 => 0xFF, 2 => 0x01, _ => (byte)rng.Next(256) };
                }
                inputs.Add((mutated, hints[i % hints.Length]));
            }
        }
        foreach (var magic in magics)
        {
            for (int i = 0; i < 300; i++)
            {
                var rest = new byte[rng.Next(0, 600)];
                rng.NextBytes(rest);
                inputs.Add((Concat(magic, rest), hints[i % hints.Length]));
            }
        }
        for (int i = 0; i < 500; i++)
        {
            var random = new byte[rng.Next(0, 600)];
            rng.NextBytes(random);
            inputs.Add((random, hints[i % hints.Length]));
        }

        RunBounded(() =>
        {
            // The unguarded cores: Detect's own catch would hide a missing bound check.
            AudioProbe.DetectCore(samples[0], null); // warm up the JIT before timing
            double worst = 0;
            foreach (var (data, hint) in inputs)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var info = AudioProbe.DetectCore(data, hint);
                if (info is not null)
                {
                    AudioProbe.MetaForCore(data, info);
                }
                worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds);
            }
            // A generous ceiling that a loaded machine will not trip; a real regression (an endless
            // or quadratic walk) is far past it, and RunBounded catches an outright hang.
            Assert.True(worst < 2000, $"slowest Detect took {worst:0.0} ms over {inputs.Count} inputs");
            return worst;
        });
    }

    // Runs `work` on the thread pool and fails (instead of hanging the run) if it takes over 30 s.
    private static T RunBounded<T>(Func<T> work)
    {
        var task = Task.Run(work);
        Assert.True(task.Wait(TimeSpan.FromSeconds(30)), "did not finish within 30 s (an endless walk)");
        return task.Result;
    }
}

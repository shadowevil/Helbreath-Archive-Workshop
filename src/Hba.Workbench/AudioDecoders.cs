using System;
using System.IO;
using System.Runtime.InteropServices;
using Concentus;
using Concentus.Oggfile;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Hba.Workbench;

// Why a format cannot be decoded; the message is the reason alone ("Media Foundation has no
// decoder for it"), the player prefixes "cannot play <format>: ".
public sealed class AudioDecodeException : Exception
{
    public AudioDecodeException(string reason, Exception? inner = null) : base(reason, inner) { }
}

// Picks the decoder for an AudioProbe format (WB-0060). Window-free and device-free, so it runs off
// the UI thread and in tests. Packages / OS pieces per format:
//   wav pcm, wav float     NAudio WaveFileReader (managed)
//   wav adpcm / a-law ...  NAudio WaveFormatConversionStream over the Windows ACM codecs
//   mp3                    NAudio Mp3FileReader (its frame decoder is the Windows ACM mp3 codec)
//   ogg vorbis             NAudio.Vorbis (NVorbis, managed)
//   ogg opus               Concentus + Concentus.Oggfile (managed)
//   aac/mp4, wma, flac     NAudio.Wasapi StreamMediaFoundationReader (Windows Media Foundation)
internal static class AudioDecoders
{
    // A seekable decoder (Reader: position and duration) and what to hand the output device
    // (Output: 16-bit PCM, which WaveOutEvent always accepts). Dispose disposes both.
    internal sealed class Decoded : IDisposable
    {
        public Decoded(WaveStream reader, IWaveProvider output, IDisposable? extra = null)
        {
            Reader = reader;
            Output = output;
            _extra = extra;
        }

        private readonly IDisposable? _extra;
        public WaveStream Reader { get; }
        public IWaveProvider Output { get; }

        public void Dispose()
        {
            Reader.Dispose();
            _extra?.Dispose();
        }
    }

    // Throws AudioDecodeException (with the reason) when the format has no decoder here or the
    // decoder refuses the bytes. Does not read past the headers, beyond what a reader needs to open.
    public static Decoded Open(byte[] data, AudioInfo info)
    {
        var stream = new MemoryStream(data, writable: false);
        WaveStream? reader = null;
        IDisposable? extra = null;
        try
        {
            switch (info.Format)
            {
                case AudioFormat.WavPcm:
                case AudioFormat.WavFloat:
                    reader = new WaveFileReader(stream);
                    break;
                case AudioFormat.WavOther:
                    var wav = new WaveFileReader(stream);
                    extra = wav;
                    try
                    {
                        reader = WaveFormatConversionStream.CreatePcmStream(wav);
                    }
                    catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException or ArgumentException)
                    {
                        throw new AudioDecodeException($"no Windows ACM codec converts {wav.WaveFormat.Encoding} to PCM ({ex.Message})", ex);
                    }
                    break;
                case AudioFormat.Mp3:
                    reader = new Mp3FileReader(stream);
                    break;
                case AudioFormat.OggVorbis:
                    reader = new VorbisWaveReader(stream);
                    break;
                case AudioFormat.OggOpus:
                    reader = new OpusWaveStream(stream, info.Channels);
                    break;
                case AudioFormat.Mp4Aac:
                case AudioFormat.Wma:
                case AudioFormat.Flac:
                    reader = OpenMediaFoundation(stream);
                    break;
                default:
                    throw new AudioDecodeException("the format is not recognised");
            }
            if (reader.TotalTime <= TimeSpan.Zero && info.Format != AudioFormat.Mp4Aac)
            {
                // A reader that opens but finds nothing to play (a header-only file) plays silence
                // forever on some devices; refuse it with a reason instead.
                throw new AudioDecodeException("it holds no audio samples");
            }
            // The output device reads on its own thread while the UI seeks: every decoder is
            // wrapped so a seek and a read never run at once (none of them is thread-safe).
            var locked = new LockedWaveStream(reader);
            reader = locked;
            IWaveProvider output = locked.WaveFormat is { Encoding: WaveFormatEncoding.Pcm, BitsPerSample: 16 }
                ? locked
                : new SampleToWaveProvider16(locked.ToSampleProvider());
            return new Decoded(locked, output, extra);
        }
        catch (Exception ex)
        {
            reader?.Dispose();
            extra?.Dispose();
            stream.Dispose();
            throw ex as AudioDecodeException ?? new AudioDecodeException(Reason(ex), ex);
        }
    }

    private static WaveStream OpenMediaFoundation(Stream stream)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 1))
        {
            throw new AudioDecodeException("it needs Windows Media Foundation, which this system does not have");
        }
        return new StreamMediaFoundationReader(stream);
    }

    // A decoder's exception, as a reason a user can act on.
    private static string Reason(Exception ex) => ex switch
    {
        COMException { HResult: unchecked((int)0xC00D36C4) } =>
            "Windows Media Foundation has no decoder for it (MF_E_UNSUPPORTED_BYTESTREAM_TYPE)",
        COMException { HResult: unchecked((int)0xC00D5212) } =>
            "Windows Media Foundation has no codec installed for it (MF_E_TOPO_CODEC_NOT_FOUND)",
        COMException { HResult: unchecked((int)0xC00D36B4) } =>
            "Windows Media Foundation does not support its encoding (MF_E_INVALIDMEDIATYPE)",
        COMException com => $"Windows Media Foundation refused it (0x{com.HResult:X8}: {com.Message})",
        NAudio.MmException mm => $"the Windows ACM codec refused it ({mm.Message})",
        DllNotFoundException => "a decoder library is missing on this system",
        _ => ex.Message,
    };
}

// A decoder whose reads, seeks and position reads are serialized by one lock: the output device
// reads on its thread, the UI seeks and polls the position on its own.
internal sealed class LockedWaveStream : WaveStream
{
    private readonly WaveStream _inner;
    private readonly object _gate = new();

    public LockedWaveStream(WaveStream inner) => _inner = inner;

    public override WaveFormat WaveFormat => _inner.WaveFormat;

    public override long Length
    {
        get { lock (_gate) return _inner.Length; }
    }

    public override long Position
    {
        get { lock (_gate) return _inner.Position; }
        set { lock (_gate) _inner.Position = value; }
    }

    // WaveStream's CurrentTime / TotalTime go through Position and Length; a decoder that
    // overrides them (VorbisWaveReader, Mp3FileReader) is asked directly, under the lock.
    public override TimeSpan CurrentTime
    {
        get { lock (_gate) return _inner.CurrentTime; }
        set { lock (_gate) _inner.CurrentTime = value; }
    }

    public override TimeSpan TotalTime
    {
        get { lock (_gate) return _inner.TotalTime; }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate) return _inner.Read(buffer, offset, count);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_gate) _inner.Dispose();
        }
        base.Dispose(disposing);
    }
}

// An Ogg Opus stream as a seekable 16-bit PCM WaveStream at 48 kHz (Concentus, managed). Opus
// mono and stereo only: more channels need the multistream decoder (channel mapping family 1).
internal sealed class OpusWaveStream : WaveStream
{
    private readonly Stream _source;
    private readonly OpusOggReadStream _ogg;
    private readonly WaveFormat _format;
    private readonly long _length;
    private short[]? _pending;   // decoded samples not yet handed out
    private int _pendingOffset;  // in samples
    private long _position;      // in bytes
    private readonly object _gate = new(); // Read (device thread) vs Position (UI thread)

    public OpusWaveStream(Stream source, int channels)
    {
        if (channels is < 1 or > 2)
        {
            throw new AudioDecodeException($"{channels}-channel opus (multistream) is not supported");
        }
        _source = source;
        _ogg = new OpusOggReadStream(OpusCodecFactory.CreateDecoder(48000, channels), source);
        if (_ogg.LastError is { Length: > 0 } error && !_ogg.HasNextPacket)
        {
            throw new AudioDecodeException($"the Opus stream is unreadable ({error})");
        }
        _format = new WaveFormat(48000, 16, channels);
        _length = (long)(_ogg.TotalTime.TotalSeconds * 48000) * _format.BlockAlign;
    }

    public override WaveFormat WaveFormat => _format;
    public override long Length => _length;

    public override long Position
    {
        get { lock (_gate) return _position; }
        set
        {
            lock (_gate)
            {
                long clamped = Math.Clamp(value, 0, _length);
                clamped -= clamped % _format.BlockAlign;
                _ogg.SeekTo(TimeSpan.FromSeconds((double)clamped / _format.AverageBytesPerSecond));
                _pending = null;
                _pendingOffset = 0;
                _position = clamped;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            return ReadLocked(buffer, offset, count);
        }
    }

    private int ReadLocked(byte[] buffer, int offset, int count)
    {
        count -= count % 2;
        int written = 0;
        while (written < count)
        {
            if (_pending is null || _pendingOffset >= _pending.Length)
            {
                if (!_ogg.HasNextPacket)
                {
                    break;
                }
                _pending = _ogg.DecodeNextPacket(); // null for a header or a packet it could not decode
                _pendingOffset = 0;
                continue;
            }
            int samples = Math.Min(_pending.Length - _pendingOffset, (count - written) / 2);
            Buffer.BlockCopy(_pending, _pendingOffset * 2, buffer, offset + written, samples * 2);
            _pendingOffset += samples;
            written += samples * 2;
        }
        _position += written;
        return written;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _source.Dispose();
        }
        base.Dispose(disposing);
    }
}

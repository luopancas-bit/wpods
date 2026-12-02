using System.Buffers.Binary;
using System.Runtime.InteropServices;
using WPods.Audio;

namespace WPods.Service;

/// <summary>High-quality SBC Joint Stereo (bitpool 53) fallback packetizer for 44.1/48 kHz stereo.</summary>
internal sealed class StereoSbcPacketizer : IStereoPacketizer
{
    private const int SamplesPerFrame = 128;
    internal const byte BlocksSubbandsAllocation = 0x15; // 16 blocks, 8 subbands, loudness.
    internal const byte Bitpool = 53;
    // Two 119-byte frames + 13-byte header = 251 bytes, fitting one 310-byte CSR8510 ACL buffer.
    private const int FramesPerPacket = 2;
    private const int HeaderBytes = 13; // 12-byte RTP header followed by the SBC payload header.
    private const int FrameBytes = 119;
    internal const int MediaPacketBytes = HeaderBytes + FrameBytes * FramesPerPacket;

    private readonly Action<ReadOnlyMemory<byte>> _onPacket;
    private readonly FfmpegEncoder _encoder;
    private readonly byte[] _packet = new byte[MediaPacketBytes];
    private readonly byte _expectedHeader1;
    private int _frames;
    private ushort _sequence;
    private uint _timestamp;

    public int Bitrate { get; }

    public StereoSbcPacketizer(int sampleRate, Action<ReadOnlyMemory<byte>> onPacket)
    {
        _onPacket = onPacket;
        bool is44k = sampleRate == 44100;
        Bitrate = is44k ? 328000 : 357000;
        _expectedHeader1 = is44k ? (byte)0xBD : (byte)0xFD; // 44.1/48 kHz, 16 blocks, Joint Stereo, loudness, 8 subbands.
        _encoder = new("sbc", [new("b", Bitrate.ToString())], sampleRate, SamplesPerFrame, channels: 2);
    }

    internal static byte FrequencyAndMode(int sampleRate) => sampleRate == 44100 ? (byte)0x21 : (byte)0x11; // 44.1/48 kHz, Joint Stereo.

    public void Push(ReadOnlySpan<byte> pcm)
    {
        if (pcm.Length % 4 != 0 || !_encoder.PushPcm(MemoryMarshal.Cast<byte, short>(pcm)))
        {
            throw new InvalidOperationException("The stereo encoder could not queue the PCM frames.");
        }

        while (true)
        {
            Span<byte> frame = _packet.AsSpan(HeaderBytes + _frames * FrameBytes, FrameBytes);
            int size = _encoder.Next(frame);
            if (size == 0)
            {
                return;
            }
            if (size != FrameBytes || frame[0] != 0x9C || frame[1] != _expectedHeader1 || frame[2] != Bitpool)
            {
                throw new InvalidOperationException($"FFmpeg produced an unexpected SBC frame format (size={size}, h1=0x{frame[1]:X2}, bp={frame[2]}).");
            }
            if (++_frames == FramesPerPacket)
            {
                WritePacket();
            }
        }
    }

    public void Dispose() => _encoder.Dispose();

    private void WritePacket()
    {
        _packet[0] = 0x80;
        _packet[1] = 96; // Dynamic RTP payload type.
        BinaryPrimitives.WriteUInt16BigEndian(_packet.AsSpan(2), _sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(_packet.AsSpan(4), _timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(_packet.AsSpan(8), 1); // Single stream.
        _packet[12] = FramesPerPacket;
        _timestamp += FramesPerPacket * SamplesPerFrame;
        _frames = 0;
        _onPacket(_packet);
    }
}

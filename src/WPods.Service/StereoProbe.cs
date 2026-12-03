using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace WPods.Service;

/// <summary>UAC1 48 kHz 16-bit stereo render endpoint over USB/IP with Feature Unit volume/mute.</summary>
internal sealed class StereoProbe(
    Action<ReadOnlySpan<byte>>? onPcm = null,
    Action<string>? log = null,
    Action<bool>? onPlayingChanged = null,
    string? deviceName = null,
    ulong address = 0,
    Action<bool, short>? onVolumeChanged = null,
    Func<bool>? isHardwareVolumeActive = null)
{
    private const int FrameBytes = 4;
    private const int PacketBytes = 192; // 48 stereo frames per millisecond, signed 16-bit PCM.
    private const int PacketLimit = 1024;
    private const int TransferLimit = PacketBytes * PacketLimit;
    internal const short MinVolume = -64 * 256; // -64.0 dB
    internal const short MaxVolume = 0;         //   0.0 dB
    internal const short ResVolume = 128;       //   0.5 dB

    internal static readonly byte[] Device =
    [
        18, 1, 0x10, 1, 0, 0, 0, 64, 0x09, 0x12, 1, 0, 0, 2, 1, 2, 3, 1,
    ];

    internal static readonly byte[] Config =
    [
        9, 2, 0x6E, 0, 2, 1, 0, 0x80, 50,                    // Configuration (110 bytes).
        9, 4, 0, 0, 0, 1, 1, 0, 0,                           // AudioControl interface.
        9, 0x24, 1, 0, 1, 40, 0, 1, 1,                      // UAC1 header (wTotalLength = 9+12+10+9 = 40) and AS interface 1.
        12, 0x24, 2, 1, 1, 1, 0, 2, 3, 0, 0, 0,             // Input terminal 1: USB streaming, stereo L+R.
        10, 0x24, 6, 2, 1, 1, 0x01, 0x02, 0x02, 0,          // Feature unit 2: source IT 1, master mute + L/R volume.
        9, 0x24, 3, 3, 1, 3, 0, 2, 4,                       // Output terminal 3: Speaker, fed by FU 2.
        9, 4, 1, 0, 0, 1, 2, 0, 0,                           // Zero-bandwidth alternate setting.
        9, 4, 1, 1, 1, 1, 2, 0, 0,                           // Playback alternate setting.
        7, 0x24, 1, 1, 1, 1, 0,                              // PCM, fed through USB streaming terminal 1.
        11, 0x24, 2, 1, 2, 2, 16, 1, 0x80, 0xBB, 0,         // Stereo, 16-bit, 48 kHz only.
        9, 5, 1, 0x0D, PacketBytes, 0, 1, 0, 0,             // Synchronous isochronous OUT, 1 ms.
        7, 0x25, 1, 0, 0, 0, 0,                             // Fixed rate, no endpoint controls.
    ];

    private readonly byte[][] _strings =
    [
        UsbIp.EnglishLanguages,
        UsbIp.StringDescriptor("WPods"),
        UsbIp.StringDescriptor(string.IsNullOrWhiteSpace(deviceName) ? "WPods Stereo" : $"WPods Stereo, {deviceName.Trim()}"),
        UsbIp.StringDescriptor(address == 0 ? "WPODS-STEREO-PROBE" : $"WPODSSTEREO{address:X12}"),
        UsbIp.StringDescriptor("Speakers"),
    ];

    private byte _configuration;
    private byte _alternate;
    private volatile bool _playing;
    private volatile bool _muted;
    private short _volume = -16 * 256; // Default -16 dB until Windows sets its saved volume.
    private volatile float _gain = MathF.Pow(10f, -16f / 20f);
    internal bool Playing => _playing;
    internal int SampleRate => 48000;
    internal bool Muted => _muted;
    internal short Volume => _volume;
    internal byte AvrcpVolume => VolumeToAvrcp(_muted, _volume);

    internal static byte VolumeToAvrcp(bool muted, short volume1_256Db)
    {
        if (muted || volume1_256Db <= MinVolume)
        {
            return 0;
        }
        int clamped = Math.Clamp((int)volume1_256Db, MinVolume, MaxVolume);
        int avrcp = (int)Math.Round((clamped - MinVolume) * 127.0 / (MaxVolume - MinVolume));
        return (byte)Math.Clamp(avrcp, 1, 127);
    }

    private void SetPlaying(bool playing)
    {
        if (_playing == playing)
        {
            return;
        }
        _playing = playing;
        onPlayingChanged?.Invoke(playing);
    }

    internal void Serve(Stream stream, CancellationToken stop)
    {
        var header = new byte[48];
        long due = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                stream.ReadExactly(header);
                uint command = UsbIp.U32(header, 0);
                uint seq = UsbIp.U32(header, 4);
                if (command == UsbIp.CmdUnlink)
                {
                    stream.Write(UsbIp.RetUnlinkFrame(seq, 0)); // Any earlier submit already completed.
                    continue;
                }

                uint direction = UsbIp.U32(header, 12);
                uint endpoint = UsbIp.U32(header, 16);
                uint length = UsbIp.U32(header, 24);
                uint count = UsbIp.U32(header, 32);
                bool isIso = count != UsbIp.NoIso && count != 0;
                if (command != UsbIp.CmdSubmit || direction > 1 || length > TransferLimit || (isIso && count > PacketLimit))
                {
                    throw new IOException("Invalid USB/IP stereo request.");
                }

                byte[] data = direction == 0 ? new byte[length] : [];
                stream.ReadExactly(data);
                if (endpoint == 0 && !isIso)
                {
                    (byte[] reply, int status) = Control(header.AsSpan(40, 8), data);
                    if (_configuration != 1 || _alternate != 1)
                    {
                        due = 0;
                    }
                    uint actual = direction == 1 ? Math.Min((uint)reply.Length, length) : status == 0 ? length : 0;
                    stream.Write(UsbIp.Ret(seq, status, actual, direction == 1 ? reply.AsSpan(0, (int)actual) : []));
                    continue;
                }
                if (!isIso)
                {
                    stream.Write(UsbIp.Ret(seq, UsbIp.EPIPE, 0, []));
                    continue;
                }

                var descriptors = new byte[16 * count];
                stream.ReadExactly(descriptors);
                uint frame = UsbIp.U32(header, 28);
                if (endpoint != 1 || direction != 0 || _configuration != 1 || _alternate != 1)
                {
                    stream.Write(UsbIp.RetIso(seq, UsbIp.EPIPE, frame, descriptors, (int)count, direction == 1, null));
                    continue;
                }

                long now = Stopwatch.GetTimestamp();
                if (due == 0 || now - due >= Stopwatch.Frequency / 10)
                {
                    due = now;
                }
                due += count * Stopwatch.Frequency / 1000;
                long remaining = Math.Max(0, due - now);
                int waitMs = (int)((remaining + Stopwatch.Frequency / 2000) * 1000 / Stopwatch.Frequency);
                if (stop.WaitHandle.WaitOne(waitMs))
                {
                    break;
                }

                IsoResult result = Receive(data, descriptors, (int)count);
                stream.Write(UsbIp.RetIso(seq, 0, frame, descriptors, (int)count, false, result));
            }
        }
        catch (Exception e) when (stop.IsCancellationRequested && e is IOException or ObjectDisposedException)
        {
            // Closing the socket wakes the blocked read at the end of the probe.
        }
        finally
        {
            SetPlaying(false);
        }
    }

    private IsoResult Receive(byte[] data, byte[] descriptors, int count)
    {
        var actual = new int[count];
        var status = new int[count];
        Span<byte> scratch = stackalloc byte[PacketBytes];
        for (int i = 0; i < count; i++)
        {
            uint offset = UsbIp.U32(descriptors, 16 * i);
            uint length = UsbIp.U32(descriptors, 16 * i + 4);
            if (offset > data.Length || length > (uint)data.Length - offset || length > PacketBytes || length % FrameBytes != 0)
            {
                status[i] = UsbIp.EXDEV;
                continue;
            }

            actual[i] = (int)length;
            ReadOnlySpan<byte> pcm = data.AsSpan((int)offset, (int)length);
            if (!pcm.IsEmpty && onPcm is not null)
            {
                bool muted = _muted;
                bool hwVol = !muted && (isHardwareVolumeActive?.Invoke() ?? false);
                if (muted)
                {
                    Span<byte> zeros = scratch[..pcm.Length];
                    zeros.Clear();
                    onPcm(zeros);
                }
                else if (hwVol)
                {
                    onPcm(pcm);
                }
                else
                {
                    float gain = _gain;
                    if (gain >= 0.999f)
                    {
                        onPcm(pcm);
                    }
                    else
                    {
                        Span<byte> scaled = scratch[..pcm.Length];
                        ReadOnlySpan<short> src = MemoryMarshal.Cast<byte, short>(pcm);
                        Span<short> dst = MemoryMarshal.Cast<byte, short>(scaled);
                        for (int s = 0; s < src.Length; s++)
                        {
                            dst[s] = (short)Math.Clamp((int)MathF.Round(src[s] * gain), short.MinValue, short.MaxValue);
                        }
                        onPcm(scaled);
                    }
                }
            }
        }
        return new IsoResult([], [], actual, status);
    }

    private void WriteLog(string message) => log?.Invoke(message);

    private (byte[] Reply, int Status) Control(ReadOnlySpan<byte> setup, ReadOnlySpan<byte> outData)
    {
        byte type = setup[0];
        byte request = setup[1];
        ushort value = BinaryPrimitives.ReadUInt16LittleEndian(setup[2..]);
        ushort index = BinaryPrimitives.ReadUInt16LittleEndian(setup[4..]);
        if ((type & 0x60) == 0x20 && (type & 0x1F) == 0x01 && (index >> 8) == 2)
        {
            // UAC1 Feature Unit 2: master mute (selector 1) and volume -64..0 dB in 0.5 dB steps (selector 2).
            int selector = value >> 8;
            if (selector == 1)
            {
                if (request == 0x01 && outData.Length >= 1)
                {
                    _muted = outData[0] != 0;
                    onVolumeChanged?.Invoke(_muted, _volume);
                }
                return request == 0x01 ? ([], 0) : ([_muted ? (byte)1 : (byte)0], 0);
            }
            if (selector == 2)
            {
                if (request == 0x01 && outData.Length >= 2)
                {
                    _volume = Math.Clamp(BinaryPrimitives.ReadInt16LittleEndian(outData), MinVolume, MaxVolume);
                    _gain = _volume <= MinVolume ? 0f : MathF.Pow(10f, _volume / 256f / 20f);
                    onVolumeChanged?.Invoke(_muted, _volume);
                }
                if (request == 0x01)
                {
                    return ([], 0);
                }
                short v = request switch { 0x81 => _volume, 0x82 => MinVolume, 0x83 => MaxVolume, 0x84 => ResVolume, _ => (short)0 };
                return ([(byte)v, (byte)(v >> 8)], 0);
            }
            return ([], UsbIp.EPIPE);
        }
        switch (type, request)
        {
            case (0x80, 6) when value == 0x0100:
                return (Device, 0);
            case (0x80, 6) when value == 0x0200:
                return (Config, 0);
            case (0x80, 6) when value >> 8 == 3 && (byte)value < _strings.Length:
                return (_strings[(byte)value], 0);
            case (0, 5):
                return ([], 0);
            case (0, 9) when value is 0 or 1:
                _configuration = (byte)value;
                _alternate = 0;
                SetPlaying(false);
                return ([], 0);
            case (0x80, 8):
                return ([_configuration], 0);
            case (1, 11) when _configuration == 1 && index == 1 && value is 0 or 1:
                _alternate = (byte)value;
                SetPlaying(_alternate == 1);
                WriteLog(_playing ? "Stereo stream opened." : "Stereo stream closed.");
                return ([], 0);
            case (1, 11) when _configuration == 1 && index == 0 && value == 0:
                return ([], 0);
            case (0x81, 10) when index is 0 or 1:
                return ([index == 1 ? _alternate : (byte)0], 0);
            case (0x80 or 0x81 or 0x82, 0):
                return ([0, 0], 0);
            case (0 or 1 or 2, 1 or 3):
                return ([], 0);
            default:
                WriteLog($"control stall: rt=0x{type:X2} req=0x{request:X2} v=0x{value:X4} i=0x{index:X4}");
                return ([], UsbIp.EPIPE);
        }
    }
}

using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace WPods.Service;

/// <summary>
/// Optional high-quality AAC-LC encoder using an external libfdk-aac DLL (VBR mode 5 + afterburner + native
/// TT_MP4_LATM_MCP1 framing) when placed alongside WPods.Service.dll. Falls back cleanly when absent.
/// </summary>
internal sealed unsafe class StereoFdkAacPacketizer : IStereoPacketizer
{
    private const int Channels = 2;
    private const int SamplesPerFrame = 1024;
    private const int FramePcmBytes = SamplesPerFrame * Channels * sizeof(short);
    private const int RtpHeaderBytes = 12;
    private const int MaxPacketBytes = 1023;

    private const uint AacEncAot = 0x0100;
    private const uint AacEncBitrate = 0x0101;
    private const uint AacEncBitrateMode = 0x0102;
    private const uint AacEncSampleRate = 0x0103;
    private const uint AacEncChannelMode = 0x0106;
    private const uint AacEncChannelOrder = 0x0107;
    private const uint AacEncPeakBitrate = 0x0109;
    private const uint AacEncAfterburner = 0x0200;
    private const uint AacEncTransmux = 0x0300;
    private const uint AacEncHeaderPeriod = 0x0303;

    private const int InAudioData = 0;
    private const int OutBitstreamData = 3;

    private static readonly string[] DllCandidates = ["libfdk-aac-2.dll", "fdk-aac.dll", "libfdk-aac.dll"];

    private readonly nint _lib;
    private readonly delegate* unmanaged[Cdecl]<nint*, uint, uint, int> _open;
    private readonly delegate* unmanaged[Cdecl]<nint*, int> _close;
    private readonly delegate* unmanaged[Cdecl]<nint, uint, uint, int> _setParam;
    private readonly delegate* unmanaged[Cdecl]<nint, AacEncBufDesc*, AacEncBufDesc*, AacEncInArgs*, AacEncOutArgs*, int> _encode;
    private readonly Action<ReadOnlyMemory<byte>> _onPacket;
    private readonly Action<ReadOnlyMemory<byte>[], int>? _onPacketBatch;
    private readonly int _maxPayloadBytes;
    private readonly byte[] _pcmBuffer = new byte[FramePcmBytes];
    private readonly byte[] _latmBuffer = new byte[4096];
    private readonly byte[] _packet = new byte[MaxPacketBytes];
    private readonly byte[] _packet2 = new byte[MaxPacketBytes];
    private readonly ReadOnlyMemory<byte>[] _batch = new ReadOnlyMemory<byte>[2];
    private nint _handle;
    private int _pcmFill;
    private ushort _sequence;
    private uint _timestamp;
    private bool _disposed;

    public int Bitrate { get; }

    public static StereoFdkAacPacketizer? TryCreate(
        int sampleRate,
        int maxBitrate,
        int peerMtu,
        Action<ReadOnlyMemory<byte>> onPacket,
        Action<ReadOnlyMemory<byte>[], int>? onPacketBatch = null)
    {
        nint lib = 0;
        string baseDir = AppContext.BaseDirectory;
        foreach (string name in DllCandidates)
        {
            string full = Path.Combine(baseDir, name);
            if (NativeLibrary.TryLoad(full, out lib) || NativeLibrary.TryLoad(name, out lib))
            {
                break;
            }
        }
        if (lib == 0)
        {
            return null;
        }
        try
        {
            return new StereoFdkAacPacketizer(lib, sampleRate, maxBitrate, peerMtu, onPacket, onPacketBatch);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Warn("stereo", $"libfdk-aac unavailable, falling back to Media Foundation AAC: {e.Message}");
            NativeLibrary.Free(lib);
            return null;
        }
    }

    private StereoFdkAacPacketizer(
        nint lib,
        int sampleRate,
        int maxBitrate,
        int peerMtu,
        Action<ReadOnlyMemory<byte>> onPacket,
        Action<ReadOnlyMemory<byte>[], int>? onPacketBatch)
    {
        _lib = lib;
        _onPacket = onPacket;
        _onPacketBatch = onPacketBatch;
        _maxPayloadBytes = Math.Min(MaxPacketBytes, peerMtu);
        Bitrate = maxBitrate > 0 ? Math.Min(maxBitrate, 256000) : 256000;
        _open = (delegate* unmanaged[Cdecl]<nint*, uint, uint, int>)NativeLibrary.GetExport(lib, "aacEncOpen");
        _close = (delegate* unmanaged[Cdecl]<nint*, int>)NativeLibrary.GetExport(lib, "aacEncClose");
        _setParam = (delegate* unmanaged[Cdecl]<nint, uint, uint, int>)NativeLibrary.GetExport(lib, "aacEncoder_SetParam");
        _encode = (delegate* unmanaged[Cdecl]<nint, AacEncBufDesc*, AacEncBufDesc*, AacEncInArgs*, AacEncOutArgs*, int>)NativeLibrary.GetExport(lib, "aacEncEncode");

        try
        {
            nint h = 0;
            Check(_open(&h, 0, Channels), "aacEncOpen");
            _handle = h;
            Check(_setParam(_handle, AacEncAot, 2), "AOT_AAC_LC");
            Check(_setParam(_handle, AacEncSampleRate, (uint)sampleRate), "SAMPLERATE");
            Check(_setParam(_handle, AacEncChannelMode, 2), "CHANNELMODE");
            Check(_setParam(_handle, AacEncChannelOrder, 1), "CHANNELORDER");
            Check(_setParam(_handle, AacEncBitrate, (uint)Bitrate), "BITRATE");
            Check(_setParam(_handle, AacEncBitrateMode, 5), "BITRATEMODE(VBR5)");
            _ = _setParam(_handle, AacEncPeakBitrate, (uint)Bitrate);
            Check(_setParam(_handle, AacEncAfterburner, 1), "AFTERBURNER");
            Check(_setParam(_handle, AacEncTransmux, 6), "TRANSMUX(LATM_MCP1)");
            Check(_setParam(_handle, AacEncHeaderPeriod, 1), "HEADER_PERIOD");
            Check(_encode(_handle, null, null, null, null), "aacEncEncode(init)");
        }
        catch
        {
            if (_handle != 0)
            {
                nint h = _handle;
                _handle = 0;
                _ = _close(&h);
            }
            throw;
        }
    }

    public void Push(ReadOnlySpan<byte> pcm)
    {
        if (_disposed)
        {
            return;
        }
        int offset = 0;
        while (offset < pcm.Length)
        {
            int copy = Math.Min(FramePcmBytes - _pcmFill, pcm.Length - offset);
            pcm.Slice(offset, copy).CopyTo(_pcmBuffer.AsSpan(_pcmFill));
            _pcmFill += copy;
            offset += copy;
            if (_pcmFill == FramePcmBytes)
            {
                EncodeFrame();
                _pcmFill = 0;
            }
        }
    }

    private void EncodeFrame()
    {
        int written;
        fixed (byte* inPtr = _pcmBuffer)
        fixed (byte* outPtr = _latmBuffer)
        {
            void* inBuf = inPtr;
            int inId = InAudioData;
            int inSize = FramePcmBytes;
            int inElem = sizeof(short);
            var inDesc = new AacEncBufDesc { NumBufs = 1, Bufs = &inBuf, BufferIdentifiers = &inId, BufSizes = &inSize, BufElSizes = &inElem };

            void* outBuf = outPtr;
            int outId = OutBitstreamData;
            int outSize = _latmBuffer.Length;
            int outElem = 1;
            var outDesc = new AacEncBufDesc { NumBufs = 1, Bufs = &outBuf, BufferIdentifiers = &outId, BufSizes = &outSize, BufElSizes = &outElem };

            var inArgs = new AacEncInArgs { NumInSamples = SamplesPerFrame * Channels, NumAncBytes = 0 };
            AacEncOutArgs outArgs = default;
            Check(_encode(_handle, &inDesc, &outDesc, &inArgs, &outArgs), "aacEncEncode");
            written = outArgs.NumOutBytes;
        }
        if (written <= 0)
        {
            return;
        }

        int maxChunk = _maxPayloadBytes - RtpHeaderBytes;
        uint ts = _timestamp;
        _timestamp += SamplesPerFrame;

        if (written <= maxChunk)
        {
            WriteRtpPacket(_packet, last: true, ts, _latmBuffer.AsSpan(0, written));
            _onPacket(_packet.AsMemory(0, RtpHeaderBytes + written));
            return;
        }

        if (_onPacketBatch is not null && written <= maxChunk * 2)
        {
            int chunk1 = maxChunk;
            int chunk2 = written - maxChunk;
            WriteRtpPacket(_packet, last: false, ts, _latmBuffer.AsSpan(0, chunk1));
            WriteRtpPacket(_packet2, last: true, ts, _latmBuffer.AsSpan(chunk1, chunk2));
            _batch[0] = _packet.AsMemory(0, RtpHeaderBytes + chunk1);
            _batch[1] = _packet2.AsMemory(0, RtpHeaderBytes + chunk2);
            _onPacketBatch(_batch, 2);
            return;
        }

        for (int offset = 0; offset < written; offset += maxChunk)
        {
            int chunk = Math.Min(maxChunk, written - offset);
            bool last = offset + chunk == written;
            WriteRtpPacket(_packet, last, ts, _latmBuffer.AsSpan(offset, chunk));
            _onPacket(_packet.AsMemory(0, RtpHeaderBytes + chunk));
        }
    }

    private void WriteRtpPacket(byte[] dst, bool last, uint ts, ReadOnlySpan<byte> payload)
    {
        dst[0] = 0x80;
        dst[1] = last ? (byte)0xE0 : (byte)0x60;
        BinaryPrimitives.WriteUInt16BigEndian(dst.AsSpan(2), _sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(4), ts);
        BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(8), 1);
        payload.CopyTo(dst.AsSpan(RtpHeaderBytes));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_handle != 0)
        {
            nint h = _handle;
            _handle = 0;
            _ = _close(&h);
        }
        NativeLibrary.Free(_lib);
    }

    private static void Check(int err, string op)
    {
        if (err != 0)
        {
            throw new IOException($"libfdk-aac {op} failed (0x{err:X}).");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AacEncBufDesc
    {
        public int NumBufs;
        public void** Bufs;
        public int* BufferIdentifiers;
        public int* BufSizes;
        public int* BufElSizes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AacEncInArgs
    {
        public int NumInSamples;
        public int NumAncBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AacEncOutArgs
    {
        public int NumOutBytes;
        public int NumInSamples;
        public int NumAncBytes;
    }
}

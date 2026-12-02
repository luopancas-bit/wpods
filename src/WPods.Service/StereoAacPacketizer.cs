using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace WPods.Service;

internal interface IStereoPacketizer : IDisposable
{
    void Push(ReadOnlySpan<byte> pcm);
}

/// <summary>
/// Encodes 48 kHz 16-bit stereo PCM into AAC-LC via Windows Media Foundation and wraps each access unit in an
/// RFC 3016 LATM AudioMuxElement + 12-byte RTP header for A2DP MPEG-2,4 AAC streaming.
/// </summary>
internal sealed unsafe class StereoAacPacketizer : IStereoPacketizer
{
    private const int Channels = 2;
    private const int SamplesPerFrame = 1024;
    private const int FramePcmBytes = SamplesPerFrame * Channels * sizeof(short); // 4096 bytes
    private const int RtpHeaderBytes = 12;
    private const int MaxPacketBytes = 1023;
    private const uint MfVersion = 0x00020070;
    private const uint MftMessageNotifyBeginStreaming = 0x10000000;
    private const uint MftMessageNotifyStartOfStream = 0x10000003;
    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);

    private static readonly Guid ClsidAacMftEncoder = new("93AF0C51-2275-45d2-A35B-F2BA21CAED00");
    private static readonly Guid IidImfTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MfMediaTypeAudio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfAudioFormatPcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfAudioFormatAac = new("00001610-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfMtAudioBitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MfMtAudioSamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MfMtAudioNumChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MfMtAudioBlockAlignment = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid MfMtAudioAvgBytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static readonly Guid MfMtAacPayloadType = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");

    private static readonly int[] SupportedBitrates = [256000, 192000, 160000, 128000, 96000];
    private static readonly Lazy<int> MfInit = new(() => MFStartup(MfVersion, 0));

    private readonly Action<ReadOnlyMemory<byte>> _onPacket;
    private readonly Action<ReadOnlyMemory<byte>[], int>? _onPacketBatch;
    private readonly int _sampleRate;
    private readonly long _frameDuration100Ns;
    private readonly uint _audioSpecificConfig;
    private readonly int _maxPayloadBytes;
    private readonly byte[] _pcmBuffer = new byte[FramePcmBytes];
    private readonly byte[] _latmBuffer = new byte[4096];
    private readonly byte[] _packet = new byte[MaxPacketBytes];
    private readonly byte[] _packet2 = new byte[MaxPacketBytes];
    private readonly ReadOnlyMemory<byte>[] _batch = new ReadOnlyMemory<byte>[2];
    private int _pcmFill;
    private long _sampleTime100Ns;
    private ushort _sequence;
    private uint _timestamp;
    private nint _mft;
    private nint _inSample;
    private nint _inBuffer;
    private nint _outSample;
    private nint _outBuffer;
    private bool _disposed;

    public int Bitrate { get; }

    public StereoAacPacketizer(
        int sampleRate,
        int requestedBitrate,
        int peerMtu,
        Action<ReadOnlyMemory<byte>> onPacket,
        Action<ReadOnlyMemory<byte>[], int>? onPacketBatch = null)
    {
        if (sampleRate is not (44100 or 48000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate));
        }
        _sampleRate = sampleRate;
        _frameDuration100Ns = sampleRate == 44100 ? 232199 : 213333;
        _audioSpecificConfig = sampleRate == 44100 ? 0x1210u : 0x1190u;
        _onPacket = onPacket;
        _onPacketBatch = onPacketBatch;
        _maxPayloadBytes = Math.Min(MaxPacketBytes, peerMtu);
        Bitrate = SelectBitrate(requestedBitrate, _maxPayloadBytes);
        try
        {
            ThrowIfFailed(MfInit.Value, "MFStartup");

            Guid clsid = ClsidAacMftEncoder;
            Guid iid = IidImfTransform;
            ThrowIfFailed(CoCreateInstance(&clsid, 0, 1, &iid, out _mft), "CoCreateInstance(CLSID_AACMFTEncoder)");

            nint inType = 0;
            nint outType = 0;
            try
            {
                ThrowIfFailed(MFCreateMediaType(out inType), "MFCreateMediaType(in)");
                SetGuid(inType, MfMtMajorType, MfMediaTypeAudio);
                SetGuid(inType, MfMtSubtype, MfAudioFormatPcm);
                SetUInt32(inType, MfMtAudioBitsPerSample, 16);
                SetUInt32(inType, MfMtAudioSamplesPerSecond, (uint)_sampleRate);
                SetUInt32(inType, MfMtAudioNumChannels, Channels);
                SetUInt32(inType, MfMtAudioBlockAlignment, Channels * sizeof(short));
                SetUInt32(inType, MfMtAudioAvgBytesPerSecond, (uint)(_sampleRate * Channels * sizeof(short)));
                ThrowIfFailed(MftSetInputType(_mft, 0, inType, 0), "IMFTransform.SetInputType");

                ThrowIfFailed(MFCreateMediaType(out outType), "MFCreateMediaType(out)");
                SetGuid(outType, MfMtMajorType, MfMediaTypeAudio);
                SetGuid(outType, MfMtSubtype, MfAudioFormatAac);
                SetUInt32(outType, MfMtAudioBitsPerSample, 16);
                SetUInt32(outType, MfMtAudioSamplesPerSecond, (uint)_sampleRate);
                SetUInt32(outType, MfMtAudioNumChannels, Channels);
                SetUInt32(outType, MfMtAudioAvgBytesPerSecond, (uint)(Bitrate / 8));
                SetUInt32(outType, MfMtAacPayloadType, 0); // Raw AAC access units
                ThrowIfFailed(MftSetOutputType(_mft, 0, outType, 0), "IMFTransform.SetOutputType");
            }
            finally
            {
                Release(ref inType);
                Release(ref outType);
            }

            ThrowIfFailed(MftProcessMessage(_mft, MftMessageNotifyBeginStreaming, 0), "MFT_MESSAGE_NOTIFY_BEGIN_STREAMING");
            ThrowIfFailed(MftProcessMessage(_mft, MftMessageNotifyStartOfStream, 0), "MFT_MESSAGE_NOTIFY_START_OF_STREAM");

            ThrowIfFailed(MFCreateSample(out _inSample), "MFCreateSample(in)");
            ThrowIfFailed(MFCreateMemoryBuffer(FramePcmBytes, out _inBuffer), "MFCreateMemoryBuffer(in)");
            ThrowIfFailed(SampleAddBuffer(_inSample, _inBuffer), "IMFSample.AddBuffer(in)");

            ThrowIfFailed(MFCreateSample(out _outSample), "MFCreateSample(out)");
            ThrowIfFailed(MFCreateMemoryBuffer(4096, out _outBuffer), "MFCreateMemoryBuffer(out)");
            ThrowIfFailed(SampleAddBuffer(_outSample, _outBuffer), "IMFSample.AddBuffer(out)");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal static int SelectBitrate(int maxBitrate, int peerMtu)
    {
        int cap = maxBitrate > 0 ? maxBitrate : 256000;
        if (peerMtu < 800)
        {
            cap = Math.Min(cap, 192000);
        }
        foreach (int candidate in SupportedBitrates)
        {
            if (candidate <= cap)
            {
                return candidate;
            }
        }
        return SupportedBitrates[^1];
    }

    public void Push(ReadOnlySpan<byte> pcm)
    {
        if (_disposed)
        {
            return;
        }
        if (pcm.Length % 4 != 0)
        {
            throw new InvalidOperationException("Stereo PCM must be aligned to 4-byte frames.");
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
                EncodeFrame(_pcmBuffer);
                _pcmFill = 0;
            }
        }
    }

    private void EncodeFrame(ReadOnlySpan<byte> frame)
    {
        ThrowIfFailed(BufferLock(_inBuffer, out byte* ptr, out _, out _), "IMFMediaBuffer.Lock(in)");
        try
        {
            frame.CopyTo(new Span<byte>(ptr, FramePcmBytes));
        }
        finally
        {
            _ = BufferUnlock(_inBuffer);
        }
        ThrowIfFailed(BufferSetCurrentLength(_inBuffer, FramePcmBytes), "IMFMediaBuffer.SetCurrentLength(in)");
        ThrowIfFailed(SampleSetTime(_inSample, _sampleTime100Ns), "IMFSample.SetSampleTime");
        ThrowIfFailed(SampleSetDuration(_inSample, _frameDuration100Ns), "IMFSample.SetSampleDuration");
        _sampleTime100Ns += _frameDuration100Ns;

        ThrowIfFailed(MftProcessInput(_mft, 0, _inSample, 0), "IMFTransform.ProcessInput");
        DrainOutput();
    }

    private void DrainOutput()
    {
        while (true)
        {
            ThrowIfFailed(BufferSetCurrentLength(_outBuffer, 0), "IMFMediaBuffer.SetCurrentLength(out)");
            var output = new MftOutputDataBuffer { StreamId = 0, Sample = _outSample };
            int hr = MftProcessOutput(_mft, 0, 1, &output, out _);
            if (output.Events != 0)
            {
                nint ev = output.Events;
                Release(ref ev);
            }
            if (hr == MfETransformNeedMoreInput)
            {
                return;
            }
            if (hr == MfETransformStreamChange)
            {
                continue;
            }
            ThrowIfFailed(hr, "IMFTransform.ProcessOutput");

            ThrowIfFailed(BufferLock(_outBuffer, out byte* ptr, out _, out uint currentLength), "IMFMediaBuffer.Lock(out)");
            try
            {
                if (currentLength > 0)
                {
                    EmitRtpLatm(new ReadOnlySpan<byte>(ptr, (int)currentLength));
                }
            }
            finally
            {
                _ = BufferUnlock(_outBuffer);
            }
        }
    }

    private void EmitRtpLatm(ReadOnlySpan<byte> rawAac)
    {
        int latmLength = LatmLength(rawAac.Length);
        if (latmLength > _latmBuffer.Length)
        {
            Log.Warn("stereo", $"AAC frame skipped: {latmLength} bytes exceeds buffer");
            return;
        }

        int written = WriteLatmStereo(_latmBuffer, rawAac, _audioSpecificConfig);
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
        dst[1] = last ? (byte)0xE0 : (byte)0x60; // RFC 3016: M=1 on last fragment, M=0 on earlier fragments, PT=96.
        BinaryPrimitives.WriteUInt16BigEndian(dst.AsSpan(2), _sequence++);
        BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(4), ts);
        BinaryPrimitives.WriteUInt32BigEndian(dst.AsSpan(8), 1);
        payload.CopyTo(dst.AsSpan(RtpHeaderBytes));
    }

    internal static int LatmLength(int rawAacBytes) => (66 + (rawAacBytes / 255 + 1) * 8 + rawAacBytes * 8 + 7) / 8;

    /// <summary>
    /// Writes a self-contained RFC 3016 LATM AudioMuxElement (muxConfigPresent=1, useSameStreamMux=0,
    /// audioMuxVersion=1, matching Apple/Android/FDK-AAC A2DP framing: 47 FC 00 00 ...) for 44.1/48 kHz stereo AAC-LC.
    /// </summary>
    internal static int WriteLatmStereo(Span<byte> dst, ReadOnlySpan<byte> rawAac, uint audioSpecificConfig)
    {
        var bw = new BitWriter(dst);
        bw.Write(0, 1);      // useSameStreamMux = 0
        bw.Write(1, 1);      // audioMuxVersion = 1
        bw.Write(0, 1);      // audioMuxVersionA = 0
        bw.Write(0, 2);      // taraBufferFullness: bytesForValue = 0 (1 byte)
        bw.Write(0xFF, 8);   // taraBufferFullness = 0xFF (unknown)
        bw.Write(1, 1);      // allStreamsSameTimeFraming = 1
        bw.Write(0, 6);      // numSubFrames = 0 (1 subframe)
        bw.Write(0, 4);      // numProgram = 0 (1 program)
        bw.Write(0, 3);      // numLayer = 0 (1 layer)
        bw.Write(0, 2);      // ascLen: bytesForValue = 0 (1 byte)
        bw.Write(16, 8);     // ascLen = 16 bits
        bw.Write(audioSpecificConfig, 16); // 0x1210 (44.1 kHz) or 0x1190 (48 kHz) Stereo AAC-LC
        bw.Write(0, 3);      // frameLengthType[0] = 0 (variable)
        bw.Write(0xFF, 8);   // latmBufferFullness[0] = 0xFF
        bw.Write(0, 1);      // otherDataPresent = 0
        bw.Write(0, 1);      // crcCheckPresent = 0

        int rem = rawAac.Length;
        while (rem >= 255)
        {
            bw.Write(0xFF, 8);
            rem -= 255;
        }
        bw.Write((uint)rem, 8);

        for (int i = 0; i < rawAac.Length; i++)
        {
            bw.Write(rawAac[i], 8);
        }
        return bw.Finish();
    }

    private ref struct BitWriter(Span<byte> dst)
    {
        private readonly Span<byte> _dst = dst;
        private int _pos;
        private uint _acc;
        private int _bits;

        public void Write(uint value, int count)
        {
            _acc = (_acc << count) | (value & ((1u << count) - 1));
            _bits += count;
            while (_bits >= 8)
            {
                _bits -= 8;
                _dst[_pos++] = (byte)(_acc >> _bits);
            }
        }

        public int Finish()
        {
            if (_bits > 0)
            {
                _dst[_pos++] = (byte)(_acc << (8 - _bits));
                _bits = 0;
            }
            return _pos;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Release(ref _outBuffer);
        Release(ref _outSample);
        Release(ref _inBuffer);
        Release(ref _inSample);
        Release(ref _mft);
    }

    private static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0)
        {
            throw new IOException($"{operation} failed (0x{hr:X8}).");
        }
    }

    private static void Release(ref nint obj)
    {
        if (obj != 0)
        {
            nint p = obj;
            obj = 0;
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(void***)p)[2])(p);
        }
    }

    private static void SetGuid(nint attrs, Guid key, Guid value)
    {
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, Guid*, int>)(*(void***)attrs)[24])(attrs, &key, &value);
        ThrowIfFailed(hr, "IMFAttributes.SetGUID");
    }

    private static void SetUInt32(nint attrs, Guid key, uint value)
    {
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, int>)(*(void***)attrs)[21])(attrs, &key, value);
        ThrowIfFailed(hr, "IMFAttributes.SetUINT32");
    }

    private static int MftSetInputType(nint mft, uint streamId, nint type, uint flags) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)(*(void***)mft)[15])(mft, streamId, type, flags);

    private static int MftSetOutputType(nint mft, uint streamId, nint type, uint flags) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)(*(void***)mft)[16])(mft, streamId, type, flags);

    private static int MftProcessMessage(nint mft, uint message, nuint param) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nuint, int>)(*(void***)mft)[23])(mft, message, param);

    private static int MftProcessInput(nint mft, uint streamId, nint sample, uint flags) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, nint, uint, int>)(*(void***)mft)[24])(mft, streamId, sample, flags);

    private static int MftProcessOutput(nint mft, uint flags, uint count, MftOutputDataBuffer* samples, out uint status)
    {
        uint s = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, uint, uint, MftOutputDataBuffer*, uint*, int>)(*(void***)mft)[25])(mft, flags, count, samples, &s);
        status = s;
        return hr;
    }

    private static int SampleSetTime(nint sample, long time100Ns) =>
        ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[36])(sample, time100Ns);

    private static int SampleSetDuration(nint sample, long duration100Ns) =>
        ((delegate* unmanaged[Stdcall]<nint, long, int>)(*(void***)sample)[38])(sample, duration100Ns);

    private static int SampleAddBuffer(nint sample, nint buffer) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)sample)[42])(sample, buffer);

    private static int BufferLock(nint buffer, out byte* data, out uint maxLength, out uint currentLength)
    {
        byte* p = null;
        uint max = 0, cur = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, byte**, uint*, uint*, int>)(*(void***)buffer)[3])(buffer, &p, &max, &cur);
        data = p;
        maxLength = max;
        currentLength = cur;
        return hr;
    }

    private static int BufferUnlock(nint buffer) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)buffer)[4])(buffer);

    private static int BufferSetCurrentLength(nint buffer, uint length) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, int>)(*(void***)buffer)[6])(buffer, length);

    [StructLayout(LayoutKind.Sequential)]
    private struct MftOutputDataBuffer
    {
        public uint StreamId;
        public nint Sample;
        public uint Status;
        public nint Events;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(Guid* clsid, nint outer, uint clsContext, Guid* iid, out nint ppv);

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out nint mediaType);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateSample(out nint sample);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMemoryBuffer(uint maxLength, out nint buffer);
}

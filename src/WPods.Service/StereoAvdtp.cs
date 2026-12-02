namespace WPods.Service;

internal enum StereoCodec
{
    Sbc,
    Aac,
}

/// <summary>
/// Outgoing AVDTP stream with AAC-LC preference and SBC fallback. The caller owns both L2CAP channels and must hold
/// exclusive AVDTP access and serialize start and close. Exchange returns a complete single-packet response on the
/// signaling channel.
/// </summary>
internal sealed class StereoAvdtp(
    Func<byte[], CancellationToken, Task<byte[]>> exchange,
    Func<CancellationToken, Task<int>> openMedia)
{
    private const byte Discover = 1, GetCapabilities = 2, Configure = 3, Open = 6, Start = 7, Close = 8, Abort = 10, GetAllCapabilities = 12;
    private const byte SourceSeid = 1;
    private byte _nextLabel;
    private byte _sink;
    public bool Streaming { get; private set; }
    public StereoCodec Codec { get; private set; } = StereoCodec.Sbc;
    public int Bitrate { get; private set; } = 357000;
    public int SampleRate { get; private set; } = 48000;

    /// <summary>Discovers and starts one stream. On failure the caller must release its media and signaling channels.</summary>
    public async Task StartAsync(int sampleRate, CancellationToken cancellationToken)
    {
        if (_sink != 0)
        {
            throw new InvalidOperationException("The stereo stream is already configured.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;
        byte[] endpoints = await RequestAsync(Discover, [], token).ConfigureAwait(false);
        if (endpoints.Length % 2 != 0)
        {
            throw new IOException("Invalid AVDTP endpoint list.");
        }
        (byte sink, StereoCodec codec, int bitrate, byte[] config) = await FindSinkAsync(endpoints, sampleRate, token).ConfigureAwait(false);
        try
        {
            // A missing response may mean the remote already applied the configuration.
            _sink = sink;
            Codec = codec;
            Bitrate = bitrate;
            SampleRate = sampleRate;
            await RequestAsync(Configure, config, token).ConfigureAwait(false);
            await RequestAsync(Open, [sink], token).ConfigureAwait(false);
            int mediaMtu = await openMedia(token).WaitAsync(token).ConfigureAwait(false);
            int minMtu = codec == StereoCodec.Aac ? 512 : StereoSbcPacketizer.MediaPacketBytes;
            if (mediaMtu < minMtu)
            {
                throw new IOException($"AVDTP media MTU {mediaMtu} is too small for {codec} stereo playback.");
            }
            await RequestAsync(Start, [sink], token).ConfigureAwait(false);
            Streaming = true;
        }
        catch (AvdtpRejectedException e) when (e.Signal == Configure)
        {
            // A busy sink could belong to Windows or another source. Do not abort its stream.
            _sink = 0;
            throw;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException)
        {
            await AbortAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task CloseAsync(CancellationToken token)
    {
        if (_sink == 0)
        {
            return;
        }
        Streaming = false;
        try
        {
            await RequestAsync(Close, [_sink], token).ConfigureAwait(false);
            _sink = 0;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException)
        {
            await AbortAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<(byte Sink, StereoCodec Codec, int Bitrate, byte[] Config)> FindSinkAsync(byte[] endpoints, int sampleRate, CancellationToken token)
    {
        (byte Sink, StereoCodec Codec, int Bitrate, byte[] Config)? sbcFallback = null;
        bool is44k = sampleRate == 44100;
        byte freqHi = is44k ? (byte)0x01 : (byte)0x00;
        byte freqLoCh = is44k ? (byte)0x04 : (byte)0x84; // 44.1 kHz (in hi byte) or 48 kHz (0x80) | Stereo (0x04).
        for (int i = 0; i < endpoints.Length; i += 2)
        {
            byte endpoint = endpoints[i];
            byte seid = (byte)(endpoint >> 2);
            if (seid is 0 or 63 || (endpoint & 2) != 0 || (endpoints[i + 1] & 0xF8) != 8)
            {
                continue; // Invalid, busy, or not an audio sink.
            }
            byte wireSeid = (byte)(seid << 2);
            byte[] capabilities;
            try
            {
                capabilities = await RequestAsync(GetAllCapabilities, [wireSeid], token).ConfigureAwait(false);
            }
            catch (AvdtpRejectedException)
            {
                try
                {
                    capabilities = await RequestAsync(GetCapabilities, [wireSeid], token).ConfigureAwait(false);
                }
                catch (AvdtpRejectedException)
                {
                    continue;
                }
            }
            if (TryMatchAac(capabilities, freqHi, freqLoCh, out byte objectType, out int maxBitrate, out bool vbr))
            {
                int bitrate = StereoAacPacketizer.SelectBitrate(maxBitrate, 1023);
                byte[] aacConfig =
                [
                    wireSeid, SourceSeid << 2,
                    1, 0,    // Media transport, no data.
                    7, 8,    // Media codec, eight bytes.
                    0, 2,    // Audio, MPEG-2,4 AAC.
                    objectType,
                    freqHi,
                    freqLoCh,
                    (byte)((vbr ? 0x80 : 0x00) | ((bitrate >> 16) & 0x7F)),
                    (byte)((bitrate >> 8) & 0xFF),
                    (byte)(bitrate & 0xFF),
                ];
                Log.Info("stereo", $"AVDTP AAC ({sampleRate} Hz) caps={Convert.ToHexString(capabilities)} config={Convert.ToHexString(aacConfig)}");
                return (wireSeid, StereoCodec.Aac, bitrate, aacConfig);
            }
            if (sbcFallback is null && SupportsStereoSbc(capabilities, sampleRate))
            {
                byte sbcFreqMode = StereoSbcPacketizer.FrequencyAndMode(sampleRate);
                byte[] sbcConfig =
                [
                    wireSeid, SourceSeid << 2,
                    1, 0,    // Media transport, no data.
                    7, 6,    // Media codec, six bytes.
                    0, 0,    // Audio, SBC.
                    sbcFreqMode, StereoSbcPacketizer.BlocksSubbandsAllocation,
                    StereoSbcPacketizer.Bitpool, StereoSbcPacketizer.Bitpool,
                ];
                sbcFallback = (wireSeid, StereoCodec.Sbc, is44k ? 328000 : 357000, sbcConfig);
            }
        }
        return sbcFallback ?? throw new IOException($"No free AVDTP sink supports AAC-LC or SBC stereo at {sampleRate} Hz.");
    }

    private static bool TryMatchAac(ReadOnlySpan<byte> capabilities, byte freqHi, byte freqLoCh, out byte objectType, out int maxBitrate, out bool vbr)
    {
        objectType = 0;
        maxBitrate = 0;
        vbr = false;
        bool transport = false, codec = false;
        while (capabilities.Length >= 2)
        {
            byte category = capabilities[0];
            int length = capabilities[1];
            capabilities = capabilities[2..];
            if (length > capabilities.Length)
            {
                return false;
            }
            ReadOnlySpan<byte> value = capabilities[..length];
            transport |= category == 1 && length == 0;
            if (category == 7 && length == 8 && value[0] == 0 && value[1] == 2
                && (value[2] & 0xC0) != 0 && (value[3] & freqHi) == freqHi && (value[4] & freqLoCh) == freqLoCh)
            {
                // Prefer MPEG-2 AAC LC (0x80), else MPEG-4 AAC LC (0x40).
                objectType = (value[2] & 0x80) != 0 ? (byte)0x80 : (byte)0x40;
                vbr = (value[5] & 0x80) != 0;
                maxBitrate = ((value[5] & 0x7F) << 16) | (value[6] << 8) | value[7];
                codec = true;
            }
            capabilities = capabilities[length..];
        }
        return capabilities.IsEmpty && transport && codec;
    }

    private static bool SupportsStereoSbc(ReadOnlySpan<byte> capabilities, int sampleRate)
    {
        byte freqMode = StereoSbcPacketizer.FrequencyAndMode(sampleRate);
        bool transport = false, codec = false;
        while (capabilities.Length >= 2)
        {
            byte category = capabilities[0];
            int length = capabilities[1];
            capabilities = capabilities[2..];
            if (length > capabilities.Length)
            {
                return false;
            }
            ReadOnlySpan<byte> value = capabilities[..length];
            transport |= category == 1 && length == 0;
            codec |= category == 7 && length == 6 && value[0] == 0 && value[1] == 0
                && (value[2] & freqMode) == freqMode
                && (value[3] & StereoSbcPacketizer.BlocksSubbandsAllocation) == StereoSbcPacketizer.BlocksSubbandsAllocation
                && value[4] <= StereoSbcPacketizer.Bitpool && value[5] >= StereoSbcPacketizer.Bitpool;
            capabilities = capabilities[length..];
        }
        return capabilities.IsEmpty && transport && codec;
    }

    private async Task<byte[]> RequestAsync(byte signal, byte[] body, CancellationToken token)
    {
        byte label = _nextLabel;
        _nextLabel = (byte)((_nextLabel + 1) & 0x0F);
        byte[] request = [(byte)(label << 4), signal, .. body];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        byte[] reply = await exchange(request, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        if (reply.Length < 2 || reply[0] >> 4 != label || (reply[0] & 0x0C) != 0 || reply[1] != signal)
        {
            throw new IOException($"Unexpected AVDTP response for signal 0x{signal:X2}.");
        }
        if ((reply[0] & 3) != 2)
        {
            throw new AvdtpRejectedException(signal);
        }
        return reply[2..];
    }

    private async Task AbortAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await RequestAsync(Abort, [_sink], timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException)
        {
            Log.Info("stereo", $"AVDTP abort did not complete: {e.Message}");
        }
        finally
        {
            _sink = 0;
        }
    }

    private sealed class AvdtpRejectedException(byte signal) : IOException($"AVDTP signal 0x{signal:X2} was rejected.")
    {
        public byte Signal { get; } = signal;
    }
}

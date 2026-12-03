namespace WPods.Service;

/// <summary>Opt-in bridge from the virtual USB playback endpoint to WPods' own AVDTP stream.</summary>
internal sealed class StereoPlayback(HciProxy hci) : IDisposable
{
    private const int IdleGraceMs = 400;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _playingChanged = new(0, 1);
    private IStereoPacketizer? _encoder;
    private long _queued;
    private long _dropped;
    private int _desiredAvrcpVolume = -1;
    private int _lastSentAvrcpVolume = -1;
    private long _lastAvrcpSentAt;
    private long _lastPcmAt;

    public void Dispose() => _playingChanged.Dispose();

    private void SignalPlayingChanged()
    {
        try
        {
            _playingChanged.Release();
        }
        catch (SemaphoreFullException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static void Run(HciProxy hci, ulong address, string? deviceName, CancellationToken stop)
    {
        const string bus = "1-99";
        try
        {
            using var server = new UsbIpServer();
            int port = 0;
            try
            {
                byte[] info = UsbIp.DeviceInfo(bus, StereoProbe.Device, StereoProbe.Config, 2);
                var attached = server.AttachAsync(bus, info, stop).GetAwaiter().GetResult();
                port = attached.Port;
                using var client = attached.Client;
                using var stopWithUsb = CancellationTokenSource.CreateLinkedTokenSource(stop);
                using var disposeOnStop = stopWithUsb.Token.Register(client.Dispose);
                using var playback = new StereoPlayback(hci);
                var usb = new StereoProbe(
                    playback.OnPcm,
                    message => Log.Info("stereo", message),
                    _ => playback.SignalPlayingChanged(),
                    deviceName,
                    address,
                    (muted, vol) => playback.OnVolumeChanged(address, StereoProbe.VolumeToAvrcp(muted, vol)),
                    () => hci.IsStereoHardwareVolumeActive(address));
                Log.Info("stereo", $"virtual USB stereo endpoint attached on port {port}");
                Task bluetooth = playback.ServeBluetoothAsync(usb, address, stopWithUsb.Token);
                try
                {
                    usb.Serve(client.GetStream(), stopWithUsb.Token);
                }
                finally
                {
                    stopWithUsb.Cancel();
                    bluetooth.GetAwaiter().GetResult();
                }
            }
            finally
            {
                if (port > 0)
                {
                    UsbIpServer.Detach(port);
                }
                server.StopReconnect(bus);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Service stopped.
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Log.Error("stereo", "experimental playback stopped", e);
        }
    }

    private async Task ServeBluetoothAsync(StereoProbe usb, ulong address, CancellationToken stop)
    {
        string? lastFailure = null;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                bool hasRecentPcm = Environment.TickCount64 - Volatile.Read(ref _lastPcmAt) < IdleGraceMs;
                if (usb.Playing && hasRecentPcm)
                {
                    await PlayAsync(usb, address, stop).ConfigureAwait(false);
                    lastFailure = null;
                    continue;
                }
                FlushPendingHardwareVolume(address);
                await _playingChanged.WaitAsync(500, stop).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
            {
                if (lastFailure != e.Message)
                {
                    lastFailure = e.Message;
                    Log.Warn("stereo", $"Bluetooth playback unavailable: {e.Message}");
                }
                int backoffMs = e.Message.Contains("encrypted", StringComparison.OrdinalIgnoreCase) ? 250 : 2000;
                if (stop.WaitHandle.WaitOne(backoffMs))
                {
                    return;
                }
            }
        }
    }

    private async Task PlayAsync(StereoProbe usb, ulong address, CancellationToken stop)
    {
        int sampleRate = usb.SampleRate;
        var (stream, signaling, media) = await hci.StartStereoAsync(address, sampleRate, stop).ConfigureAwait(false);
        try
        {
            Action<ReadOnlyMemory<byte>> emit = packet =>
            {
                if (hci.TryQueueStereoMedia(media, packet.Span))
                {
                    _queued++;
                }
                else
                {
                    _dropped++;
                }
            };
            Action<ReadOnlyMemory<byte>[], int> emitBatch = (packets, count) =>
            {
                if (hci.TryQueueStereoMediaBatch(media, packets, count))
                {
                    _queued += count;
                }
                else
                {
                    _dropped += count;
                }
            };
            IStereoPacketizer? fdk = stream.Codec == StereoCodec.Aac
                ? StereoFdkAacPacketizer.TryCreate(sampleRate, stream.Bitrate, media.PeerMtu, emit, emitBatch)
                : null;
            using IStereoPacketizer encoder = fdk ?? (stream.Codec == StereoCodec.Aac
                ? new StereoAacPacketizer(sampleRate, stream.Bitrate, media.PeerMtu, emit, emitBatch)
                : new StereoSbcPacketizer(sampleRate, emit));
            lock (_gate)
            {
                _queued = _dropped = 0;
                _encoder = encoder;
            }
            string codecLabel = encoder switch
            {
                StereoFdkAacPacketizer f => $"FDK-AAC VBR5 {f.Bitrate / 1000} kbps",
                StereoAacPacketizer a => $"AAC {a.Bitrate / 1000} kbps",
                StereoSbcPacketizer s => $"SBC Joint Stereo {s.Bitrate / 1000} kbps",
                _ => stream.Codec.ToString(),
            };
            Log.Info("stereo", $"AVDTP streaming ({codecLabel}, {sampleRate} Hz), MTU {media.PeerMtu}");
            Volatile.Write(ref _lastPcmAt, Environment.TickCount64);
            _ = SyncAvrcpOnStartAsync(address, usb, stop);
            try
            {
                bool wasPlaying = usb.Playing;
                while (hci.CanWriteStereoMedia(media) && usb.SampleRate == sampleRate)
                {
                    FlushPendingHardwareVolume(address);
                    bool playingNow = usb.Playing;
                    if (playingNow && !wasPlaying)
                    {
                        // Resume: re-assert the headset volume in case anything else changed it while paused.
                        SyncHardwareVolume(address, usb.AvrcpVolume, force: true);
                    }
                    wasPlaying = playingNow;
                    if (Environment.TickCount64 - Volatile.Read(ref _lastPcmAt) >= IdleGraceMs)
                    {
                        break;
                    }
                    await _playingChanged.WaitAsync(50, stop).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (_gate)
                {
                    _encoder = null;
                    var (written, discarded) = hci.StereoMediaTotals(media);
                    Log.Info("stereo", $"AVDTP stopped: {_queued} queued, {written} written, {_dropped} dropped before queue, {discarded} discarded after queue");
                }
            }
        }
        finally
        {
            try
            {
                if (hci.CanWriteStereoMedia(media))
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await stream.CloseAsync(timeout.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or InvalidOperationException)
            {
                Log.Warn("stereo", $"AVDTP close did not complete: {e.Message}");
            }
            finally
            {
                hci.CloseStereoChannel(media, "Stereo playback stopped.");
                hci.CloseStereoChannel(signaling, "Stereo playback stopped.");
            }
        }
    }

    private async Task SyncAvrcpOnStartAsync(ulong address, StereoProbe usb, CancellationToken stop)
    {
        try
        {
            await hci.EnsureStereoAvrcpAsync(address, stop).ConfigureAwait(false);
            SyncHardwareVolume(address, usb.AvrcpVolume, force: true);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
    }

    private void OnVolumeChanged(ulong address, byte avrcpVolume)
    {
        SyncHardwareVolume(address, avrcpVolume, force: false);
        SignalPlayingChanged();
    }

    private void SyncHardwareVolume(ulong address, byte avrcpVolume, bool force)
    {
        bool sendNow = false;
        lock (_gate)
        {
            _desiredAvrcpVolume = avrcpVolume;
            long now = Environment.TickCount64;
            if (force || (avrcpVolume != _lastSentAvrcpVolume && now - _lastAvrcpSentAt >= 40))
            {
                _lastAvrcpSentAt = now;
                sendNow = true;
            }
        }
        if (sendNow && hci.TrySetStereoHardwareVolume(address, avrcpVolume))
        {
            lock (_gate)
            {
                _lastSentAvrcpVolume = avrcpVolume;
            }
        }
    }

    private void FlushPendingHardwareVolume(ulong address)
    {
        int pending = -1;
        lock (_gate)
        {
            if (_desiredAvrcpVolume >= 0 && _desiredAvrcpVolume != _lastSentAvrcpVolume
                && Environment.TickCount64 - _lastAvrcpSentAt >= 40)
            {
                pending = _desiredAvrcpVolume;
                _lastAvrcpSentAt = Environment.TickCount64;
            }
        }
        if (pending >= 0 && hci.TrySetStereoHardwareVolume(address, (byte)pending))
        {
            lock (_gate)
            {
                _lastSentAvrcpVolume = pending;
            }
        }
    }

    private void OnPcm(ReadOnlySpan<byte> pcm)
    {
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastPcmAt);
        Volatile.Write(ref _lastPcmAt, now);
        bool wake = false;
        lock (_gate)
        {
            if (_encoder is { } encoder)
            {
                encoder.Push(pcm);
            }
            else if (now - prev >= 100)
            {
                wake = true;
            }
        }
        if (wake)
        {
            SignalPlayingChanged();
        }
    }
}

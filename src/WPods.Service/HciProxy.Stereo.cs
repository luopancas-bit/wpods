using System.Buffers.Binary;

namespace WPods.Service;

internal sealed partial class HciProxy
{
    private ulong _exclusiveStereoTarget;

    internal void SetExclusiveStereoTarget(ulong address)
    {
        lock (_gate)
        {
            if (address == _exclusiveStereoTarget)
            {
                return;
            }
            ulong previous = _exclusiveStereoTarget;
            _exclusiveStereoTarget = address;
            foreach (Link link in _links.Values)
            {
                if (previous != 0 && link.Address == previous)
                {
                    YieldStereoToWindowsLocked(link);
                }
                else if (OwnsStereo(link))
                {
                    RetireWindowsStereoLocked(link);
                }
            }
        }
    }

    private bool OwnsStereo(Link link) => _exclusiveStereoTarget != 0 && link.Address == _exclusiveStereoTarget && !link.Le;

    // Inspect only complete, unfragmented L2CAP signaling PDUs. Preserve all unrelated HCI packets and commands.
    internal byte[] RefuseWindowsStereoConnections(byte[] packets)
    {
        lock (_gate)
        {
            if (_exclusiveStereoTarget == 0 && !_links.Values.Any(link => link.RetiringStereo.Count != 0))
            {
                return packets;
            }
            using var output = new MemoryStream(packets.Length);
            bool changed = false;
            int at = 0;
            while (packets.Length - at >= 4)
            {
                ReadOnlySpan<byte> packet = packets.AsSpan(at);
                int size = 4 + BinaryPrimitives.ReadUInt16LittleEndian(packet[2..]);
                if (size > packet.Length)
                {
                    break;
                }
                packet = packet[..size];
                at += size;
                ushort handle = BinaryPrimitives.ReadUInt16LittleEndian(packet);
                if (size >= 16 && ((handle >> 12) & 3) != 1
                    && BinaryPrimitives.ReadUInt16LittleEndian(packet[4..]) == size - 8
                    && BinaryPrimitives.ReadUInt16LittleEndian(packet[6..]) == 1
                    && _links.TryGetValue(handle & 0x0FFF, out Link? link) && (OwnsStereo(link) || link.RetiringStereo.Count != 0)
                    && RewriteStereoSignalingLocked(link, packet, output))
                {
                    changed = true;
                    continue;
                }
                output.Write(packet);
            }
            if (!changed)
            {
                return packets;
            }
            output.Write(packets.AsSpan(at));
            return output.ToArray();
        }
    }

    private bool RewriteStereoSignalingLocked(Link link, ReadOnlySpan<byte> packet, MemoryStream output)
    {
        ReadOnlySpan<byte> body = packet[8..];
        for (int at = 0; at < body.Length;)
        {
            if (body.Length - at < 4)
            {
                return false;
            }
            at += 4 + BinaryPrimitives.ReadUInt16LittleEndian(body[(at + 2)..]);
            if (at > body.Length)
            {
                return false;
            }
        }

        Span<byte> retained = body.Length <= 1024 ? stackalloc byte[body.Length] : new byte[body.Length];
        int kept = 0;
        bool refused = false;
        while (!body.IsEmpty)
        {
            int length = 4 + BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
            ReadOnlySpan<byte> command = body[..length];
            body = body[length..];
            if (ConsumeWindowsStereoCloseLocked(link, command))
            {
                refused = true;
            }
            else if (OwnsStereo(link) && IsAvdtpConnectionRequest(command))
            {
                byte[] response = [0, 0, 16, 0, 12, 0, 1, 0, 3, command[1], 8, 0, 0, 0, command[6], command[7], 2, 0, 0, 0];
                BinaryPrimitives.WriteUInt16LittleEndian(response, (ushort)(link.Handle | 0x2000));
                _aclOut.Add(response);
                _aclOut.End();
                refused = true;
            }
            else
            {
                command.CopyTo(retained[kept..]);
                kept += command.Length;
            }
        }
        if (!refused)
        {
            return false;
        }
        if (kept == 0)
        {
            CompleteDroppedLocked(link.Handle);
        }
        else
        {
            Span<byte> header = stackalloc byte[8];
            packet[..8].CopyTo(header);
            BinaryPrimitives.WriteUInt16LittleEndian(header[2..], (ushort)(kept + 4));
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], (ushort)kept);
            output.Write(header);
            output.Write(retained[..kept]);
        }
        return true;
    }

    private static bool IsAvdtpConnectionRequest(ReadOnlySpan<byte> sig) =>
        sig.Length >= 8 && sig[0] == 2 && BinaryPrimitives.ReadUInt16LittleEndian(sig[2..]) == 4
        && BinaryPrimitives.ReadUInt16LittleEndian(sig[4..]) == AvdtpPsm;

    // Both hosts need to release the old dynamic CIDs. Leave the ACL and the AAP recording channel alone.
    private void RetireWindowsStereoLocked(Link link)
    {
        if (!OwnsStereo(link) || _send is null || link.CallAudio || link.Voice is not null
            || link.Avdtp is not { } state)
        {
            return;
        }
        Retire(state.MediaLocal, state.MediaRemote);
        Retire(state.SignalLocal, state.SignalRemote);

        void Retire(ushort local, ushort remote)
        {
            if (local < 0x40 || remote < 0x40 || link.RetiringStereo.Any(c => c.State == state && c.Local == local && c.Remote == remote))
            {
                return;
            }
            byte windowsId = link.NextStereoWindowsId++;
            if (link.NextStereoWindowsId == 0)
            {
                link.NextStereoWindowsId = 0x80;
            }
            var retiring = new RetiringStereoChannel(state, local, remote, link.NextId, windowsId);
            link.RetiringStereo.Add(retiring);
            try
            {
                SignalLocked(link, null, 6, Cids(remote, local));
            }
            catch (InvalidOperationException)
            {
                link.RetiringStereo.Remove(retiring);
                return;
            }
            byte[] request = [0, 0, 12, 0, 8, 0, 1, 0, 6, windowsId, 4, 0, (byte)local, (byte)(local >> 8), (byte)remote, (byte)(remote >> 8)];
            BinaryPrimitives.WriteUInt16LittleEndian(request, (ushort)(link.Handle | 0x2000));
            _aclOut.Add(request);
            _aclOut.End();
        }
    }

    private static bool ConsumeWindowsStereoCloseLocked(Link link, ReadOnlySpan<byte> command)
    {
        if (command.Length != 8 || command[0] != 7)
        {
            return false;
        }
        byte id = command[1];
        ushort local = BinaryPrimitives.ReadUInt16LittleEndian(command[4..]);
        ushort remote = BinaryPrimitives.ReadUInt16LittleEndian(command[6..]);
        RetiringStereoChannel? match = link.RetiringStereo.Find(c => c.WindowsId == id && c.Local == local && c.Remote == remote);
        if (match is null)
        {
            return false;
        }
        match.WindowsClosed = true;
        if (match.PeerClosed)
        {
            link.RetiringStereo.Remove(match);
        }
        return true;
    }

    private static RetiringStereoChannel? FindRetiringStereoSignalLocked(Link link, ReadOnlySpan<byte> sig)
    {
        if (sig.Length < 8 || sig[0] is not (6 or 7) || BinaryPrimitives.ReadUInt16LittleEndian(sig[2..]) != 4)
        {
            return null;
        }
        bool request = sig[0] == 6;
        byte id = sig[1];
        ushort local = BinaryPrimitives.ReadUInt16LittleEndian(sig[(request ? 4 : 6)..]);
        ushort remote = BinaryPrimitives.ReadUInt16LittleEndian(sig[(request ? 6 : 4)..]);
        return link.RetiringStereo.Find(c => c.Local == local && c.Remote == remote && (request || c.PeerId == id));
    }

    private static bool IsRetiringStereoSignalLocked(Link link, ReadOnlySpan<byte> sig) =>
        FindRetiringStereoSignalLocked(link, sig) is not null;

    private bool HandleRetiringStereoSignalLocked(Link link, ReadOnlySpan<byte> sig)
    {
        RetiringStereoChannel? retired = FindRetiringStereoSignalLocked(link, sig);
        if (retired is null)
        {
            return false;
        }
        if (sig[0] == 6)
        {
            SendCommandLocked(link, 7, sig[1], sig.Slice(4, 4));
        }
        link.Ids.Remove(retired.PeerId);
        retired.PeerClosed = true;
        if (link.Avdtp == retired.State && !link.RetiringStereo.Any(c => c.State == retired.State && !c.PeerClosed))
        {
            link.Avdtp = null;
            Log.Info("stereo", "Windows AVDTP channels released by the AirPods");
        }
        if (retired.WindowsClosed)
        {
            link.RetiringStereo.Remove(retired);
        }
        return true;
    }

    internal async Task<(StereoAvdtp Stream, StereoL2capChannel Signaling, StereoL2capChannel Media)> StartStereoAsync(
        ulong address, int sampleRate, CancellationToken token)
    {
        Link link;
        lock (_gate)
        {
            link = _links.Values.FirstOrDefault(l => l.Address == address && !l.Le)
                ?? throw new IOException("The stereo target is not connected.");
            if (link.StereoOpening || link.StereoChannels.Count != 0)
            {
                throw new IOException("The stereo link already has an owner.");
            }
            link.StereoOpening = true;
        }

        StereoL2capChannel? signaling = null;
        StereoL2capChannel? media = null;
        try
        {
            signaling = await OpenStereoChannelAsync(link, token).ConfigureAwait(false);
            var stream = new StereoAvdtp((request, cancel) => ExchangeStereoAsync(signaling, request, cancel), async cancel =>
            {
                media = await OpenStereoChannelAsync(link, cancel).ConfigureAwait(false);
                return media.PeerMtu;
            });
            await stream.StartAsync(sampleRate, token).ConfigureAwait(false);
            lock (_gate)
            {
                ValidateStereoChannelLocked(signaling);
                ValidateStereoChannelLocked(media!);
                link.StereoMedia = media;
            }
            return (stream, signaling, media!);
        }
        catch
        {
            if (media is not null)
            {
                CloseStereoChannel(media, "AVDTP start did not complete.");
            }
            if (signaling is not null)
            {
                CloseStereoChannel(signaling, "AVDTP start did not complete.");
            }
            throw;
        }
        finally
        {
            lock (_gate)
            {
                link.StereoOpening = false;
            }
        }
    }

    internal bool TryQueueStereoMedia(StereoL2capChannel channel, ReadOnlySpan<byte> packet)
    {
        lock (_gate)
        {
            if (!CanWriteStereoMediaLocked(channel) || channel.MediaQueued >= 8
                || packet.Length < 16 || packet.Length > channel.PeerMtu)
            {
                return false;
            }
            channel.MediaQueued++;
            try
            {
                SendL2capLocked(channel.Link, channel.RemoteCid, packet, channel);
            }
            catch (InvalidOperationException)
            {
                channel.MediaQueued--;
                return false; // The USB worker is shutting down.
            }
            return true;
        }
    }

    internal bool TryQueueStereoMediaBatch(StereoL2capChannel channel, ReadOnlyMemory<byte>[] packets, int count)
    {
        lock (_gate)
        {
            if (!CanWriteStereoMediaLocked(channel) || count <= 0 || channel.MediaQueued + count > 8)
            {
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                int len = packets[i].Length;
                if (len < 16 || len > channel.PeerMtu)
                {
                    return false;
                }
            }
            for (int i = 0; i < count; i++)
            {
                channel.MediaQueued++;
                try
                {
                    SendL2capLocked(channel.Link, channel.RemoteCid, packets[i].Span, channel);
                }
                catch (InvalidOperationException)
                {
                    channel.MediaQueued--;
                    return false;
                }
            }
            return true;
        }
    }

    internal bool CanWriteStereoMedia(StereoL2capChannel channel)
    {
        lock (_gate)
        {
            return CanWriteStereoMediaLocked(channel);
        }
    }

    private bool CanWriteStereoMediaLocked(StereoL2capChannel channel)
    {
        Link link = channel.Link;
        return _send is not null && _links.GetValueOrDefault(link.Handle) == link && link.Encrypted
            && link.StereoMedia == channel && !link.CallAudio && link.Voice is null && !HasWindowsAvdtp(link);
    }

    internal void CompleteStereoMedia(StereoL2capChannel channel, bool written)
    {
        lock (_gate)
        {
            channel.MediaQueued--;
            if (written)
            {
                channel.MediaWritten++;
            }
            else
            {
                channel.MediaDiscarded++;
            }
        }
    }

    internal (long Written, long Discarded) StereoMediaTotals(StereoL2capChannel channel)
    {
        lock (_gate)
        {
            return (channel.MediaWritten, channel.MediaDiscarded);
        }
    }

    internal static byte[] BuildAvrcpSetAbsoluteVolume(byte label, byte volume) =>
    [
        (byte)((label & 0x0F) << 4), // AVCTP: transaction label, single packet (0), command (0), IPID (0).
        0x11, 0x0E,                  // Profile ID: AVRCP (0x110E).
        0x00,                        // AV/C Ctype: CONTROL.
        0x48,                        // Subunit Type: PANEL (0x09 << 3) | Subunit ID: 0.
        0x00,                        // Opcode: VENDOR DEPENDENT.
        0x00, 0x19, 0x58,            // Company ID: Bluetooth SIG (0x001958).
        0x50,                        // PDU ID: SetAbsoluteVolume.
        0x00,                        // Packet Type: Single.
        0x00, 0x01,                  // Parameter Length: 1.
        (byte)(volume & 0x7F),       // Absolute Volume: 0x00..0x7F.
    ];

    internal async Task EnsureStereoAvrcpAsync(ulong address, CancellationToken token)
    {
        Link link;
        StereoL2capChannel channel;
        lock (_gate)
        {
            if (_send is null)
            {
                return;
            }
            link = _links.Values.FirstOrDefault(l => l.Address == address && !l.Le && l.Encrypted)!;
            if (link is null || link.AvrcpRemoteCid != 0 || link.OwnAvrcpOpening || link.OwnAvrcp is not null)
            {
                return;
            }
            ushort local;
            do { local = NextCidLocked(); }
            while (link.StereoChannels.ContainsKey(local) || local == link.Aap?.LocalCid || local == link.Decline?.LocalCid);
            channel = new StereoL2capChannel(link, local);
            link.OwnAvrcp = channel;
            link.OwnAvrcpOpening = true;
            SignalLocked(link, null, 2, Cids(AvctpPsm, local), local);
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await channel.Opened.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (link.OwnAvrcp == channel && _links.GetValueOrDefault(link.Handle) == link)
                {
                    link.AvrcpLocalCid = channel.LocalCid;
                    link.AvrcpRemoteCid = channel.RemoteCid;
                    link.AvrcpPendingLabel = -1;
                    link.AvrcpVolumeAccepted = false;
                    Log.Info("stereo", $"{link.Address:X12}: own AVRCP channel open (local 0x{channel.LocalCid:X4}, remote 0x{channel.RemoteCid:X4})");
                }
            }
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException)
        {
            lock (_gate)
            {
                DropStereoChannelLocked(channel, "Own AVRCP open did not complete.", notifyPeer: true);
            }
            if (!token.IsCancellationRequested)
            {
                Log.Info("stereo", $"AVRCP channel unavailable ({e.Message}); using software volume");
            }
        }
        finally
        {
            lock (_gate)
            {
                link.OwnAvrcpOpening = false;
            }
        }
    }

    private void OnOwnAvrcpFrameLocked(Link link, StereoL2capChannel channel, ReadOnlySpan<byte> frame)
    {
        // Single-packet AVCTP command (C/R = 0) on our volume-only channel: answer so the headset never waits on us.
        if (frame.Length < 6 || (frame[0] & 0x0C) != 0 || (frame[0] & 0x02) != 0 || channel.RemoteCid == 0)
        {
            return;
        }
        byte[] reply = frame.ToArray();
        reply[0] = (byte)((frame[0] & 0xF0) | 0x02);  // Same label, response.
        if (frame[1] != 0x11 || frame[2] != 0x0E)
        {
            reply[0] |= 0x01;                          // Invalid profile identifier.
            reply = reply[..3];
        }
        else
        {
            byte opcode = frame[5];
            reply[3] = opcode == 0x7C ? (byte)0x09 : (byte)0x08; // PASS THROUGH: ACCEPTED; anything else: NOT IMPLEMENTED.
        }
        try
        {
            SendL2capLocked(link, channel.RemoteCid, reply);
        }
        catch (InvalidOperationException)
        {
        }
    }

    internal bool TrySetStereoHardwareVolume(ulong address, byte volume)
    {
        lock (_gate)
        {
            if (_send is null)
            {
                return false;
            }
            Link? link = _links.Values.FirstOrDefault(l => l.Address == address && !l.Le && l.Encrypted);
            if (link is null || link.AvrcpRemoteCid == 0)
            {
                return false;
            }
            byte label = link.NextAvrcpLabel;
            link.NextAvrcpLabel = (byte)(12 + ((label + 1) & 3));
            link.AvrcpPendingLabel = label;
            try
            {
                SendL2capLocked(link, link.AvrcpRemoteCid, BuildAvrcpSetAbsoluteVolume(label, volume));
                return true;
            }
            catch (InvalidOperationException)
            {
                link.AvrcpPendingLabel = -1;
                return false;
            }
        }
    }

    internal bool IsStereoHardwareVolumeActive(ulong address)
    {
        lock (_gate)
        {
            Link? link = _links.Values.FirstOrDefault(l => l.Address == address && !l.Le && l.Encrypted);
            return link is not null && link.AvrcpRemoteCid != 0 && link.AvrcpVolumeAccepted;
        }
    }

    private static void NoteAvrcpChannelLocked(Link link, ushort local, ushort remote)
    {
        link.AvrcpLocalCid = local;
        link.AvrcpRemoteCid = remote;
        link.AvrcpPendingLabel = -1;
        link.AvrcpVolumeAccepted = false;
        Log.Info("stereo", $"{link.Address:X12}: AVRCP channel 0x{local:X4}/0x{remote:X4}");
    }

    private static void ClearAvrcpChannelIfMatchingLocked(Link link, ushort cid1, ushort cid2)
    {
        if (link.AvrcpLocalCid != 0 && (cid1 == link.AvrcpLocalCid || cid2 == link.AvrcpLocalCid
            || cid1 == link.AvrcpRemoteCid || cid2 == link.AvrcpRemoteCid))
        {
            link.AvrcpLocalCid = 0;
            link.AvrcpRemoteCid = 0;
            link.AvrcpPendingLabel = -1;
            link.AvrcpVolumeAccepted = false;
        }
    }

    private static bool IsOwnAvrcpAnswer(Link link, ushort cid, ReadOnlySpan<byte> l2data) =>
        link.AvrcpPendingLabel >= 0 && link.AvrcpLocalCid != 0 && cid == link.AvrcpLocalCid
        && l2data.Length >= 10
        && (l2data[0] >> 4) == link.AvrcpPendingLabel
        && (l2data[0] & 0x02) != 0
        && l2data[1] == 0x11 && l2data[2] == 0x0E
        && l2data[9] == 0x50;

    private static void OnOwnAvrcpAnswerLocked(Link link, ReadOnlySpan<byte> l2data)
    {
        link.AvrcpPendingLabel = -1;
        byte ctype = (byte)(l2data[3] & 0x0F);
        bool accepted = ctype == 0x09;
        bool was = link.AvrcpVolumeAccepted;
        link.AvrcpVolumeAccepted = accepted;
        byte actual = l2data.Length >= 14 ? (byte)(l2data[13] & 0x7F) : (byte)0;
        if (accepted != was || !accepted)
        {
            link.AvrcpLastActual = actual;
            Log.Info("stereo", $"{link.Address:X12}: AVRCP SetAbsoluteVolume {(accepted ? $"accepted ({actual}/127)" : $"rejected (ctype 0x{ctype:X2})")}");
        }
    }

    /// <summary>Open one WPods-owned AVDTP channel on an encrypted, exclusively owned link.</summary>
    private async Task<StereoL2capChannel> OpenStereoChannelAsync(Link link, CancellationToken token)
    {
        StereoL2capChannel channel;
        lock (_gate)
        {
            RetireWindowsStereoLocked(link);
            if (HasWindowsAvdtp(link))
            {
                throw new IOException("Waiting for the AirPods to release the previous Windows AVDTP channels.");
            }
            if (_send is null || _links.GetValueOrDefault(link.Handle) != link || link.Le || !link.Encrypted
                || link.CallAudio || link.Voice is not null || link.StereoChannels.Count >= 2)
            {
                throw new IOException("No exclusive encrypted link is available for stereo playback.");
            }

            ushort local;
            do { local = NextCidLocked(); }
            while (link.StereoChannels.ContainsKey(local) || local == link.Aap?.LocalCid || local == link.Decline?.LocalCid || local == link.OwnAvrcp?.LocalCid);
            channel = new StereoL2capChannel(link, local);
            link.StereoChannels.Add(local, channel);
            SignalLocked(link, null, 2, Cids(AvdtpPsm, local), local);
        }
        try
        {
            await channel.Opened.Task.WaitAsync(OpenTimeout, token).ConfigureAwait(false);
            return channel;
        }
        catch (TimeoutException e)
        {
            string detail;
            lock (_gate)
            {
                detail = $"remote CID 0x{channel.RemoteCid:X4}, configured {channel.LocalConfigured}/{channel.RemoteConfigured}, "
                    + $"Windows fragment bytes {link.WindowsRemaining}, controller ACL {_outstanding}/{_aclBuffers}, WPods ACL {OursOutstandingLocked()}";
            }
            CloseStereoChannel(channel, "Stereo L2CAP open timed out.");
            throw new IOException($"Stereo L2CAP open timed out ({detail}).", e);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            CloseStereoChannel(channel, "Stereo L2CAP open did not complete.");
            throw;
        }
    }

    private async Task<byte[]> ExchangeStereoAsync(StereoL2capChannel channel, byte[] request, CancellationToken token)
    {
        TaskCompletionSource<byte[]> reply;
        lock (_gate)
        {
            ValidateStereoChannelLocked(channel);
            if (channel.Pending is not null || request.Length < 2 || request.Length > channel.PeerMtu)
            {
                throw new IOException("Invalid or overlapping AVDTP request.");
            }
            reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
            channel.Pending = reply;
            channel.ExpectedLabel = request[0] >> 4;
            channel.ExpectedSignal = request[1];
            SendL2capLocked(channel.Link, channel.RemoteCid, request);
        }
        try
        {
            return await reply.Task.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (channel.Pending == reply)
                {
                    channel.Pending = null;
                }
            }
        }
    }

    internal void CloseStereoChannel(StereoL2capChannel channel, string reason)
    {
        lock (_gate)
        {
            DropStereoChannelLocked(channel, reason, notifyPeer: true);
        }
    }

    private static bool HasWindowsAvdtp(Link link) =>
        link.Avdtp is not null || link.AvdtpRequests.Count > 0 || link.AvdtpIncoming.Count > 0;

    private void ValidateStereoChannelLocked(StereoL2capChannel channel)
    {
        Link link = channel.Link;
        if (_send is null || _links.GetValueOrDefault(link.Handle) != link || !link.Encrypted || link.CallAudio
            || link.Voice is not null || HasWindowsAvdtp(link) || !channel.Opened.Task.IsCompletedSuccessfully
            || link.StereoChannels.GetValueOrDefault(channel.LocalCid) != channel)
        {
            throw new IOException("The exclusive stereo channel is unavailable.");
        }
    }

    private void DropStereoChannelLocked(StereoL2capChannel channel, string reason, bool notifyPeer)
    {
        Link link = channel.Link;
        if (link.OwnAvrcp == channel)
        {
            link.OwnAvrcp = null;
            if (link.AvrcpLocalCid == channel.LocalCid)
            {
                link.AvrcpLocalCid = 0;
                link.AvrcpRemoteCid = 0;
                link.AvrcpPendingLabel = -1;
                link.AvrcpVolumeAccepted = false;
            }
            if (notifyPeer && channel.RemoteCid != 0 && _links.GetValueOrDefault(link.Handle) == link)
            {
                try
                {
                    SignalLocked(link, null, 6, Cids(channel.RemoteCid, channel.LocalCid));
                }
                catch (InvalidOperationException)
                {
                }
            }
            channel.End(reason);
            return;
        }
        if (link.StereoChannels.GetValueOrDefault(channel.LocalCid) != channel)
        {
            return;
        }
        link.StereoChannels.Remove(channel.LocalCid);
        // Losing either channel invalidates the stream and any queued media.
        link.StereoMedia = null;
        // Keep an outstanding Connection Request so a late accept is disconnected by the existing orphan path.
        if (notifyPeer && channel.RemoteCid != 0 && _links.GetValueOrDefault(link.Handle) == link)
        {
            try
            {
                SignalLocked(link, null, 6, Cids(channel.RemoteCid, channel.LocalCid));
            }
            catch (InvalidOperationException)
            {
                // The USB worker is already shutting down.
            }
        }
        channel.End(reason);
    }

    private void YieldStereoToWindowsLocked(Link link)
    {
        if (link.StereoChannels.Count > 0)
        {
            foreach (StereoL2capChannel channel in link.StereoChannels.Values.ToArray())
            {
                DropStereoChannelLocked(channel, "Windows started AVDTP.", notifyPeer: true);
            }
        }
    }

    private bool HandleStereoSignalingLocked(Link link, byte code, byte id, ReadOnlySpan<byte> data)
    {
        if (link.StereoChannels.Count == 0 && link.OwnAvrcp is null)
        {
            return false;
        }

        bool request = code is 4 or 6;
        ushort local = request && data.Length >= 2
            ? BinaryPrimitives.ReadUInt16LittleEndian(data)
            : link.Ids.TryGetValue(id, out Request pending) ? pending.Cid : (ushort)0;
        if (!link.StereoChannels.TryGetValue(local, out StereoL2capChannel? channel))
        {
            if (link.OwnAvrcp is { } avrcp && avrcp.LocalCid == local)
            {
                channel = avrcp;
            }
            else
            {
                return false;
            }
        }

        switch (code)
        {
            case 3 when data.Length >= 8:
                ushort result = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
                if (result != 1)
                {
                    link.Ids.Remove(id);
                    channel.RemoteCid = BinaryPrimitives.ReadUInt16LittleEndian(data);
                    if (result != 0 || channel.RemoteCid < 0x0040)
                    {
                        DropStereoChannelLocked(channel, $"Stereo connection rejected (result {result}).", notifyPeer: false);
                    }
                    else
                    {
                        SignalLocked(link, null, 4,
                            [(byte)channel.RemoteCid, (byte)(channel.RemoteCid >> 8), 0, 0], local);
                    }
                }
                break;
            case 4 when data.Length >= 4 && channel.RemoteCid != 0:
                ConfigureStereoPeerLocked(channel, id, data[2..]);
                break;
            case 5 when data.Length >= 6:
                ushort configured = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
                if (configured != 4)
                {
                    link.Ids.Remove(id);
                    if (configured != 0 || BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) != 0)
                    {
                        DropStereoChannelLocked(channel, "Stereo L2CAP configuration was not accepted.", notifyPeer: true);
                    }
                    else
                    {
                        channel.LocalConfigured = true;
                        channel.CheckOpen();
                    }
                }
                break;
            case 6 when data.Length == 4 && BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) == channel.RemoteCid:
                SendCommandLocked(link, 7, id, data);
                DropStereoChannelLocked(channel, "The AirPods closed the stereo channel.", notifyPeer: false);
                break;
            case 1:
                link.Ids.Remove(id);
                DropStereoChannelLocked(channel, "Stereo L2CAP command rejected.", notifyPeer: true);
                break;
        }
        return true;
    }

    private void ConfigureStereoPeerLocked(StereoL2capChannel channel, byte id, ReadOnlySpan<byte> data)
    {
        // The probe only supports the Basic Mode defaults. Reject partial option lists rather than assuming an MTU.
        ushort result = BinaryPrimitives.ReadUInt16LittleEndian(data) == 0 ? (ushort)0 : (ushort)2;
        int mtu = 672;
        var unknown = new List<byte>();
        for (ReadOnlySpan<byte> options = data[2..]; !options.IsEmpty;)
        {
            if (options.Length < 2 || options[1] > options.Length - 2)
            {
                result = 2;
                break;
            }
            int length = options[1];
            byte type = (byte)(options[0] & 0x7F);
            if (type == 1 && length == 2)
            {
                mtu = BinaryPrimitives.ReadUInt16LittleEndian(options[2..]);
            }
            else if (type == 2 && length == 2)
            {
                // Standard L2CAP Flush Timeout option (e.g. AirPods 4 sends 0x001E = 30 ms); accept in Basic Mode.
            }
            else if (type == 4 && length == 9)
            {
                // Standard L2CAP Retransmission & Flow Control option; accept Basic Mode (mode == 0), reject others.
                if (options[2] != 0)
                {
                    result = 1;
                }
            }
            else if ((options[0] & 0x80) == 0)
            {
                unknown.AddRange(options[..(2 + length)]);
            }
            options = options[(2 + length)..];
        }
        if (result == 0 && unknown.Count != 0)
        {
            result = 3;
        }
        SendCommandLocked(channel.Link, 5, id, [(byte)channel.RemoteCid, (byte)(channel.RemoteCid >> 8),
            0, 0, (byte)result, 0, .. (result == 3 ? unknown : [])]);
        if (result == 0)
        {
            channel.PeerMtu = mtu;
            channel.RemoteConfigured = true;
            channel.CheckOpen();
        }
    }

    internal sealed class RetiringStereoChannel(AvdtpState state, ushort local, ushort remote, byte peerId, byte windowsId)
    {
        public AvdtpState State { get; } = state;
        public ushort Local { get; } = local;
        public ushort Remote { get; } = remote;
        public byte PeerId { get; } = peerId;
        public byte WindowsId { get; } = windowsId;
        public bool PeerClosed;
        public bool WindowsClosed;
    }
}

internal sealed class StereoL2capChannel(HciProxy.Link link, ushort localCid)
{
    public HciProxy.Link Link { get; } = link;
    public ushort LocalCid { get; } = localCid;
    public ushort RemoteCid;
    public int PeerMtu = 672;
    public bool LocalConfigured;
    public bool RemoteConfigured;
    public int MediaQueued;
    public long MediaWritten;
    public long MediaDiscarded;
    public TaskCompletionSource Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<byte[]>? Pending;
    public int ExpectedLabel;
    public byte ExpectedSignal;

    public void CheckOpen()
    {
        if (LocalConfigured && RemoteConfigured)
        {
            Opened.TrySetResult();
        }
    }

    public void Receive(byte[] packet)
    {
        if (packet.Length >= 2 && packet[0] >> 4 == ExpectedLabel
            && (packet[0] & 0x0C) == 0 && (packet[0] & 3) != 0 && packet[1] == ExpectedSignal)
        {
            Pending?.TrySetResult(packet);
        }
    }

    public void End(string reason)
    {
        if (!Opened.Task.IsCompleted)
        {
            Opened.TrySetException(new IOException(reason));
            _ = Opened.Task.Exception;
        }
        Pending?.TrySetException(new IOException(reason));
    }
}

using System.Buffers.Binary;
using WPods.Service;

int passed = 0;

void Run(string name, Action test)
{
    test();
    passed++;
    Console.WriteLine($"[PASS] {name}");
}

byte[] MakeSinePcm(int frames, int sampleRate)
{
    var pcm = new byte[frames * 4];
    for (int i = 0; i < frames; i++)
    {
        double t = i / (double)sampleRate;
        short l = (short)(Math.Sin(2 * Math.PI * 440.0 * t) * 20000);
        short r = (short)(Math.Sin(2 * Math.PI * 880.0 * t) * 16000);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4, 2), l);
        BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 4 + 2, 2), r);
    }
    return pcm;
}

Run("UAC1 descriptor length, Feature Unit, and fixed 48 kHz format", () =>
{
    ushort totalLen = BinaryPrimitives.ReadUInt16LittleEndian(StereoProbe.Config.AsSpan(2));
    if (totalLen != StereoProbe.Config.Length || totalLen != 110)
        throw new Exception($"wTotalLength {totalLen} != Config.Length {StereoProbe.Config.Length} (expected 110)");
    var probe = new StereoProbe(deviceName: "py");
    if (probe.SampleRate != 48000)
        throw new Exception($"Expected 48000 Hz, got {probe.SampleRate}");
});

Run("UAC1 volume mapping and AVRCP SetAbsoluteVolume packet encoding", () =>
{
    if (StereoProbe.VolumeToAvrcp(true, 0) != 0)
        throw new Exception("Muted must map to AVRCP 0");
    if (StereoProbe.VolumeToAvrcp(false, 0) != 127)
        throw new Exception("0 dB must map to AVRCP 127");
    if (StereoProbe.VolumeToAvrcp(false, StereoProbe.MinVolume) != 0)
        throw new Exception("MinVolume must map to AVRCP 0");
    byte mid = StereoProbe.VolumeToAvrcp(false, -32 * 256);
    if (mid is < 62 or > 65)
        throw new Exception($"-32 dB mapped to unexpected AVRCP value {mid}");
    byte[] pkt = HciProxy.BuildAvrcpSetAbsoluteVolume(12, 127);
    byte[] expected = [0xC0, 0x11, 0x0E, 0x00, 0x48, 0x00, 0x00, 0x19, 0x58, 0x50, 0x00, 0x00, 0x01, 0x7F];
    if (!pkt.AsSpan().SequenceEqual(expected))
        throw new Exception($"Unexpected AVRCP packet: {Convert.ToHexString(pkt)}");
});

Run("AAC-LC 48 kHz 256 kbps LATM framing and RTP progression", () =>
{
    var packets = new List<byte[]>();
    using var enc = new StereoAacPacketizer(48000, 256000, 1023, m => packets.Add(m.ToArray()));
    if (enc.Bitrate != 256000)
        throw new Exception($"Expected 256000 bps, got {enc.Bitrate}");
    enc.Push(MakeSinePcm(1024 * 8, 48000));
    if (packets.Count < 6)
        throw new Exception($"Too few packets: {packets.Count}");
    foreach (byte[] p in packets)
    {
        if (p.Length > 1023 || p[0] != 0x80 || p[1] != 0xE0)
            throw new Exception($"Invalid RTP header or MTU overflow: len={p.Length}");
        if (p[12] != 0x47 || p[13] != 0xFC || p[14] != 0x00 || p[15] != 0x00)
            throw new Exception($"Invalid LATM v1 prefix: {Convert.ToHexString(p.AsSpan(12, 4))}");
    }
    for (int i = 1; i < packets.Count; i++)
    {
        ushort s0 = BinaryPrimitives.ReadUInt16BigEndian(packets[i - 1].AsSpan(2));
        ushort s1 = BinaryPrimitives.ReadUInt16BigEndian(packets[i].AsSpan(2));
        uint ts0 = BinaryPrimitives.ReadUInt32BigEndian(packets[i - 1].AsSpan(4));
        uint ts1 = BinaryPrimitives.ReadUInt32BigEndian(packets[i].AsSpan(4));
        if (s1 != s0 + 1 || ts1 != ts0 + 1024)
            throw new Exception($"RTP sequence/timestamp jump at {i}");
    }
});

Run("RFC 3016 multi-packet fragmentation emits atomic 2-packet batch (M=0 then M=1)", () =>
{
    var batches = new List<(byte[] First, byte[] Second)>();
    // Peer MTU 520 forces 192 kbps (~520-560 byte) AAC-LC frames to split across 2 RTP packets.
    using var enc = new StereoAacPacketizer(
        48000,
        256000,
        520,
        _ => { },
        (arr, count) =>
        {
            if (count != 2) throw new Exception($"Expected 2-packet batch, got {count}");
            batches.Add((arr[0].ToArray(), arr[1].ToArray()));
        });
    enc.Push(MakeSinePcm(1024 * 12, 48000));
    if (batches.Count == 0)
        throw new Exception("Expected at least one fragmented AAC batch at MTU 520");
    foreach (var (first, second) in batches)
    {
        if (first.Length > 520 || second.Length > 520)
            throw new Exception("Fragment exceeded peer MTU");
        if (first[1] != 0x60 || second[1] != 0xE0)
            throw new Exception($"Expected M=0 (0x60) then M=1 (0xE0), got 0x{first[1]:X2} -> 0x{second[1]:X2}");
        uint ts1 = BinaryPrimitives.ReadUInt32BigEndian(first.AsSpan(4));
        uint ts2 = BinaryPrimitives.ReadUInt32BigEndian(second.AsSpan(4));
        ushort seq1 = BinaryPrimitives.ReadUInt16BigEndian(first.AsSpan(2));
        ushort seq2 = BinaryPrimitives.ReadUInt16BigEndian(second.AsSpan(2));
        if (ts1 != ts2 || seq2 != seq1 + 1)
            throw new Exception("Fragmented batch timestamp/sequence mismatch");
    }
});

Run("AAC encoder cross-thread create, push, and dispose safety", () =>
{
    int count = 0;
    StereoAacPacketizer? enc = null;
    Task.Run(() => enc = new StereoAacPacketizer(48000, 256000, 1023, _ => Interlocked.Increment(ref count))).GetAwaiter().GetResult();
    byte[] pcm = MakeSinePcm(1024 * 6, 48000);
    var tPush = new Thread(() => enc!.Push(pcm));
    tPush.Start();
    tPush.Join();
    Task.Run(() => enc!.Dispose()).GetAwaiter().GetResult();
    if (count < 4)
        throw new Exception($"Expected >=4 cross-thread packets, got {count}");
});

Run("AVDTP prefers AirPods 4 AAC-LC 256 kbps VBR=1 over SBC", () =>
{
    byte[]? configured = null;
    var avdtp = new StereoAvdtp((req, _) =>
    {
        byte label = (byte)(req[0] & 0xF0);
        byte sig = req[1];
        byte[] reply = sig switch
        {
            1 => [ (byte)(label | 2), 1, 0x04, 0x08, 0x08, 0x08 ], // SEID 1 (SBC) + SEID 2 (AAC)
            12 when req[2] == 0x04 => [ (byte)(label | 2), 12, 0x01, 0x00, 0x07, 0x06, 0x00, 0x00, 0x3F, 0x15, 0x02, 0x35 ],
            12 when req[2] == 0x08 => [ (byte)(label | 2), 12, .. Convert.FromHexString("010007080002C0018C83E8000800") ],
            3 => RecordAndAccept(req, out configured),
            6 or 7 or 8 => [ (byte)(label | 2), sig ],
            _ => throw new Exception($"Unexpected AVDTP signal {sig}"),
        };
        return Task.FromResult(reply);
    }, _ => Task.FromResult(1023));

    avdtp.StartAsync(48000, CancellationToken.None).GetAwaiter().GetResult();
    if (avdtp.Codec != StereoCodec.Aac || avdtp.Bitrate != 256000)
        throw new Exception($"Expected AAC 256000, got {avdtp.Codec} {avdtp.Bitrate}");
    if (configured is null || !Convert.ToHexString(configured).EndsWith("000280008483E800"))
        throw new Exception($"Unexpected AAC config: {(configured is null ? "null" : Convert.ToHexString(configured))}");
});

Run("AVDTP falls back to SBC Joint Stereo bitpool 53 when AAC is absent", () =>
{
    byte[]? configured = null;
    var avdtp = new StereoAvdtp((req, _) =>
    {
        byte label = (byte)(req[0] & 0xF0);
        byte sig = req[1];
        byte[] reply = sig switch
        {
            1 => [ (byte)(label | 2), 1, 0x04, 0x08 ], // SEID 1 (SBC only)
            12 => [ (byte)(label | 2), 12, 0x01, 0x00, 0x07, 0x06, 0x00, 0x00, 0x3F, 0x15, 0x02, 0x35 ],
            3 => RecordAndAccept(req, out configured),
            6 or 7 or 8 => [ (byte)(label | 2), sig ],
            _ => throw new Exception($"Unexpected AVDTP signal {sig}"),
        };
        return Task.FromResult(reply);
    }, _ => Task.FromResult(672));

    avdtp.StartAsync(48000, CancellationToken.None).GetAwaiter().GetResult();
    if (avdtp.Codec != StereoCodec.Sbc || avdtp.Bitrate != 357000)
        throw new Exception($"Expected SBC 357000, got {avdtp.Codec} {avdtp.Bitrate}");
    if (configured is null || !Convert.ToHexString(configured).EndsWith("000011153535"))
        throw new Exception($"Unexpected SBC config: {(configured is null ? "null" : Convert.ToHexString(configured))}");
});

Run("HciProxy WaitTake waits for complete multi-chunk ACL packet before returning to Windows", () =>
{
    var proxy = new HciProxy();
    // Simulate HCI_Reset Command Complete so _aclFramed becomes true.
    proxy.FeedEvents([0x0E, 0x04, 0x01, 0x03, 0x0C, 0x00], complete: true);
    // Build a 100-byte ACL packet (handle 0x000D, PB=0b10, payload length 96 -> total 100 bytes).
    var pkt = new byte[100];
    BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(0), 0x200D);
    BinaryPrimitives.WriteUInt16LittleEndian(pkt.AsSpan(2), 96);
    for (int i = 4; i < pkt.Length; i++) pkt[i] = (byte)(i & 0xFF);

    int got = 0;
    bool ended = false;
    var dest = new byte[1025];
    var cancel = false;
    var reader = Task.Run(() => { got = proxy.WaitTake(false, dest, () => cancel, out ended); });

    // Feed first 64 bytes (partial packet) -> WaitTake must NOT return yet.
    proxy.FeedAcl(pkt.AsSpan(0, 64));
    if (reader.Wait(60))
        throw new Exception($"WaitTake returned partial ACL packet early ({got} bytes)");

    // Feed remaining 36 bytes -> WaitTake must return all 100 bytes atomically with ended=true.
    proxy.FeedAcl(pkt.AsSpan(64, 36));
    if (!reader.Wait(1000))
    {
        cancel = true;
        throw new Exception("WaitTake did not complete after full ACL packet arrived");
    }
    if (got != 100 || !ended || !dest.AsSpan(0, 100).SequenceEqual(pkt))
        throw new Exception($"Expected 100-byte complete ACL packet, got {got} bytes (ended={ended})");
});

Console.WriteLine($"ALL {passed} STEREO REGRESSION TESTS PASSED!");

static byte[] RecordAndAccept(byte[] req, out byte[] captured)
{
    captured = req[2..];
    return [(byte)((req[0] & 0xF0) | 2), req[1]];
}

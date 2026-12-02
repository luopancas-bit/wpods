# Virtual USB Stereo Playback & Shared HCI Read Protection (Fork Based on Official v0.4.5)

This document describes the features, bug fixes, tested hardware, and usage instructions added in this fork (`luopancas-bit/wpods`), built on top of upstream **WPods v0.4.5** (`06671c1`).

---

## 1. Problems Solved

1. **Preventing Packet Loss and Disconnects When Windows Cancels a Read Request**
   - On adapters such as `CSR8510 A10` (`0A12:0001`), cancelling an individual Windows USB/IP read request previously aborted the underlying physical HCI Event / ACL IN pipe. That discarded partially received Bluetooth packets, desynchronized the HCI stream, and caused automatic disconnects after ~20 seconds.
   - **Fix**: Added dedicated continuous HCI IN reader threads (`continuousHci`) and cancellation isolation so cancelling a Windows request never aborts the shared physical pipe, with clean reader teardown in `RadioLink.Stop()`.

2. **Missing Native Windows A2DP Playback Endpoint (`Unplugged`) After Adapter Takeover**
   - On official `v0.4.5` with `CSR8510 A10` + `AirPods 4 (ANC)`, Bluetooth and AVDTP channels connect normally, but Windows `AudioEndpointBuilder` leaves the native A2DP playback endpoint `Unplugged` and absent from the system output list.
   - **Fix (Virtual USB Stereo Playback)**: Uses the same `usbip-win2` mechanism as the WPods virtual microphone to expose a dedicated 48 kHz 16-bit stereo UAC1 playback endpoint — **`Speakers (WPods Stereo, <AirPods name>)`** — while `WPods.Service` manages AVDTP signaling and media streaming directly.

---

## 2. Features & Audio Pipeline

- **48 kHz Stereo AAC-LC 256 kbps (Built-In, Zero Extra DLLs)**
  - Uses Windows' built-in Media Foundation AAC encoder (`MFAACEnc.dll`) and wraps each access unit in an RFC 3016 / ISO 14496-3 `audioMuxVersion = 1` (`47 FC 00 00 ...`) LATM + RTP packet.
  - **RFC 3016 Multi-Packet Atomic Fragmentation**: Frames exceeding the peer L2CAP MTU (e.g., 1023 bytes on AirPods 4) are split into two same-timestamp RTP packets (`M=0` followed by `M=1`) and queued atomically, preventing skipped or half-sent frames on high-dynamic passages.
- **Optional `libfdk-aac` Plugin Support (VBR Mode 5 + Afterburner)**
  - If a 64-bit `libfdk-aac-2.dll`, `fdk-aac.dll`, or `libfdk-aac.dll` is placed alongside `WPods.Service.dll` locally by the user, the service automatically loads it and switches to **VBR Mode 5 + Afterburner + native `TT_MP4_LATM_MCP1`** (with 4096-byte output buffering and RFC 3016 atomic fragmentation).
  - No `libfdk-aac` source or binary is bundled in this repository or its releases (preserving GPL-3.0 license compatibility). When absent, the service seamlessly uses Windows' built-in 256 kbps AAC encoder.
- **High-Bitrate SBC Fallback**
  - Headsets that do not advertise AAC fall back automatically to **SBC Joint Stereo (`bitpool=53`)** (~357 kbps at 48 kHz, 2 frames / 251 bytes per packet, fitting a single 310-byte CSR8510 ACL buffer).
- **Automatic Attach/Detach & Per-Device Serial**
  - `WPods Stereo, <AirPods name>` attaches automatically when the paired AirPods ACL link connects (with a per-device USB serial `WPODSSTEREO<MAC>` for independent Windows volume memory) and detaches immediately when the AirPods disconnect or are placed back in the case, allowing Windows to fall back to speakers/monitor automatically.
- **Hardware Volume Sync (UAC1 Feature Unit + AVRCP Absolute Volume)**
  - Exposes a UAC1 Feature Unit (master mute and `-64..0 dB` volume in `0.5 dB` steps) on `Speakers (WPods Stereo, <AirPods name>)` and maps Windows' volume slider in real time to Bluetooth **AVRCP `SetAbsoluteVolume` (`0..127`)** over `PSM 0x0017` (reusing Windows' AVCTP channel if open, or opening a dedicated WPods AVCTP channel otherwise).
  - While AVRCP hardware volume is accepted by the headset, PCM is streamed at full digital unity gain for maximum dynamic range; if a headset does not support AVRCP Absolute Volume, the virtual device seamlessly falls back to software PCM attenuation.
- **400 ms Idle Grace Period & Anti-Stutter Tuning**
  - Brief stream close/reopen events (track changes, short app switches, system chimes) keep the AVDTP stream open for 400 ms to avoid reconnect blackouts, while longer pauses cleanly close AVDTP so the headset decoder does not starve and mute.
  - Uses an 8-frame media queue, 200 ms packet deadline, `AboveNormal` stereo USB thread priority, and process-wide one-time `MFStartup` initialization.

---

## 3. Tested Environment & Untested Scope

| Item | Verified Configuration |
|---|---|
| **Upstream Base** | Official WPods `v0.4.5` (`06671c1`) |
| **Headset** | AirPods 4 (ANC, PID `201B`, AVDTP AAC up to 256 kbps / MTU 1023) |
| **Bluetooth Adapter** | `CSR8510 A10` (USB ID `0A12:0001`) |
| **OS** | Windows 11 24H2 x64 (OS Build `26100.9457`) |
| **Simultaneous Mic** | Verified `WPods Stereo, <name>` and `Headset (A2DP, <name>)` running simultaneously |

> **Untested Scope**: Other AirPods models, other Bluetooth adapters (Intel, MediaTek, Realtek, Broadcom, etc.), and Windows 10 have not been hardware-tested yet.

---

## 4. Modified & Added Files

### Added
- `src/WPods.Service/StereoPlayback.cs`: Virtual USB render bridge, 400 ms idle grace period, and encoder selection.
- `src/WPods.Service/StereoProbe.cs`: 48 kHz 16-bit stereo UAC1 USB/IP device with per-AirPods USB serial number.
- `src/WPods.Service/StereoAvdtp.cs`: AVDTP discovery and codec negotiation (prefers AAC-LC VBR 256 kbps, falls back to SBC Joint Stereo `bitpool=53`).
- `src/WPods.Service/StereoAacPacketizer.cs`: Windows Media Foundation AAC-LC encoder + RFC 3016 LATM v1 packetizer and atomic fragmentation.
- `src/WPods.Service/StereoFdkAacPacketizer.cs`: Optional runtime loader for user-supplied `libfdk-aac` (VBR 5 + Afterburner + RFC 3016 fragmentation).
- `src/WPods.Service/StereoSbcPacketizer.cs`: High-bitrate SBC Joint Stereo (`bitpool=53`) fallback packetizer.
- `src/WPods.Service/HciProxy.Stereo.cs`: Exclusive AVDTP channel lifecycle, Windows AVDTP refusal/retirement, and single/batch atomic media queuing.
- `tests/WPods.StereoTests/`: 6 automated regression tests covering UAC1 descriptors, AAC-LC LATM framing, RFC 3016 atomic fragmentation, cross-thread COM safety, and AVDTP AAC/SBC negotiation.

### Modified
- `src/WPods.Service/Engine.cs`: Adds `EnableVirtualStereo = 1` (tracks active paired AirPods automatically) and backward-compatible `ExperimentalStereoAddress`, tying USB attach/detach to the AirPods ACL link.
- `src/WPods.Service/HciProxy.cs` & `src/WPods.Service/HciProxy.Avdtp.cs`: Continuous HCI IN queues, stereo L2CAP routing, Windows AVDTP tracking, and ACL OUT buffer reservation (200 ms stereo deadline).
- `src/WPods.Service/RadioLink.cs`: Continuous HCI IN reader threads, cancellation protection for shared HCI pipes, and clean `StopHciReaders()` shutdown.
- `src/WPods.Service/Pipes.cs`, `src/WPods.Service/WinUsb.cs`, `src/WPods.Service/WPods.Service.csproj`: App connection tracking, stereo media URB metadata, and test assembly visibility.
- `src/WPods/Audio/AacDecoder.cs`: Extends `FfmpegEncoder` to support stereo channels and direct interleaved `short` PCM input for the SBC fallback.

---

## 5. How to Enable, Disable, and Run Tests

### Enable Virtual USB Stereo (Administrator PowerShell)
Set `EnableVirtualStereo = 1` (DWord) under `HKLM:\SOFTWARE\WPods\Service` and restart `WPodsService`:

```powershell
New-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\WPods\Service' -Name EnableVirtualStereo -Value 1 -PropertyType DWord -Force
Restart-Service WPodsService
```

Once your AirPods connect, select **`Speakers (WPods Stereo, <AirPods name>)`** as your Windows output device.

### Disable and Return to Native Bluetooth Playback
```powershell
Remove-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\WPods\Service' -Name EnableVirtualStereo -ErrorAction SilentlyContinue
Restart-Service WPodsService
```

### Run Automated Regression Tests
```powershell
dotnet run --project tests/WPods.StereoTests -c Release
```

---

## 6. Known Behavior
- **Temporary bass reduction while Windows Sound Settings is open**: Opening Windows 11 **Settings > System > Sound** (or the microphone properties page) automatically opens the default microphone to drive the live input level meter. While the AirPods 4 microphone is active, Apple's firmware reduces low-frequency EQ to prevent echo/feedback; closing the Sound Settings page stops mic capture and immediately restores full bass response.

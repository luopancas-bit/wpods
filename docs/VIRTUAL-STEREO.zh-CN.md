# 虚拟 USB 立体声输出与共享蓝牙读取修复说明（Fork 基于官方 v0.4.5）

本文档说明本分支（`luopancas-bit/wpods`）在官方 **WPods v0.4.5** 基础上新增与修改的功能、已验证的硬件与系统环境、启用/回滚方式以及已知现象。

---

## 1. 解决的核心问题

1. **共享蓝牙读取取消导致丢包与断连**
   - 在部分蓝牙适配器（实测 `CSR8510 A10`）上，当 Windows 取消单个 USB/IP 读取请求时，原版会直接中止底层的物理 HCI Event / ACL IN 通道，导致已读到的半包丢失、事件错位与链路断开。
   - **修复**：引入持续 HCI 读取通道（`continuousHci`）与取消保护，取消单个 Windows 请求时不再中止共用物理管道，服务退出时通过 `StopHciReaders()` 干净收尾。
2. **原生 Windows A2DP 播放端点在接管后缺失（`Unplugged`）**
   - 官方 v0.4.5 在 `CSR8510 A10` + `AirPods 4 降噪版` 上可稳定复现：蓝牙与 AVDTP 通道已建立，但 Windows `AudioEndpointBuilder` 未发布可用播放端点，导致系统输出列表中看不到耳机。
   - **方案（虚拟 USB 立体声路线）**：与 WPods 虚拟麦克风采用同一套 `usbip-win2` 机制，新增独立的 48 kHz 16-bit 立体声 UAC1 播放端点 **`扬声器 (WPods Stereo, <耳机名称>)`**，并由 `WPods.Service` 直接接管目标耳机的 AVDTP 信令与媒体推流。

---

## 2. 功能与技术特性

- **高音质 AAC-LC 256 kbps（48 kHz 立体声）**：
  - 直接调用 Windows 10/11 系统自带的 Media Foundation AAC 编码器（`MFAACEnc.dll`，零额外 DLL 依赖），按 RFC 3016 / ISO 14496-3 封装为 `audioMuxVersion = 1`（`47 FC 00 00 ...`）LATM + RTP 媒体包。
  - 支持 **RFC 3016 多包分片与原子批量入队**：遇到大动态段落超过 `MTU 1023` 的单帧时，自动拆分为同时间戳的 2 个 RTP 包（`M=0` → `M=1`）原子入队，不跳帧、不出现半帧。
- **可选 `libfdk-aac` 高音质插件（VBR 5 + Afterburner）**：
  - 如在 `WPods.Service.dll` 同目录放置 x64 版的 `libfdk-aac-2.dll` / `fdk-aac.dll` / `libfdk-aac.dll`，服务会自动加载并启用 **VBR Mode 5 + Afterburner + 原生 `TT_MP4_LATM_MCP1`**；未放置时无缝使用 Windows 自带 256 kbps AAC。
- **SBC Joint Stereo `bitpool=53` 自动回退**：
  - 连接不支持 AAC 的蓝牙设备时，自动回退到高码率 SBC Joint Stereo（48 kHz 约 357 kbps，单包 2 帧 251 字节适配 CSR8510 单 ACL 缓冲）。
- **随蓝牙链路自动插拔 & 按耳机独立序列号**：
  - 耳机连上蓝牙时自动挂载 `WPods Stereo, <耳机名称>`（序列号 `WPODSSTEREO<MAC>`，不同耳机独立保存音量）；放回盒子断连后自动卸载，Windows 自动切回显示器/外放。
- **3 秒空闲宽限期 & 抗无线抖动调优**：
  - 播放流短暂关闭/重开（切歌、暂停恢复、提示音）在 3 秒内保持同一条 AVDTP 流不拆建，消除重连黑屏音；媒体队列 8 帧、超时 200 ms、立体声 USB 线程 `AboveNormal` 优先级。

---

## 3. 已验证环境与未验证范围

| 项目 | 实测环境 |
|---|---|
| **基线版本** | 官方 WPods `v0.4.5`（commit `06671c1`） |
| **耳机** | AirPods 4 降噪版（ANC，PID `201B`，AVDTP AAC 上限 256 kbps / MTU 1023） |
| **蓝牙适配器** | `CSR8510 A10`（硬件 ID `0A12:0001`） |
| **操作系统** | Windows 11 24H2 x64（OS Build `26100.9457`） |
| **同时开启麦克风** | 已验证 `WPods Stereo, <名称>` 与 `Headset (A2DP, <名称>)` 可同时工作 |

> **未验证范围说明**：其他 AirPods 型号、其他蓝牙适配器（Intel / MediaTek / Realtek / Broadcom 等）及 Windows 10 尚未实机验证。

---

## 4. 改动文件清单

### 新增文件
- `src/WPods.Service/StereoPlayback.cs`：虚拟 USB 播放端点与 AVDTP 推流桥接、3 秒空闲宽限期、编码器选择。
- `src/WPods.Service/StereoProbe.cs`：48 kHz 16-bit 立体声 UAC1 USB/IP 设备实现与按耳机地址生成的独立序列号。
- `src/WPods.Service/StereoAvdtp.cs`：AVDTP 发现与协商（优先 AAC-LC VBR 256 kbps，回退 SBC Joint Stereo `bitpool=53`）。
- `src/WPods.Service/StereoAacPacketizer.cs`：Windows Media Foundation AAC-LC 编码器 + RFC 3016 LATM v1 封包与分片。
- `src/WPods.Service/StereoFdkAacPacketizer.cs`：可选 `libfdk-aac` 动态加载封装（VBR 5 + Afterburner）。
- `src/WPods.Service/StereoSbcPacketizer.cs`：高码率 SBC Joint Stereo `bitpool=53` 回退封包器。
- `src/WPods.Service/HciProxy.Stereo.cs`：独占 AVDTP 通道管理、屏蔽/退让 Windows 原生 AVDTP、媒体包单包与批量原子入队。
- `tests/WPods.StereoTests/`：6 项自动化回归测试（UAC1 描述符、AAC-LC LATM 帧头、RFC 3016 分片、跨线程 COM 安全、AVDTP AAC/SBC 协商）。

### 修改文件
- `src/WPods.Service/Engine.cs`：支持 `EnableVirtualStereo = 1`（自动跟随当前配对耳机）与向后兼容的 `ExperimentalStereoAddress`，并随 ACL 链路自动挂载/卸载。
- `src/WPods.Service/HciProxy.cs` / `src/WPods.Service/HciProxy.Avdtp.cs`：接入持续 HCI 读取队列、立体声通道路由、Windows AVDTP 通道追踪与 ACL OUT 缓冲预留（超时 200 ms）。
- `src/WPods.Service/RadioLink.cs`：持续 HCI IN 读取线程、取消读取保护与 `StopHciReaders()` 干净退出。
- `src/WPods.Service/Pipes.cs` / `src/WPods.Service/WinUsb.cs` / `src/WPods.Service/WPods.Service.csproj`：前台连接状态联动、媒体包元数据字段与测试可见性。
- `src/WPods/Audio/AacDecoder.cs`：扩展 `FfmpegEncoder` 支持双声道与直接交错 `short` PCM 输入（供 SBC 回退使用）。

---

## 5. 如何启用、关闭与运行测试

### 启用虚拟 USB 立体声（需管理员权限）
在注册表 `HKLM:\SOFTWARE\WPods\Service` 下添加 DWord 值 `EnableVirtualStereo = 1`，然后重启 `WPodsService` 服务：

```powershell
New-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\WPods\Service' -Name EnableVirtualStereo -Value 1 -PropertyType DWord -Force
Restart-Service WPodsService
```

连上 AirPods 后，在 Windows 声音输出中选择 **`扬声器 (WPods Stereo, <你的耳机名>)`** 即可。

### 关闭并恢复原生蓝牙播放
删除 `EnableVirtualStereo` 并重启服务即可：

```powershell
Remove-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\WPods\Service' -Name EnableVirtualStereo -ErrorAction SilentlyContinue
Restart-Service WPodsService
```

### 运行自动化回归测试
```powershell
dotnet run --project tests/WPods.StereoTests -c Release
```

---

## 6. 已知使用说明
- **打开 Windows“系统 → 声音”设置页时低频变化**：Windows 11 打开声音/麦克风属性页面时会自动开启默认麦克风以驱动实时电平条，触发 AirPods 4 固件进入麦克风抗回声 EQ（低频变轻）；关闭声音设置页后麦克风停止，低频即刻恢复。这属于 Windows 与 AirPods 固件的正常行为，日常听歌时关闭声音设置页即可。

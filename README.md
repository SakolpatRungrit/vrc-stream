# VRC Stream

Share your screen (or one window) plus PC audio into VRChat as a low-latency `rtspt://` link. You don't need OBS.

- **Capture:** Windows Graphics Capture through FFmpeg `gfxcapture`. It grabs a monitor or a single window and scales on the GPU.
- **Encode:** zero-copy NVENC on NVIDIA or AMF on AMD. QuickSync and x264 are used as fallbacks. The encoder is detected automatically.
- **Audio:** all PC audio, or **one app only** (and its helper processes) via Windows' per-app loopback (Windows 10 2004+). No virtual cable needed.
- **Server:** a bundled MediaMTX. Viewers watch with `rtspt://`. Publishing is only allowed from this PC.
- **OBS still works if you want it:** stream to `rtmp://localhost/live` with your stream key (the part after `live/` in the link).

## Use

1. Unzip `VRCStream.zip` anywhere and run `VRCStream.exe`. On first launch, allow the one admin prompt; it adds the firewall rule.
2. Pick a source and quality, then press **GO LIVE**. The link is copied automatically.
3. Everyone watching turns on **Allow Untrusted URLs** in VRChat, then pastes the link into an **AVPro** video player.

The app opens port 8554 on your router automatically (UPnP) and shows whether friends can reach you:

- **Green:** ready.
- **Amber, "UPnP is off":** forward TCP 8554 to your PC yourself.
- **Amber, "can't loop back":** friends can watch, but your own VRChat may not play the link.
- **Red, "CGNAT":** your ISP doesn't give you a public IP, so direct links can't work from outside.

Public and Group Public instances only play the link if the world's creator has allowlisted your address.

**Upload:** every viewer pulls their own copy, so your upload is about bitrate × viewers (8 Mbps × 10 friends = 80 Mbps). The **UPLOAD MBPS** card shows the live total.

**Encoding:** **Fast** (GPU, lowest delay), **Compatible** (NV12 like OBS) or **CPU** (x264, leaves the graphics card to VR). Capture always runs on the same GPU as the encoder; if NVIDIA's encoder is unavailable, the reason is shown under the link.

**Audio:** **Off**, **All PC audio**, or one app (the menu lists apps that are playing sound). Gaps are filled with silence, so the stream never freezes when audio stops.

Settings and logs are stored in `%AppData%\VRCStream`: `ffmpeg.log` (encoder), `mediamtx.log` (server, why viewers or the stream disconnected), and `error.log` (why GO LIVE failed).

## Build

Pick one way:

- **GitHub:** every push to `main` builds and publishes the release named after `<Version>` in `src/VRCStream.csproj`. Bump the version to make a new release; a push without a bump refreshes the current one. The build fails if the bundled FFmpeg rejects the app's options.
- **Local:** install the .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`), then run `powershell -ExecutionPolicy Bypass -File build.ps1`. The output goes to `dist\VRCStream.zip`.

## Licenses

The FFmpeg build is GPL and MediaMTX is MIT. Their license files are in `tools\`. If you distribute the zip publicly, link to FFmpeg's source as the GPL requires.

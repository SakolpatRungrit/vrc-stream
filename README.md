# VRC Stream

Share your screen (or one window) plus PC audio into VRChat as a low-latency `rtspt://` link. You don't need OBS.

- **Capture:** Windows Graphics Capture through FFmpeg `gfxcapture`. It grabs a monitor or a single window and scales on the GPU.
- **Encode:** zero-copy NVENC on NVIDIA or AMF on AMD. QuickSync and x264 are used as fallbacks. The encoder is detected automatically.
- **Audio:** WASAPI loopback, so whatever you hear goes into the stream. No virtual cable needed.
- **Server:** a bundled MediaMTX. Viewers watch with `rtspt://`. Publishing is only allowed from this PC.
- **OBS still works if you want it:** stream to `rtmp://localhost/live` with your stream key (the part after `live/` in the link).

## Use

1. Unzip `VRCStream.zip` anywhere and run `VRCStream.exe`.
2. Pick a source and quality, then press **GO LIVE**. The link is copied automatically.
3. In VRChat, turn on **Allow Untrusted URLs** and paste the link into an **AVPro** video player.

**Friends (internet):** forward TCP port 8554 on your router to this PC. The app adds the Windows Firewall rule after one admin prompt. In Public and Group Public instances, a link from your own server only plays if the world's creator has allowlisted your domain.

Settings and `ffmpeg.log` are stored in `%AppData%\VRCStream`.

## Build

Pick one way:

- **GitHub:** push this folder to a repo, then run **Actions → build** (or push a `v1.0.0` tag to make a release). Download `VRCStream.zip` from the run.
- **Local:** install the .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`), then run `powershell -ExecutionPolicy Bypass -File build.ps1`. The output goes to `dist\VRCStream.zip`.

## Licenses

The FFmpeg build is GPL and MediaMTX is MIT. Their license files are in `tools\`. If you distribute the zip publicly, link to FFmpeg's source as the GPL requires.

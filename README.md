# VRC Stream

A gateway that turns your **OBS** stream into a low-latency `rtspt://` link that VRChat video players can play.

OBS handles capture, audio and encoding. VRC Stream runs the server (MediaMTX), builds the link, opens your router port, and shows who's watching.

## Use

1. Unzip `VRCStream.zip` anywhere and run `VRCStream.exe`. On first launch, allow the one admin prompt; it adds the firewall rule.
2. In OBS, go to **Tools → WebSocket Server Settings** and tick **Enable WebSocket server**. If it shows a password, paste it into VRC Stream.
3. Click **Set up OBS**. VRC Stream fills in OBS's stream server (`rtmp://localhost/live`) and your stream key. You can also copy both by hand.
4. Press **Start Streaming** in OBS. VRC Stream turns **LIVE**.
5. Copy the **VRChat link**. Everyone watching turns on **Allow Untrusted URLs** in VRChat, then pastes the link into an **AVPro** video player.

**OBS settings for low delay** (OBS's remote control can't change these, so set them once):

- Settings → Output → Output Mode **Advanced**
- Video Encoder **NVIDIA NVENC H.264** (or AMD/QuickSync H.264)
- Rate Control **CBR**, Bitrate **6000–8000 Kbps**
- Keyframe Interval **1 s**
- Tuning **Ultra Low Latency**, no B-frames

VRChat needs **H.264** video and **AAC** audio. VRC Stream warns you if OBS sends anything else.

**Friends over the internet:** the app opens the port on your router automatically (UPnP). Behind CGNAT (for example 3BB), enter your DDNS domain and port under *Public address*. The network card tells you whether friends can connect. Public instances only play links whose address the world's creator has allowlisted.

**Updates:** the app checks GitHub at startup and every 6 hours. Click **Update** to download the new version and restart; your settings and stream key are kept.

Settings and the server log (`mediamtx.log`) are stored in `%AppData%\VRCStream`.

## Build

- **GitHub:** every push to `main` builds and publishes the release named after `<Version>` in `src/VRCStream.csproj`. Bump the version to make a new release; the app's update check only offers a higher version. The build fails if MediaMTX won't start with `src/mediamtx.yml`.
- **Local:** install the .NET 8 SDK (`winget install Microsoft.DotNet.SDK.8`), then run `powershell -ExecutionPolicy Bypass -File build.ps1`. The output goes to `dist\VRCStream.zip`.

MediaMTX is MIT licensed; its license is in `tools\`.

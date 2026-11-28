# CastScreen – Screen Casting Receiver for Windows

**English** | [简体中文](README.zh-CN.md)

Turn a Windows PC into a casting receiver: iPhone / iPad / Mac, Android phones, video apps and other Windows PCs can cast to it.
Simple interface, window or fullscreen playback, choice of monitor, picture cropping, large-text mode and 10 interface languages.

| Protocol | Who can cast | How it works |
|---|---|---|
| **AirPlay** | Screen Mirroring and audio from iPhone / iPad / Mac | Implemented from scratch in C#: mDNS advertising, pairing, FairPlay, decryption; video / audio played by VLC. No Bonjour or any other software to install |
| **DLNA** | The "Cast / TV" button in video and music apps (Bilibili, Youku, Tencent Video, iQIYI, NetEase Music…) | Own DLNA renderer (SSDP + UPnP AVTransport / RenderingControl / ConnectionManager + eventing), played by VLC |
| **Miracast** | Windows PCs (`Win + K`), Android "Wireless display / Screen mirroring" | Uses Windows' built-in "Wireless Display" app (Miracast needs the Wi-Fi Direct driver stack, so only the system can implement it) |
| Google Cast (Chromecast) | — | ❌ Not supported: receivers need a Google-certified device certificate |

---

## Download

Get the latest zip from [Releases](https://github.com/rongf/CastScreen/releases), extract the whole `CastScreen` folder and run `CastScreen.exe`
(requires the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0), see below).

If Windows shows **"Windows protected your PC"**, click **More info → Run anyway**. Releases are not code-signed yet,
so Windows SmartScreen warns about them; see [Code signing policy](#code-signing-policy).

## Requirements to run

| Item | Requirement |
|---|---|
| OS | Windows 10 / 11, **64-bit** (x64) |
| Runtime | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (x64). Not needed for a self-contained build (see below) |
| Player | Nothing to install: the VLC library (libvlc, about 108 MB) ships with the app in the `libvlc\` folder |
| Network | The phone and the PC must be on the **same local network** (same Wi-Fi / router). "Guest network" or "AP isolation" on some routers prevents discovery |
| Firewall | On first launch Windows Firewall asks for permission: tick **Private networks** and allow. Ports used: AirPlay TCP 7000 and others, mDNS UDP 5353, DLNA TCP 49152 (another is chosen if busy), SSDP UDP 1900 |
| Miracast (optional) | A wireless card that supports Miracast (Wi-Fi Direct; desktops without Wi-Fi can't use it) and the Windows optional feature "Wireless Display" (Settings → System → Optional features; the app has a shortcut button) |
| Graphics (recommended) | A GPU with H.264 hardware decoding (any recent integrated graphics), which saves CPU at 4K / 60 fps |

To run: double-click `CastScreen.exe`. Settings and logs are stored in `%AppData%\CastScreen\` (`settings.json`, `crop.json`, `castscreen.log`).

---

## Requirements to develop

| Item | Requirement |
|---|---|
| OS | Windows 10 / 11 x64 (WPF only builds and runs on Windows) |
| SDK | [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (developed with 10.0.204) |
| IDE (any) | A Visual Studio version that supports .NET 10 (with the ".NET desktop development" workload), JetBrains Rider, or VS Code + C# Dev Kit. The command line alone also works |
| NuGet packages | Restored automatically on build: `LibVLCSharp.WPF` 3.10.2, `VideoLAN.LibVLC.Windows` 3.0.24 (VLC library, x64 only), `BouncyCastle.Cryptography` 2.7.0 (Ed25519 / X25519 / AES) |
| Network | The first build needs access to nuget.org to download the packages |
| Python (optional) | Only to regenerate the app icon: Python 3 + Pillow (`pip install pillow`), then `python tools/make-icon.py` |
| Test devices (recommended) | An iPhone / iPad (AirPlay) and an Android phone or a video app with a cast button (DLNA), on the same network as the dev PC |

### Build and run

```powershell
# Run for development
dotnet run --project src\CastScreen

# Publish (target PC needs the .NET 10 Desktop Runtime; about 114 MB, mostly VLC)
dotnet publish src\CastScreen -c Release -r win-x64 --self-contained false -o dist

# Publish self-contained (nothing to install on the target PC, but larger)
dotnet publish src\CastScreen -c Release -r win-x64 --self-contained true -o dist-standalone
```

Copy the whole `dist` folder to share the app (the exe alone is not enough). The app is single-instance: starting it again while it runs shows a notice.

### Development notes

- New UI text: add the same key to **every** `Strings.*.xaml` in `src/CastScreen/Localization/`; use `{DynamicResource Key}` in XAML and `Loc.T("Key")` / `Loc.F("Key", args)` in code.
- New language: copy `Strings.en.xaml` to `Strings.<code>.xaml` and translate it, register it in `Languages` in `Loc.cs` (sorted by the language's own name), and add a system-language mapping in `Loc.Map` if needed.
- Playback uses LibVLC: AirPlay video is wrapped into a live MPEG-TS stream and audio into a live MKV stream for VLC (`TsLiveWriter` / `MkvLiveWriter`). The picture size VLC reports lags behind after a rotation, so AirPlay uses the size reported by the sender.
- Cropping uses VLC's "left+top+right+bottom" border format; VLC 3 gets the aspect ratio wrong for portrait pictures with the "WxH+X+Y" format.
- The log ("Log" at the top right of the app, or `%AppData%\CastScreen\castscreen.log`) records protocol handshakes, picture sizes, crops and more; check it first when troubleshooting.

---

## Quick start

1. **Open the app** and pick a casting method at the top; the status should show "● Running":
   - **AirPlay** for Apple devices, **DLNA** for Android / video apps, **Miracast** for Windows PCs or Android "Wireless display".
2. **Cast from your phone** and pick the device name shown in the app:
   - **iPhone / iPad**: swipe down from the top-right corner to open Control Center → **Screen Mirroring** → pick the device name.
   - **Video apps**: tap the **Cast / TV** icon on the playback page → pick the device name.
   - **Miracast**: press **Win + K** on another Windows PC, or open "Wireless display" on Android → pick this PC.
3. **Watch**: the picture opens automatically. Move the mouse to show the control bar: 🔊 mute / volume, ⛶ fullscreen, ✂ crop, ✕ stop.
   **Double-click** the picture to toggle fullscreen, **Esc** to leave it.
4. **Hide part of the picture** (e.g. an app's bottom buttons): press **C**, drag the white frame around the part to keep, click "Done". It's applied automatically next time.
5. **Text too small**: click **Aa Large text** at the top right. **Language**: the dropdown at the top right. **Problems**: click "Help" or "Log".

Device not found? Make sure the phone and PC are on the **same Wi-Fi**, and allow **Private networks** in the Windows Firewall prompt.

> Settings apply immediately; there is no Save button. For a sharper picture, set the AirPlay "Resolution" to 2560×1440 or 3840×2160.

## Project structure

```
src/CastScreen/
  App.xaml(.cs)              Startup, single instance, language loading
  MainWindow.xaml(.cs)       Settings window
  HelpWindow / LogWindow     Help and log windows
  Localization/              UI text for 10 languages (Strings.<code>.xaml) and Loc.cs
  Assets/                    App icon
  Core/                      Settings (AppSettings), logging, monitors, tray icon, large-text mode (UiScale)
  Player/                    Player window (control bar, window / fullscreen, crop editor), crop presets (CropStore), LibVLC
  Dlna/                      DLNA renderer: SSDP discovery, HTTP server, SOAP control, GENA events
  AirPlay/Native/            AirPlay: mDNS, RTSP, pairing, mirror / audio receivers, live TS / MKV muxing, playback
  AirPlay/FairPlay/          FairPlay key decryption
  Miracast/                  Opening / closing Windows "Wireless Display"
tools/make-icon.py           Generates the app icon (Python + Pillow)
dist/                        Publish output
```

## Known limitations

- AirPlay: no connection password (PIN), FairPlay v2 (some macOS senders), H.265, or the URL-only AirPlay video mode (senders fall back to screen mirroring).
- Some video apps protect their cast URLs (e.g. some paid content), so only the official TV app can play them.
- Only one casting method runs at a time, each playing one stream; a new cast replaces the current one.
- Miracast shows its picture in Windows' "Wireless Display" window, so this app's player and cropping don't apply to it (use `Win + Shift + Enter` for fullscreen).
- UI translations other than Simplified Chinese and English have not been reviewed by native speakers. Improvements are welcome.

## Contributing

Bug reports, translations and code are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md).
Questions go to [Discussions](https://github.com/rongf/CastScreen/discussions); security problems should be reported privately (see [SECURITY.md](SECURITY.md)).
This project follows a [Code of Conduct](CODE_OF_CONDUCT.md).

## Code signing policy

Releases are built from this repository by [GitHub Actions](.github/workflows/release.yml); nothing is built or signed on a personal computer.
Signing is being set up with SignPath Foundation (application pending); until then releases are unsigned.
Once approved: free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [rongf](https://github.com/rongf)
- Approvers: [rongf](https://github.com/rongf)

Changes from anyone else are merged only through reviewed pull requests, and every signed release is approved manually.
Only CastScreen's own binaries (`CastScreen.exe`, `CastScreen.dll`) are signed; third-party libraries are shipped unchanged.

**Privacy:** This program will not transfer any information to other networked systems unless specifically requested by the user or the person installing or operating it.
CastScreen only answers devices on your local network that you cast from, and only plays the addresses those devices send it.

## License

CastScreen is free software under the [GNU General Public License v3.0 or later](LICENSE).
You may use, modify and redistribute it; if you distribute it (modified or not), you must make the source code available under the same license.

It is GPL because the FairPlay code in `AirPlay/FairPlay/` is derived from [playfair](https://github.com/EstebanKubata/playfair) (GPL-3.0),
via the C# port in [airplayreceiver](https://github.com/SteeBono/airplayreceiver) (MIT).
See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for all third-party components and their licenses (VLC / LibVLCSharp: LGPL-2.1+, BouncyCastle: MIT).

## Acknowledgements

Thanks to the open-source AirPlay receivers [UxPlay](https://github.com/FDH2/UxPlay), [RPiPlay](https://github.com/FD-/RPiPlay)
and [airplayreceiver](https://github.com/SteeBono/airplayreceiver), which were used as protocol references, and to [VLC](https://www.videolan.org/) for playback.

## Disclaimer

CastScreen is an independent, AirPlay-compatible receiver. It is not affiliated with, endorsed by or sponsored by Apple Inc.
AirPlay, iPhone, iPad and Mac are trademarks of Apple Inc.; Miracast is a trademark of the Wi-Fi Alliance; DLNA is a trademark of the Digital Living Network Alliance.

# LanScreen

![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg) ![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011-blue) ![Android TV](https://img.shields.io/badge/Android%20TV-5.0%2B-green)

Stream your Windows PC screen and audio to an Android TV over your local network. LanScreen is designed for low-latency viewing without remote control.

[繁體中文完整使用及技術文件](docs/README.zh-Hant.md)

## Features

- Hardware-accelerated H.264 encoding where supported, with software fallback.
- Android MediaCodec decoding and WASAPI system audio capture.
- LAN discovery, mutual authentication, and encrypted audio/video streaming.
- One-step Windows build without Visual Studio, Android Studio or Gradle.
- View-only streaming: no remote keyboard or mouse control.

## Requirements

- 64-bit Windows 10 or 11; a supported GPU is recommended.
- Android TV / Google TV running Android 5.0 or later.
- Both devices on a trusted local network; Ethernet or 5 GHz Wi-Fi is recommended.
- Internet access for the first build (approximately 430 MB of tools).

## Quick start

1. Download the source via **Code → Download ZIP** or clone this repository. Extract it to a simple path such as `C:\LanScreen`.
2. Run `BUILD.bat` to generate `LanScreenServer.exe` and `LanScreen-TV.apk` locally.
3. Review the firewall script before running it on your trusted private network. If prompted to change all public networks to private, select **N** and change only your trusted home network in Windows Settings if needed.
4. Install the generated APK on your TV, then start `LanScreenServer.exe` on your PC and open the TV app (電腦畫面).
5. Edit `config.ini` for frame rate, bitrate, resolution, audio and other settings; restart the server to apply changes.

## Security and distribution

Each fresh installation generates a 256-bit pairing key. Subsequent builds reuse it. The TV APK contains this key and must remain private. **Do not publish the generated APK, `secret.key`, `signing.keystore`, or other build outputs.** The PC server also needs the matching local `secret.key` and downloaded FFmpeg.

This project is designed for trusted local networks, not internet exposure. Do not port-forward its TCP/UDP ports. The custom protocol has not been independently security-audited. The build tool may download FFmpeg or JDK without hash verification if a checksum is unavailable or a fallback mirror is used; review downloads before running. See [SECURITY.md](SECURITY.md).

## Source layout

```text
BUILD.bat                  Build entry point
setup_firewall.bat         Windows firewall configuration
config.ini                 Default settings
src/BuildTool.cs           Build and dependency setup
src/pc/                    Windows server (C#)
src/tv/                    Android TV app (Java)
docs/README.zh-Hant.md      Detailed Traditional Chinese guide
```

## Limitations

Windows sender only; one active TV connection; hardware-dependent performance. Protected video and the Windows secure desktop may not be capturable. This public source package has not been independently tested on physical Windows and Android TV devices during its preparation.

## License

[MIT](LICENSE). Third-party build dependencies have their own licenses and are downloaded separately.

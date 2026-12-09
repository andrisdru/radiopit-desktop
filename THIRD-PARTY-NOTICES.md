# Third-party notices

RadioPit Desktop is licensed under the GNU General Public License v3.0 ([LICENSE](LICENSE)).
It includes the third-party components below. Full licence texts are in [licenses/](licenses/).

## FFmpeg — GPL-3.0

Audio demuxing and decoding. Binary releases ship these FFmpeg 7.1 shared libraries:
`avformat-61.dll`, `avcodec-61.dll`, `swresample-5.dll`, `avutil-59.dll`.

- Copyright © the FFmpeg developers — https://ffmpeg.org
- Licence: GPL-3.0 (built with `--enable-gpl --enable-version3`; no non-free parts), see [LICENSE](LICENSE)
- Delivered through the NuGet package `Sdcb.FFmpeg.runtime.windows-x64` 7.1.0
  (https://github.com/sdcb/FFmpeg.AutoGen)
- Build: `n7.1-58-g10aaf84f85-20241215`, a BtbN FFmpeg-Builds `win64-gpl-shared` build
  (identified from the configuration string embedded in the DLLs)

**Corresponding source**

- FFmpeg: commit `10aaf84f855dbcedb8ee2e3fce307e9b98320946` (58 commits after tag `n7.1`) of
  https://git.ffmpeg.org/ffmpeg.git (mirror: https://github.com/FFmpeg/FFmpeg/commit/10aaf84f855dbcedb8ee2e3fce307e9b98320946)
- Build scripts, including the versions of every library compiled in (x264, x265, libvpx, libopus,
  libmp3lame, libvorbis, …): https://github.com/BtbN/FFmpeg-Builds at commit
  `dc38e41621fd62eec41a467dad15462efdb0d516` (the last commit before that day's build; the build
  still contains libvvenc, which the next commit disabled)

Copies of both are attached to every release, next to the installer:
`ffmpeg-source-n7.1-58-g10aaf84f85.tar.gz` and `ffmpeg-build-scripts-dc38e41621fd.tar.gz`
(produced by `build/pack.ps1`, which checks that they match the shipped DLLs).

## Sdcb.FFmpeg — LGPL-3.0

.NET bindings for FFmpeg (`Sdcb.FFmpeg.dll`), shipped as a separate, replaceable DLL.

- Copyright © sdcb — https://github.com/sdcb/FFmpeg.AutoGen
- Licence: [licenses/LGPL-3.0.txt](licenses/LGPL-3.0.txt) (together with the GPL-3.0 in [LICENSE](LICENSE))

## Material Design Icons — Apache-2.0

The vector icons (path data in `src/RadioPit.Desktop/App.axaml`).

- Copyright © Pictogrammers / Google LLC — https://pictogrammers.com/library/mdi/
- Licence: [licenses/Apache-2.0.txt](licenses/Apache-2.0.txt)

## Inter font — SIL Open Font License 1.1

Embedded through `Avalonia.Fonts.Inter`.

- Copyright © 2016 The Inter Project Authors — https://github.com/rsms/inter
- Licence: [licenses/Inter-OFL-1.1.txt](licenses/Inter-OFL-1.1.txt)

## ANGLE — BSD-3-Clause

OpenGL ES on Direct3D, used by Avalonia's renderer (`av_libglesv2.dll`).

- Copyright © 2018 The ANGLE Project Authors
- Licence: [licenses/ANGLE-BSD-3-Clause.txt](licenses/ANGLE-BSD-3-Clause.txt)

## Protocol Buffers (Google.Protobuf, used by the Chromecast support) — BSD-3-Clause

- https://github.com/protocolbuffers/protobuf
- Copyright 2008 Google Inc. All rights reserved.
- Licence: [licenses/Protobuf-BSD-3-Clause.txt](licenses/Protobuf-BSD-3-Clause.txt)

## MIT-licensed components

Licence text: [licenses/MIT.txt](licenses/MIT.txt).

| Component | Copyright |
|---|---|
| Avalonia (UI framework, incl. Avalonia.Skia, Avalonia.Win32, Fluent2 theme) — https://avaloniaui.net | © 2013-2026 The AvaloniaUI Project |
| SkiaSharp, HarfBuzzSharp — https://github.com/mono/SkiaSharp | © Microsoft Corporation |
| CommunityToolkit.Mvvm — https://github.com/CommunityToolkit/dotnet | © .NET Foundation and Contributors |
| NAudio.Core, NAudio.Wasapi — https://github.com/naudio/NAudio | © Mark Heath |
| Velopack (installer and updater) — https://github.com/velopack/velopack | © Velopack Ltd. |
| Sharpcaster (Chromecast client) — https://github.com/Tapanila/SharpCaster | © Tapani Laakso and contributors |
| Zeroconf (mDNS discovery) — https://github.com/novotnyllc/Zeroconf | © Claire Novotny |
| System.Reactive — https://github.com/dotnet/reactive | © .NET Foundation and Contributors |
| Microsoft.Extensions.DependencyInjection / Logging — https://github.com/dotnet/runtime | © .NET Foundation and Contributors |
| MicroCom.Runtime | © 2021 Nikita Tsukanov |
| Tmds.DBus.Protocol | © Tom Deseyn |
| .NET runtime and libraries (self-contained releases), System.Security.Cryptography.ProtectedData — https://github.com/dotnet/runtime | © .NET Foundation and Contributors / Microsoft Corporation |

SkiaSharp's and HarfBuzzSharp's native libraries contain Skia (BSD-3-Clause, © Google LLC) and
HarfBuzz (MIT-style "Old MIT" licence, © the HarfBuzz authors).

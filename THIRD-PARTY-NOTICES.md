# Third-party notices

CastScreen is licensed under the GNU General Public License v3.0 or later (see [LICENSE](LICENSE)).
It includes or uses the following third-party software.

## Included source code

### playfair
- Project: https://github.com/EstebanKubata/playfair
- License: GPL-3.0
- Used for: the FairPlay (SAP) key-decryption algorithm used by AirPlay mirroring.
  The code in `src/CastScreen/AirPlay/FairPlay/` (including the lookup tables in `Tables/`) is derived from it
  via airplayreceiver (below). Because of this, CastScreen as a whole is distributed under GPL-3.0.

### airplayreceiver
- Project: https://github.com/SteeBono/airplayreceiver
- License: MIT, Copyright (c) 2020 Stefano Bono
- Used for: the C# port of the FairPlay code in `src/CastScreen/AirPlay/FairPlay/`, adapted to this project.

```
MIT License

Copyright (c) 2020 Stefano Bono

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Libraries (NuGet packages)

| Package | Version | License | Source |
|---|---|---|---|
| LibVLCSharp, LibVLCSharp.WPF | 3.10.2 | LGPL-2.1-or-later | https://code.videolan.org/videolan/LibVLCSharp |
| VideoLAN.LibVLC.Windows (libvlc, the VLC engine; shipped in the `libvlc\` folder) | 3.0.24 | LGPL-2.1-or-later (some plugins GPL-2.0-or-later) | https://www.videolan.org/vlc/download-sources.html |
| BouncyCastle.Cryptography | 2.7.0 | MIT (Bouncy Castle License) | https://github.com/bcgit/bc-csharp |

## Protocol references

The AirPlay protocol handling was written for this project, using the open-source receivers
[UxPlay](https://github.com/FDH2/UxPlay) (GPL-3.0), [RPiPlay](https://github.com/FD-/RPiPlay) (GPL-3.0) and
airplayreceiver as references for how the protocol works.

## Trademarks

AirPlay, iPhone, iPad and Mac are trademarks of Apple Inc. Miracast is a trademark of the Wi-Fi Alliance.
DLNA is a trademark of the Digital Living Network Alliance. CastScreen is an independent project and is not
affiliated with, endorsed by or sponsored by any of them.

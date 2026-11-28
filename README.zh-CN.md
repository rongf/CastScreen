# CastScreen 投屏接收器（Windows）

[English](README.md) | **简体中文**

把 Windows 电脑变成投屏接收端：iPhone / iPad / Mac、安卓手机、各类视频 App、Windows 电脑都可以投到这台电脑上。
界面简单，支持窗口 / 全屏、指定显示器、画面裁剪、大字模式和 10 种界面语言。

| 协议 | 谁能投过来 | 实现方式 |
|---|---|---|
| **AirPlay** | iPhone / iPad / Mac 的“屏幕镜像”和音频 | 自己实现（C#）：mDNS 广播、配对、FairPlay、解密，画面 / 声音交给 VLC 播放。不需要安装 Bonjour 等任何其它软件 |
| **DLNA** | B 站、优酷、腾讯视频、爱奇艺、芒果 TV、网易云音乐、QQ 音乐等 App 的“投屏 / TV”按钮 | 自己实现的 DLNA 渲染器（SSDP + UPnP AVTransport / RenderingControl / ConnectionManager + 事件订阅），VLC 播放 |
| **Miracast** | Windows 电脑 `Win + K`、安卓“无线投屏 / 屏幕镜像” | 调用 Windows 自带的“无线显示器”（Miracast 依赖 Wi-Fi Direct 驱动，只能用系统实现） |
| Google Cast（Chromecast） | — | ❌ 不支持：接收端需要 Google 认证的设备证书 |

---

## 下载

从 [Releases](https://github.com/rongf/CastScreen/releases) 下载最新的 zip，解压整个 `CastScreen` 文件夹，运行 `CastScreen.exe`
（需要 [.NET 10 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)，见下文）。

如果 Windows 提示 **“Windows 已保护你的电脑”**，点 **更多信息 → 仍要运行**。目前发布的版本还没有代码签名，所以 SmartScreen 会提示；见[代码签名策略](#代码签名策略code-signing-policy)。

## 运行需要什么

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11，**64 位**（x64） |
| 运行库 | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（x64）。用“自包含”方式发布的版本不需要安装（见下文） |
| 播放组件 | 不用装：VLC 运行库（libvlc，约 108 MB）已随程序一起放在 `libvlc\` 目录 |
| 网络 | 手机和电脑在**同一个局域网**（同一个 Wi-Fi / 路由器）。路由器的“访客网络”“AP 隔离”会导致搜不到 |
| 防火墙 | 首次启动时 Windows 防火墙会弹窗，勾选**专用网络**并允许。用到的端口：AirPlay TCP 7000 等、mDNS UDP 5353、DLNA TCP 49152（被占用时自动换）、SSDP UDP 1900 |
| Miracast（可选） | 无线网卡支持 Miracast（Wi-Fi Direct；没有无线网卡的台式机不能用），并安装 Windows 可选功能“无线显示器”（设置 → 系统 → 可选功能；界面里有快捷按钮） |
| 显卡（建议） | 支持 H.264 硬件解码的显卡（近几年的核显都可以），4K / 60 帧时更省 CPU |

运行：双击 `CastScreen.exe`。配置和日志保存在 `%AppData%\CastScreen\`（`settings.json`、`crop.json`、`castscreen.log`）。

---

## 开发需要什么

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11 x64（WPF 只能在 Windows 上构建运行） |
| SDK | [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（开发时用的是 10.0.204） |
| IDE（任选） | 支持 .NET 10 的 Visual Studio（勾选“.NET 桌面开发”工作负载）、JetBrains Rider，或 VS Code + C# Dev Kit。也可以只用命令行 |
| NuGet 包 | 构建时自动还原：`LibVLCSharp.WPF` 3.10.2、`VideoLAN.LibVLC.Windows` 3.0.24（VLC 运行库，只打包 x64）、`BouncyCastle.Cryptography` 2.7.0（Ed25519 / X25519 / AES） |
| 网络 | 第一次构建需要能访问 nuget.org 下载上述包 |
| Python（可选） | 只有重新生成程序图标时需要：Python 3 + Pillow（`pip install pillow`），运行 `python tools/make-icon.py` |
| 测试设备（建议） | iPhone / iPad（AirPlay）、安卓手机或带投屏按钮的视频 App（DLNA），与开发机在同一局域网 |

### 构建和运行

```powershell
# 调试运行
dotnet run --project src\CastScreen

# 发布（需要目标电脑装 .NET 10 Desktop Runtime；约 114 MB，大部分是 VLC）
dotnet publish src\CastScreen -c Release -r win-x64 --self-contained false -o dist

# 发布成自包含版本（目标电脑什么都不用装，但体积更大）
dotnet publish src\CastScreen -c Release -r win-x64 --self-contained true -o dist-standalone
```

发布后把整个 `dist` 目录拷给别人即可（不能只拷 exe）。程序是单实例的：已在运行时再启动会提示。

### 开发提示

- 新增界面文字：在 `src/CastScreen/Localization/` 下**每个** `Strings.*.xaml` 里加同一个键；XAML 用 `{DynamicResource 键}`，代码用 `Loc.T("键")` / `Loc.F("键", 参数)`。
- 新增语言：复制 `Strings.en.xaml` 为 `Strings.<代码>.xaml` 并翻译，在 `Loc.cs` 的 `Languages` 里登记（按语言自己的名称排序），必要时在 `Loc.Map` 里加系统语言映射。
- 播放用 LibVLC：AirPlay 视频封装成实时 MPEG-TS、音频封装成实时 MKV 喂给 VLC（`TsLiveWriter` / `MkvLiveWriter`）。VLC 报告的画面尺寸在旋转后会滞后，AirPlay 以发送端报告的尺寸为准。
- 裁剪用 VLC 的“左+上+右+下”裁边格式；“宽x高+X+Y”格式在竖屏画面上会被 VLC 3 算错比例。
- 运行日志（界面右上角“日志”，或 `%AppData%\CastScreen\castscreen.log`）记录了协议握手、画面尺寸、裁剪等关键信息，排查问题先看它。

---

## 简单使用说明

1. **打开程序**，在上方选一种投屏方式，状态显示“● 运行中”即可：
   - 苹果设备选 **AirPlay**，安卓 / 视频 App 选 **DLNA**，Windows 电脑或安卓“无线投屏”选 **Miracast**。
2. **在手机上投屏**，选择界面上显示的设备名称：
   - **iPhone / iPad**：从屏幕右上角下拉打开控制中心 → **屏幕镜像** → 选设备名。
   - **视频 App**（B 站、优酷、腾讯视频等）：播放页点 **投屏 / TV** 图标 → 选设备名。
   - **Miracast**：另一台 Windows 电脑按 **Win + K**，或安卓打开“无线投屏”→ 选这台电脑。
3. **看投屏**：画面自动弹出。移动鼠标出现控制条：🔊 静音 / 音量、⛶ 全屏、✂ 裁剪、✕ 停止。
   **双击画面**切换全屏，**Esc** 退出全屏。
4. **不想看到某块区域**（比如 App 底部按钮）：按 **C**，拖白框选要保留的部分，点“完成”。下次自动套用。
5. **字太小**：点右上角 **Aa 大字**。**换语言**：右上角下拉框。**有问题**：点“帮助”或“日志”。

搜不到设备时：确认手机和电脑连的是**同一个 Wi-Fi**，并在 Windows 防火墙弹窗里允许 **专用网络**。

> 设置改了立即生效，不用保存。画面不够清晰时，把 AirPlay“分辨率”调到 2560×1440 或 3840×2160。

## 项目结构

```
src/CastScreen/
  App.xaml(.cs)              启动、单实例、语言加载
  MainWindow.xaml(.cs)       设置界面
  HelpWindow / LogWindow     帮助窗口、日志窗口
  Localization/              10 种语言的文字资源（Strings.<代码>.xaml）和 Loc.cs
  Assets/                    程序图标
  Core/                      配置（AppSettings）、日志、显示器枚举、托盘图标、大字模式（UiScale）
  Player/                    播放窗口（控制条、窗口 / 全屏、裁剪编辑）、裁剪预设（CropStore）、LibVLC
  Dlna/                      DLNA 渲染器：SSDP 发现、HTTP 服务、SOAP 控制、GENA 事件
  AirPlay/Native/            AirPlay：mDNS、RTSP、配对、镜像 / 音频接收、TS / MKV 实时封装、播放
  AirPlay/FairPlay/          FairPlay 密钥解密
  Miracast/                  系统“无线显示器”的打开 / 关闭
tools/make-icon.py           生成程序图标（Python + Pillow）
dist/                        发布输出
```

## 已知限制

- AirPlay：不支持连接密码（PIN）、FairPlay v2（部分 macOS 发送端）、H.265，以及只推送视频链接的 AirPlay 视频模式（会改走屏幕镜像）。
- 部分视频 App 的投屏地址带防盗链 / 加密（如部分会员内容），只有官方电视端能播放。
- 同一时间只运行一种投屏方式，每种只播放一路；新的投屏会替换当前播放。
- Miracast 的画面显示在系统“无线显示器”窗口里，本程序的播放窗口、裁剪对它无效（全屏用 `Win + Shift + Enter`）。
- 界面翻译（除简体中文、英文外）未经母语者审校。欢迎提交改进。

## 参与贡献

欢迎报告问题、改进翻译和提交代码：见 [CONTRIBUTING.md](CONTRIBUTING.md)。
使用疑问请到 [Discussions](https://github.com/rongf/CastScreen/discussions)；安全问题请私下报告（见 [SECURITY.md](SECURITY.md)）。本项目遵守[行为准则](CODE_OF_CONDUCT.md)。

## 代码签名策略（Code signing policy）

发布版本由本仓库的 [GitHub Actions](.github/workflows/release.yml) 构建，不在个人电脑上构建或签名。
正在申请 SignPath Foundation 的免费签名（审核中），在此之前发布的版本没有签名。
通过后：Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- 提交者和审核者：[rongf](https://github.com/rongf)
- 签名批准者：[rongf](https://github.com/rongf)

其他人的修改只能通过经过审核的 pull request 合并，每次签名发布都需要人工批准。只签名 CastScreen 自己的文件（`CastScreen.exe`、`CastScreen.dll`），第三方库保持原样。

**隐私：** 除非用户或安装、运行本程序的人明确要求，本程序不会向其它联网系统传送任何信息。
CastScreen 只应答局域网里向它投屏的设备，也只播放这些设备发来的地址。

## 许可

CastScreen 是自由软件，采用 [GNU 通用公共许可证 v3.0 或更高版本](LICENSE)（GPL-3.0-or-later）。
可以自由使用、修改和再分发；如果分发（无论是否修改），必须以同样的许可提供源代码。

采用 GPL 是因为 `AirPlay/FairPlay/` 下的 FairPlay 代码源自 [playfair](https://github.com/EstebanKubata/playfair)（GPL-3.0），
经由 [airplayreceiver](https://github.com/SteeBono/airplayreceiver)（MIT）的 C# 移植。
全部第三方组件及其许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)（VLC / LibVLCSharp：LGPL-2.1+，BouncyCastle：MIT）。

## 致谢

感谢开源 AirPlay 接收端 [UxPlay](https://github.com/FDH2/UxPlay)、[RPiPlay](https://github.com/FD-/RPiPlay)、
[airplayreceiver](https://github.com/SteeBono/airplayreceiver)（协议实现参考），以及负责播放的 [VLC](https://www.videolan.org/)。

## 免责声明

CastScreen 是独立开发的 AirPlay 兼容接收端，与 Apple Inc. 没有任何关联，也未获其认可或赞助。
AirPlay、iPhone、iPad、Mac 是 Apple Inc. 的商标；Miracast 是 Wi-Fi Alliance 的商标；DLNA 是 Digital Living Network Alliance 的商标。

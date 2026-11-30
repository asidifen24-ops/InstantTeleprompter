# 即时提词 · InstantTeleprompter

面向短视频口播、人物采访和商业拍摄的双窗口提词与视频监看工具。编导在主窗口实时改稿，出镜者在独立无边框窗口看词。两个窗口共享文稿和阅读位置，提词窗口可拖到系统识别的外接显示器。

InstantTeleprompter is a native dual-window desktop teleprompter with live video monitoring and offline speech following.

## 下载 v0.0.1

| 平台 | 下载 | 系统要求 |
| --- | --- | --- |
| macOS | [Universal DMG](https://github.com/asidifen24-ops/InstantTeleprompter/releases/download/v0.0.1/InstantTeleprompter-v0.0.1-macOS-universal.dmg) | macOS 14 或更新版本，Apple Silicon 或 Intel |
| Windows | [x64 单文件 EXE](https://github.com/asidifen24-ops/InstantTeleprompter/releases/download/v0.0.1/InstantTeleprompter-v0.0.1-Windows-x64.exe) | Windows 11 x64，自带 .NET 桌面运行时 |

安装包和校验值见[发行页](https://github.com/asidifen24-ops/InstantTeleprompter/releases/tag/v0.0.1)。macOS 挂载 DMG 后，把「即时提词」拖到「应用程序」。Windows 下载 EXE 后直接双击运行。

## 功能

- 编辑与独立提词窗口实时同步。支持手动定位、匀速滚动、镜像、播放暂停及外接显示器。
- 支持普通话、粤语和英语智能跟读。首次在应用中下载相应模型，安装完成后可离线使用。
- 支持系统识别的摄像头、兼容采集卡、应用窗口和显示器。可单独监看、半透明提词叠加或分屏。具体设备兼容性随系统和驱动变化。
- 文稿、设置及已下载的模型保存在本机。详见[隐私说明](PRIVACY.md)。

## 常见问题

- **可以使用 iPad 扩屏吗？** Mac 可用系统支持的随航配置。Windows 使用系统识别的扩屏方案。软件在扩展显示器出现后提供独立提词窗口。
- **为什么会有系统提示？** macOS 应用为 ad hoc 签名且未经 Apple 公证。Windows EXE 未加 Authenticode 签名。系统或组织的安全策略可能拦截运行。
- **为何没有画面或跟读？** 按系统提示允许所选采集来源，检查设备是否被占用。离线跟读需先完成模型下载。部分受保护或硬件加速的应用窗口可能无法采集。

参阅[版本记录](CHANGELOG.md)、[第三方声明](THIRD_PARTY_NOTICES.md)或[反馈问题](SUPPORT.md)。iOS、iPadOS、Android、HarmonyOS 属于后续计划。

## 构建 Windows 源码

使用 .NET SDK 10.0.404，在仓库根目录运行以下命令。

```powershell
dotnet run --project SessionChecks.csproj -c Release
dotnet restore InstantTeleprompter.csproj --locked-mode -r win-x64
dotnet publish InstantTeleprompter.csproj -c Release -r win-x64 --no-restore -o publish
```

本仓库的 Windows 源码沿用 [MIT 许可证](LICENSE)。两端发行包包含各自的第三方许可证。

# 即时提词 · InstantTeleprompter for Windows

适用于 Windows 11 x64 的双窗口提词工具。主窗口用于编辑文稿和控制进度，独立无边框窗口可移到 Windows 识别的扩展屏。点击文字可将所在行对齐阅读基准线，手动滚动或点击时可以接管提词。

## 下载

打开本仓库的 **Releases**，下载 V0.4.0 的 Windows x64 单文件 EXE 并双击运行。应用自带 .NET 桌面运行时。语音模型通过应用单独下载安装，首次下载需要联网。

## Windows V0.4

- 手动、匀速和智能跟读共用阅读位置。提供三语自动、普通话、粤语和英语模式。普通话与粤语采用各自的文稿匹配规则，英语使用专用模型。
- 选择 Windows 识别的摄像头、应用窗口或显示器，在独立窗口中显示监看、视频叠字、分屏或桌面透明叠字。支持视频旋转、镜像、构图线和安全框。
- 文稿与设置保存在当前用户的 `%LOCALAPPDATA%\InstantTeleprompter`。麦克风录音、识别文本和采集画面均不上传。Windows 负责扩展屏连接。

Windows 真机的麦克风、摄像头、受保护窗口、显卡驱动及 Windows 扩展至 iPad 的组合需分别实测。窗口捕获使用 Windows 桌面图形接口，部分硬件加速窗口可能呈现黑屏。离线跟读表现随语速、口音及收音条件变化。

## 从源码构建

需要 .NET SDK 10.0 和 Windows 桌面工具链。在本仓库根目录运行：

```powershell
dotnet run --project SessionChecks.csproj -c Release
dotnet restore InstantTeleprompter.csproj --locked-mode -r win-x64
dotnet publish InstantTeleprompter.csproj -c Release -r win-x64 --no-restore -o publish
```

Windows 源码按 [MIT License](LICENSE) 公开。各依赖和独立模型的许可见 [THIRDPARTY-NOTICE.txt](THIRDPARTY-NOTICE.txt)。

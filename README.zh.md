# SysPulse

[Русский](README.md) · [English](README.en.md) · [简体中文](README.zh.md)

**本地 Windows 系统监控小部件与统一控制中心。** SysPulse 不向游戏注入 DLL，可置顶显示、支持多显示器；读取 NVIDIA/AMD/Intel 显卡、处理器、内存、磁盘、PresentMon 帧率与帧时间、无线 HID 设备电量，并提供显卡风扇控制、多种主题、游戏配置及可选的历史记录与报告。

> **反作弊提示：** SysPulse 不注入游戏进程。FPS/帧时间来自 Windows ETW 和 Intel PresentMon，硬件访问通过 LibreHardwareMonitor/PawnIO。这样可降低冲突风险，但不能保证所有反作弊系统都兼容；是否允许相关驱动由各游戏厂商决定。

## SysPulse 3.1.5

- **风扇曲线与所选模式一致：** 静音和游戏模式显示并实际使用同一条曲线；最大为 100% 直线；手动为滑块百分比的水平线并随滑块实时更新。仅“自定义曲线”可用鼠标编辑，其余预设和自动模式为只读预览，点击图表不会改动已保存的控制点。
- **“恢复自动”会真正重置曲线：** 恢复初始五点模板（35 °C → 25%，50 °C → 42%，65 °C → 64%，75 °C → 84%，83 °C → 100%）并保存重置结果，重启后旧的自定义曲线不会恢复。
- **紧凑条保留 HID 电量和全部三个按钮：** 宽度不足时先隐藏附加温度，再平滑缩放；优先显示鼠标电量，键盘、耳机和手柄在空间允许时轮换显示。展开视图箭头向上表示收起，紧凑条箭头向下表示展开；两种模式下都能打开控制中心。
- **验证：** 559/559 项功能测试通过，并检查了 340–660 × 40–60 DIP 的紧凑条渲染、折叠/展开、控制中心和隐藏/恢复流程。
### SysPulse 3.1.2 新功能

- **Attack Shark X11 / X6 电量：** 新增只读后台 HID 监听，支持 2.4 GHz 接收器（`1D57:FA60`）和 USB 有线模式（`1D57:FA55`）。解析鼠标原生五字节电量事件，区分放电、充电中、已充满；鼠标休眠时保留最后一次有效读数，不会向设备写入厂商命令。
- **紧凑条中的控制中心按钮：** 四宫格按钮现在也显示在紧凑标题栏中，在 340×40 DIP 的最小尺寸下仍能同时显示 FPS、GPU、CPU 和 HID 电量。
- **3.1.1 重点回顾：** 修复小组件标题重叠与统一品牌名、Aurora 统一设置界面、土豆模式、游戏会话过滤，以及手机面板的局域网防火墙规则。

## SysPulse 3.1 功能

- **“土豆模式”**：在“快速设置”中一键切换的轻量配置，保留游戏帧率、处理器和显卡的负载与温度，停止轮询内存、磁盘、网络和进程；关闭后自动恢复原有指标配置。
- **展开模式标题栏中的控制中心按钮**：一键打开控制中心，紧凑模式保持不变。
- **完全自绘的控制中心窗口**：使用自己的可拖动标题栏、最小化、最大化和关闭按钮，取代 Windows 默认窗口边框。
- **一体化原生控制中心**：概览、图表与历史、进程、游戏会话与报告、显卡/硬件风扇及自动安全回落、HID 电量、Web 面板与配置、完整设置都在一个窗口内。
- **10 种界面语言**、6 种纵向主题和 6 种横向主题；窗口尺寸变化时自适应布局；支持多设备 HID 电量图标和驱动支持时的 GPU Hotspot 温度。
- **默认注重隐私**：历史、Ping、通知、Web 服务和游戏配置均需手动开启并在本地运行；无广告、无遥测。

## 系统要求与快速开始

- Windows 10/11 x64。从 [Releases](https://github.com/Volmemarus362/SysPulse/releases) 下载 `SysPulse-Setup-<version>.exe` 或 `SysPulse-<version>-win-x64.zip`，并对照 `SHA256SUMS.txt` 校验 SHA-256。
- 便携版：完整解压压缩包后运行 `SysPulse.exe`。项目没有 Authenticode 商业签名，Windows SmartScreen 可能提示风险；请先核对校验和与源码再选择允许运行。
- 处理器/主板/SSD 温度及 FPS 需要传感器助手，按提示启动即可。基础的 CPU 占用、内存、显卡占用和普通磁盘活动无需管理员权限。

## 从源码构建

```powershell
git clone https://github.com/Volmemarus362/SysPulse.git
cd SysPulse
dotnet build .\SysPulse.csproj -c Release
dotnet run --project .\SysPulse.csproj -c Release
powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\package-release.ps1
```

打包脚本将自包含的 `win-x64` 版本发布到 `publish\`，在 `dist\` 生成压缩包与校验和；若系统有 ISCC，还会生成 Inno Setup 安装程序。`publish\`、`dist\`、`bin\`、`obj\`、`.uitest\` 不提交到 Git。

## 安全、更新与隐私

- 可选更新检查仅读取公开的 GitHub Releases；只有发现正式安装包且 SHA-256 匹配时才安装。未签名程序仍可能触发 SmartScreen，SysPulse 不会绕过 Windows 安全警告。
- 风扇控制使用 NVIDIA NVML 或 LibreHardwareMonitor 支持的控制器；退出、失去控制或温度过高时恢复固件自动模式。主板/CPU 风扇取决于检测到的控制器，部分硬件可能不支持。
- 详见 [SECURITY.md](SECURITY.md)、[PRIVACY.md](PRIVACY.md)、[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。第三方组件包括 .NET、LibreHardwareMonitor、PresentMon、PawnIO，遵循各自许可证。

[MIT 许可证](LICENSE) · [更新日志](CHANGELOG.md) · [发布说明](RELEASE_NOTES.md)

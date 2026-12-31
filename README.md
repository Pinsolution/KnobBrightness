# KnobBrightness — 键盘旋钮控制外接显示器亮度（Win11 原生风格）

一个约 **23 KB、零第三方依赖** 的 Windows 11 轻量级托盘小工具：让机械键盘的音量旋钮支持 **按住 `左 Alt` + 拧旋钮** 直接调节台式机外接显示器的硬件亮度（DDC/CI），并弹出 1:1 复刻 Windows 11 原生音量条风格的亮度 OSD。

> [!WARNING]
> **非通用软件声明（请先看硬件型号）**
>
> 本项目是针对作者本机硬件组合定制开发并实测通过的个人工具，**不保证适配所有显示器、键盘或系统版本**：
> - **实测显示器**：`KTC 27M1 Pro`（需显示器 OSD 开启并支持标准 Windows **DDC/CI** 协议）
> - **实测键盘**：`LEOBOG` 旋钮键盘（USB `VID_258A&PID_010C`，配套驱动 `LEOBOG ONE`，旋钮处于默认**多媒体办公模式**）
> - **实测系统**：Windows 11（2560×1440 @ 125% DPI，浅色主题下已与原生音量弹窗像素级对齐）
>
> 如果你的显示器不支持 DDC/CI、键盘旋钮不是通过标准 HID 音量键码（`VK_VOLUME_UP` / `VK_VOLUME_DOWN`）上报，或者系统缩放比例不同，**强烈建议使用下方提供的「AI 一键复刻提示词」让你的本地 AI 为你量身定制！**

---

## 功能特性

- **无感接管，保留原功能**：
  - 默认模式：**按住 `左 Alt` + 拧旋钮** 调节显示器硬件亮度；平时直接拧旋钮调音量、按旋钮静音全部照旧。
  - 右键托盘菜单可切换为 **「单击旋钮切换 音量/亮度模式（`Alt + 单击` 仍可静音）」**。
- **1:1 Windows 11 原生风格 OSD**：
  - 开启 Per-Monitor DPI V2 感知，高分屏下文字与图标完全锐利无模糊。
  - 使用 DWM 原生圆角与阴影，自动跟随系统浅色/深色主题与 Windows 强调色（`AccentPalette`），尺寸和位置对齐系统原生音量弹窗。
- **零卡顿异步 DDC/CI 引擎**：
  - 低级键盘钩子回调 `< 0.1ms` 立即返回，DDC/CI 硬件写入交由后台工作线程自动合并，快速狂拧旋钮也不会卡顿或掉钩子。
- **极简托盘菜单**：
  - 快捷亮度预设（15% / 30% / 50% / 75% / 100%）、每格步长设置（2% / 5% / 10%）、一键「开机自动启动」。

---

## 本地编译与运行

无需安装 Visual Studio 或 .NET SDK，直接用 Windows 自带的 `.NET Framework 4.x` 编译器即可 1 秒编译：

1. 下载本仓库，双击运行 [`build.bat`](./build.bat)（会生成 `KnobBrightness.exe`）。
2. 双击运行 `KnobBrightness.exe`，任务栏右下角会出现托盘图标。
3. 右键托盘图标可勾选 **「开机自动启动」**。

---

## 给其他用户：让你的 AI 帮你定制专属版本（提示词）

如果你的显示器、键盘型号或系统环境和我不一样，直接把下面这段提示词复制发给你的本地 AI 编程助手（如 Antigravity、Claude Code、Cursor、Codex 等），它会自动检测你的硬件并为你生成完全适配你电脑的版本：

```markdown
我想在我的 Windows 电脑上做一个极简、零外部依赖的本地常驻托盘小工具，让我机械键盘的旋钮可以控制我的外接显示器硬件亮度。请按以下步骤帮我检测硬件、开发并验证：

1. **先检测我的本机硬件环境**：
   - 查询我当前连接的外接显示器型号，并用 C#/PowerShell 实测 Windows `dxva2.dll` 的 `GetMonitorBrightness` / `SetMonitorBrightness`（DDC/CI）读写是否畅通（测完恢复原亮度）。
   - 查询我的键盘 HID/USB 设备与配套驱动，确认旋钮在多媒体模式下是否发送标准 `VK_VOLUME_UP` / `VK_VOLUME_DOWN` / `VK_VOLUME_MUTE` 键码。

2. **开发要求（使用 Windows 自带 `csc.exe` 编译为单文件 C# WinForms `.exe`，零第三方依赖）**：
   - **默认交互**：按住 `左 Alt` + 拧旋钮调节外接显示器亮度，平时直接拧旋钮调音量、按旋钮静音全部照旧；并在松开 `左 Alt` 时屏蔽误触窗口菜单栏（MenuMaskKey）。
   - **关键防坑**：低级键盘钩子（`WH_KEYBOARD_LL`）**不要**过滤 `LLKHF_INJECTED`（Windows HID 消费者控制键有时会带此标记）；DDC/CI 硬件写入必须在独立后台线程中合并执行，绝不能在键盘钩子回调里同步调用 `SetMonitorBrightness`。
   - **托盘菜单**：支持切换交互模式（`左 Alt + 拧旋钮` / `单击旋钮切换 音量与亮度模式`）、快捷亮度预设、步长（2%/5%/10%）以及一键切换「开机自动启动」（写入 `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`）。
   - **1:1 复刻 Windows 11 原生音量条 OSD**：
     - 启用 `SetProcessDpiAwarenessContext(PER_MONITOR_AWARE_V2)` 保证高分屏锐利。
     - 使用 `DwmSetWindowAttribute` 开启原生圆角与边框，显示期间保持 `Opacity = 1.0`（避免半透明发灰），仅淡出时渐变。
     - 自动读取系统浅色/深色主题（`SystemUsesLightTheme`）和 WinUI 3 同款强调色（`HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Accent` 的 `AccentPalette[4]`/`[1]`）。
     - 单行紧凑布局：左侧 `Segoe Fluent Icons` 太阳图标 `\uE706` + 中间 4px 圆角进度条 + 右侧纯数字，大小与底部居中位置和我的系统原生音量条对齐。

3. **编译、独立启动并视觉验证**：
   - 编译为 `.exe` 后，通过独立于终端会话的方式（如 WMI `Win32_Process.Create`）拉起常驻进程，避免终端退出时被系统回收。
   - 截屏对比你做出的亮度条与系统原生音量条的尺寸、清晰度、配色和位置，确保视觉一致后再交付给我。
```

---

## License

MIT

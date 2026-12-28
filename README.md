# oi

轻量级、零依赖的 Windows 桌面 **Orca** 灵动岛 / 贴边状态栏小组件。  
A lightweight, zero-dependency Windows Dynamic Island & edge status bar for **Orca** (local & remote paired servers).

---

## 特性 / Features

* **原生单文件，极简零依赖**：基于 Windows 内置 `.NET Framework 4.8 WPF` 编译，单文件仅 ~100 KB，无需安装 Electron / .NET SDK / 第三方运行时。
* **本地 + 全部 Orca 远程服务器自动同步**：通过本机 `orca` CLI 自动发现所有已连接的远端环境（无需在每台服务器部署 Hook 或配 SSH 反向隧道），统一展示 **Antigravity / OMP / Claude Code / Codex** 等全部 Agent 会话。
* **自由拖拽 + 四边磁吸 + 多屏独立记忆**：
  * 鼠标左键按住拖拽可放屏幕任意位置；靠近左/右边缘自动磁吸为竖条，靠近顶部/任务栏自动磁吸为横条，保留你拖放的具体偏移位置。
  * 多显示器同步显示，且每块显示器独立记住自己的摆放位置。
* **丝滑交互与一键直达**：
  * 点击胶囊仅触发独立透明面板（纯 GPU 60fps 缩放淡入滑出，胶囊本身原地不动、绝不闪烁）。
  * 点击任意会话条目，后台先执行 `orca terminal switch --environment <env>` 切好目标远程标签页后再唤起 Orca 窗口，一步直达不闪旧页。
* **克制而显眼的视觉提醒**：
  * 实时展示 **待确认（琥珀）**、**运行中（绿）** 与 **最近 15 分钟内完成（天蓝）**。
  * 任务完成或需要确认时，胶囊亮色呼吸 + 贴边弹出可点击直达的醒目提示横幅（约 9–12 秒），搭配可静音的轻量双音提示铃。
* **4 档尺寸预设**：支持 **小 / 中（默认）/ 大 / 特大** 四档整体等比缩放，适配高分屏（2K / 4K）。

---

## 快捷键 / Shortcuts

| 操作 | 快捷键 / 手势 |
| :--- | :--- |
| 在鼠标所在显示器展开 / 收回面板 | `Ctrl + O + I` 或 `Ctrl + I + O`（同时按或按住 `Ctrl` 快速连按均可） |
| 收回面板 | `Backspace`（退格/返回键）、`Esc`、或鼠标侧边返回键 |
| 移动位置 | 鼠标左键按住胶囊拖动（> 5px 触发移动，靠近四边自动磁吸） |
| 展开面板 | 鼠标左键轻点胶囊 |
| 快捷菜单 | 鼠标右键点击胶囊或右下角系统托盘图标 |

---

## 环境要求 / Requirements

* Windows 10 / 11（系统自带 `.NET Framework 4.8`）
* 已安装并运行 [Orca](https://orca.dev/) 桌面客户端（需可调用 `orca` CLI）

---

## 快速构建与运行 / Build & Run

无需安装 Visual Studio 或 .NET SDK，在 PowerShell 中直接运行：

```powershell
git clone https://github.com/wasamtc/oi.git
cd oi
.\build.ps1
.\oi.exe
```

编译完成后会在项目根目录生成单文件 `oi.exe`：
* 运行配置文件自动保存在同目录 `settings.json`（绿色便携，不污染系统目录）。
* 右键系统托盘图标可一键勾选 **开机自动启动**、切换尺寸、静音或测试提醒效果。

---

## 目录结构 / Project Structure

```text
oi/
├── build.ps1                      # 使用 Windows 内置 csc.exe 一键编译 oi.exe
├── src/
│   ├── Program.cs                 # 应用入口、多屏管理、系统托盘与开机自启
│   ├── Models.cs                  # 数据模型、尺寸预设与 settings.json 持久化
│   ├── OrcaService.cs             # Orca 本地/远程轮询、状态变更检测与无闪跳转
│   ├── IslandWindow.cs            # 多屏胶囊/侧边栏、左键拖拽磁吸与提醒横幅
│   ├── PanelWindow.cs             # 独立 GPU 动画弹出面板
│   ├── GlobalHotkeyMonitor.cs     # 低开销全局快捷键（Ctrl+O+I / 返回键）
│   ├── SoundChime.cs              # 内存合成柔和双音提示铃（零外部音频文件）
│   └── Win32Native.cs             # Per-Monitor DPI、置顶不抢焦点与窗口唤起
└── .github/workflows/build.yml    # GitHub Actions 自动构建与 Release 发布
```

---

## License

[MIT](LICENSE)

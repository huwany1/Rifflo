# Rifflo

Rifflo 是 Windows 11 x64 上的透明歌曲悬浮窗。播放音乐时，歌名、歌手和跟随音乐变化的频谱会出现在桌面上。暂停约两秒后，悬浮窗自动收起，继续播放时再出现。

<img src="docs/images/overlay-preview.png" width="478" alt="Rifflo 外观预览，上方为白色方柱频谱，下方为歌名和歌手">

## 快速开始

1. 下载 Windows 11 x64 便携包。[下载 Rifflo 1.0.5 ZIP](https://github.com/huwany1/Rifflo/releases/download/v1.0.5/Rifflo-1.0.5-win-x64.zip)
2. 选择“解压到当前文件夹”，解压工具会自动创建 `Rifflo-1.0.5-win-x64` 文件夹。打开它，双击 `Rifflo.exe`，按 Windows 提示授予管理员权限。程序自带 .NET 桌面运行时，同目录的 `使用手册.txt` 介绍了常用操作。
3. 在播放器里播放一首歌，悬浮窗默认出现在主屏左下角。双击系统托盘里的 Rifflo 图标可打开设置，即使没有播放音乐，也能预览外观。

升级时，先通过托盘菜单退出旧版，再打开新目录里的 `Rifflo.exe`。新版本会继续使用原来的设置。

可下载 [SHA-256 校验文件](https://github.com/huwany1/Rifflo/releases/download/v1.0.5/Rifflo-1.0.5-win-x64.zip.sha256)，也可在 [GitHub Releases](https://github.com/huwany1/Rifflo/releases) 查看其他版本。

## 调整悬浮窗

| 想做什么 | 在哪里操作 |
| --- | --- |
| 移动和固定位置 | 拖动歌名或频谱，松手即保存。右键托盘图标，勾选**锁定位置并点击穿透**，鼠标即可操作下方窗口。 |
| 调整歌名和频谱的排列 | 在**设置 → 布局与文字**中选择上下或左右排列，也可交换歌名与频谱的顺序。长歌名支持**单向循环**和**左右往返**，短歌名保持静止。 |
| 只看歌名，或使用预制动画 | 在**设置 → 频谱**中关闭**显示频谱**即可只看歌曲信息。保留显示、关闭**采集实时频谱**则会使用预制动画。 |
| 修改外观和帧率 | 设置中可调字号、文字与频谱颜色、不透明度、柱数和灵敏度。托盘菜单的**悬浮窗动画帧率**可从默认的 30 帧切换到 60 帧。 |
| 临时隐藏或找回窗口 | 右键托盘图标选择**隐藏悬浮窗**或**恢复悬浮窗**。要重置位置，打开**设置 → 位置与播放器 → 回到左下角**。 |

## 播放器与频谱

Rifflo 从 Windows 系统媒体会话读取歌曲信息。播放器需要向系统提供歌名和播放状态。多个播放器同时播放时，可在**设置 → 位置与播放器 → 优先播放器**中指定来源。酷狗音乐支持自动识别，也支持自定义安装目录。

**有歌名，频谱却在重复同一段动画？** 打开设置，顶部会显示当前的采集状态。Rifflo 通过 WASAPI 采集选中播放器及其子进程的音频。采集暂时不可用，或多个活动媒体会话共享音频进程、无法区分来源时，会自动切换到预制动画，恢复后再切回实时频谱。浏览器的多个标签页也可能共用一个音频进程。同一进程里未登记媒体会话的标签页声音可能混入频谱。

## 在 OBS 中显示透明歌名和频谱

1. 双击 `Rifflo.exe`。从系统托盘打开 **Rifflo 设置**，勾选 **启用 OBS 浏览器源**，点击 **复制地址**。
2. 在 OBS Studio 的 **来源 → 添加 → 浏览器** 新建来源。保持 **本地文件** 关闭，把地址粘贴到 **URL**，设宽 **640**、高 **128**，确认后将它移到游戏或图片来源上方。保留浏览器源的默认透明 CSS。
3. 在播放器中播放音乐。OBS 会在游戏或图片上叠加歌名和频谱。连接在本机完成，音频沿用 OBS 原有来源。下次开播可以继续使用保存好的浏览器来源。

在 Rifflo 托盘菜单的 **悬浮窗动画帧率** 选择 30 或 60 帧。对应地，在 OBS 浏览器源属性中启用 **自定义帧率** 并填入同一值，在 **设置 → 视频** 也设为同一帧率。

| 现象 | 核对方法 |
| --- | --- |
| 画面空白 | 检查 Rifflo 中的 OBS 开关和状态，确认播放器正在播放，并检查 OBS 的来源可见性、URL 和图层顺序。若 Rifflo 提示端口占用，先关闭占用该端口的程序，再关闭并重新开启开关。 |
| 大小或清晰度不一致 | 核对浏览器源是 **640 × 128**，右键来源选择 **变换 → 重置变换**，再将它放到整数坐标，保持裁剪为 0、缩放和画布输出为 1:1。检查原尺寸输出截图。Windows 缩放 125% 时，桌面上的 100 DIP 对应 125 个物理像素，OBS 源帧仍按 96 DPI 生成。 |
| Rifflo 重启后仍空白 | 确认 Rifflo 中的 OBS 服务已启动。在原 OBS 浏览器源的属性里点击 **刷新当前页面缓存**，继续使用保存好的来源。 |

## 在抖音直播伴侣中显示歌名和频谱

1. 启动 Rifflo，在托盘菜单或设置中勾选**启用直播输出**。此开关默认关闭，并会记住上次选择。播放器尚未启动时，直播输出会显示「等待播放」。
2. 在直播伴侣中打开**添加素材 → 窗口捕获**，选择 **Rifflo 直播输出**，放在游戏或图片上方。已有旧版素材时，在原素材设置中改选窗口。直播输出画幅固定为 **640 × 128 像素**，首次改选后检查文字和频谱的位置与缩放。
3. 使用直播伴侣 13.3.5 时，关闭「兼容性捕获：可能采集到窗口附近画面」。本机实测，关闭该选项后透明底显示全黑。可在 Rifflo 的**直播输出底色**选**纯绿 #00FF00**，再在同一素材的**绿幕抠图**中选相同颜色。如果文字或频谱接近绿色，可把两边一起改为品红 `#FF00FF` 或蓝色 `#0000FF`。以预览中能同时看清直播背景、文字边缘和细谱柱为准。 [窗口捕获指南](https://streamingtool.douyin.com/docs/guide_window)

## 开发与测试

应用使用 C#、WPF 和 NAudio。[应用源码](src/Rifflo) · [测试项目](tests) · [桌面验证脚本](scripts)

如何按改动范围选择检查、记录验证结果和提交变更，见[贡献指南](CONTRIBUTING.md)。

### 从源码构建

在 Windows 11 x64 上，进入包含 `global.json` 的仓库根目录并打开 PowerShell。构建需要 **.NET SDK 10.0.404**，可用 `dotnet --version` 核对。

<details>
<summary>安装项目指定的 .NET SDK</summary>

以下命令把 SDK 安装到项目的 `.tools` 目录，并在当前 PowerShell 窗口中启用它。[微软安装脚本文档](https://learn.microsoft.com/zh-cn/dotnet/core/tools/dotnet-install-script)

```powershell
New-Item -ItemType Directory -Force .tools | Out-Null
Invoke-WebRequest 'https://dot.net/v1/dotnet-install.ps1' -OutFile '.tools\dotnet-install.ps1'
powershell -NoProfile -ExecutionPolicy Bypass -File '.tools\dotnet-install.ps1' -Version 10.0.404 -Architecture x64 -InstallDir '.tools\dotnet' -NoPath
$env:Path = "$PWD\.tools\dotnet;$env:Path"
$env:DOTNET_ROOT_X64 = "$PWD\.tools\dotnet"
dotnet --version
```

</details>

**构建应用。** 在同一个 PowerShell 窗口运行以下命令。

```powershell
$project = '.\src\Rifflo\Rifflo.csproj'
dotnet restore $project -r win-x64 -p:SelfContained=true --locked-mode
dotnet publish $project -c Release -r win-x64 --self-contained true --no-restore -o .\artifacts\publish\win-x64
```

完成后可运行 `artifacts\publish\win-x64\Rifflo.exe`。

### 运行检查

在仓库根目录运行以下检查，分别验证播放器选择与音频处理、媒体会话恢复、窗口定位、悬浮窗布局与滚动。

```powershell
dotnet restore .\tests\Rifflo.CoreChecks\Rifflo.CoreChecks.csproj --locked-mode
dotnet run --project .\tests\Rifflo.CoreChecks -c Release --no-restore
dotnet run --project .\tests\Rifflo.MediaChecks -c Release
dotnet run --project .\tests\Rifflo.PlacementChecks -c Release
dotnet run --project .\tests\Rifflo.OverlayChecks -c Release
```

已安装 Node.js 时，也可用 `node --test .\tests\ObsBrowserSourceChecks.mjs` 检查 OBS 浏览器源的离线页面重试。

<details>
<summary>桌面验收与诊断</summary>

完成上方构建后，可在 Windows 11 的交互式桌面中，以当前 Windows 用户的管理员权限打开 PowerShell 7.4 或更高版本，运行以下桌面验收。脚本使用独立配置并启动测试实例。测试会移动鼠标并创建同名直播输出，请在桌面空闲且直播伴侣没有使用 Rifflo 素材时运行。结果保存在 `artifacts/verification/broadcast/`。

```powershell
pwsh -NoProfile -File .\scripts\Verify-Rifflo.ps1 -Mode Broadcast -PublishDirectory .\artifacts\publish\win-x64
```

使用当前发布包运行其他桌面验收时，也应在同一个 Windows 用户的管理员 PowerShell 中启动测试实例。`-Mode Fixtures` 可在普通 PowerShell 中运行。它会启动两个测试播放器并通过当前默认音频设备播放测试音。

运行 `-Mode Edge` 或 `-Mode EdgeSharedTree` 时，退出码 `0` 表示通过，`1` 表示失败，`2` 表示实测环境未满足验收条件。证据目录中的 `environment-limit.json` 会记录缺少的条件。

验证真实酷狗前，先用普通权限打开酷狗并播放第一首测试歌曲。当前发布包的 `Start` 从同账号的管理员 PowerShell 运行，历史普通权限包的 `Start` 从普通 PowerShell 运行。

```powershell
.\scripts\Verify-Rifflo-KuGou.ps1 -Phase Start -PublishDirectory .\artifacts\publish\win-x64 -EvidenceDirectory .\artifacts\verification\kugou-run
```

后续各阶段沿用相同路径。用普通 PowerShell 运行 `Songs`。正常退出酷狗后运行 `Exited`，重新打开酷狗并播放后运行 `Restarted`，再运行 `Isolation`。`Finish` 会清理测试实例和临时文件。若当前发布包的测试实例仍在运行，请从同账号的管理员 PowerShell 运行 `Finish`。

日常设置保存在 `%LOCALAPPDATA%\Rifflo\settings.json`。测试时可通过以下环境变量指定独立的设置和诊断文件。

| 变量 | 用途 |
| --- | --- |
| `RIFFLO_SETTINGS_PATH` | 指向测试用设置文件。每个设置路径对应一个应用实例。 |
| `RIFFLO_DIAGNOSTICS` | 指定诊断快照文件，查看播放器来源、频谱模式和采集状态。 |
| `RIFFLO_EVENT_TRACE` | 指定 JSON Lines 事件追踪文件，记录媒体状态变化、音频采集和应用退出等事件。 |
| `RIFFLO_FRAME_TRACE` | 已启用诊断时设为 `1`，在快照中记录频谱和滚动文字的帧时间。 |

诊断路径与当前或默认设置路径冲突时，停用对应诊断输出。诊断快照和事件追踪共用路径时，优先保留快照。

</details>

## 许可证

Rifflo 采用 [GNU Affero General Public License v3.0 only](LICENSE)（`AGPL-3.0-only`）。

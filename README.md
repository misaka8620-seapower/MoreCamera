# More Camera

[English](#english) | [中文](#中文)

## English

A Sea Power AnchorChain mod providing camera views and direct-control features. This repository contains the source code of all 4 DLLs shipped in `StreamingAssets/More Camera/`.

| DLL | Source folder | Features |
|-----|---------------|----------|
| `MoreCameraMod.dll` | [`LockViewMod/`](LockViewMod/) | More Camera: locks the camera center onto any target (unit / missile) while the camera body follows another selected unit or keeps a manual offset; first-person / third-person / free camera, FOV control; management panel and configurable hotkeys; 3PAC compatible. |
| `DirectFlightMod.dll` | [`DirectFlight/`](DirectFlight/) | Direct flight control (fixed-wing): 0.7 s linear ramp axes, keyboard control, mouse auto-flight, HUD / RWR / PPI / optical and thermal cameras, etc. |
| `DirectGroundMod.dll` | [`DirectGround/`](DirectGround/) | Direct ground vehicle control: War Thunder-style WASD driving, AIM-driven turret, stabilized gun sight, laser rangefinding with mil adjustment, ammo switching, radar contacts, Z lock and missiles. Press F8 to take control, Ctrl+F9 for settings. |
| `AceCombatMod.dll` | [`AceCombat/`](AceCombat/) | Ace Combat extension: while Ace Mode is on, all aircraft get a max turn-rate multiplier, hit points (survive N hits) and a 15-second reload; per-unit BOSS maneuver settings can be saved. Requires DirectFlight. |

### Requirements

- A legitimate copy of [Sea Power](https://store.steampowered.com/app/1286220/)
- The BepInEx and Harmony that ship with the game (`BepInEx/core/0Harmony.dll`)
- [AnchorChain](https://steamcommunity.com/sharedfiles/filedetails/?id=3380210757) mod framework (Workshop id `3380210757`); the plugins are loaded through it
- Optional: [3PAC](https://steamcommunity.com/sharedfiles/filedetails/?id=3758683628) (More Camera's target-lock sync integrates with it and silently skips it when absent)

### Installation

Copy the compiled DLLs and the resource files in this repository to:

```
Sea Power_Data/StreamingAssets/More Camera/
```

That is:

- `MoreCameraMod.dll`, `DirectFlightMod.dll`, `DirectGroundMod.dll`, `AceCombatMod.dll`
- `_info.ini`
- `language_cn/`, `language_en/`
- `lockview.cfg`, `directflight.cfg`, `directground.cfg`, `acecombat.cfg`
- `DirectFlight/ui/rwr/rwr_txt.ini` → `More Camera/ui/rwr/rwr_txt.ini`
- `DirectFlight/audio/rwr_audio.ini` → `More Camera/audio/rwr_audio.ini`

(Every `*.cfg` is generated with defaults on first run; override as needed.)

### Building

Requires .NET SDK 8.0 or newer.

The `.csproj` files look for the game under the standard Steam path:

```
C:\Program Files (x86)\Steam\steamapps\common\Sea Power
```

If the game is installed elsewhere, create a `Directory.Build.props` in the **repository root** (it is listed in `.gitignore` and will not be committed):

```xml
<Project>
  <PropertyGroup>
    <SeaPowerDir>D:\SteamLibrary\steamapps\common\Sea Power</SeaPowerDir>
    <AnchorChainDir>D:\SteamLibrary\steamapps\workshop\content\1286220\3380210757</AnchorChainDir>
  </PropertyGroup>
</Project>
```

You can also set the environment variables `SeaPowerDir` / `AnchorChainDir`, or pass `-p:SeaPowerDir=...` on the command line.

Build (Release output under `<project>/bin/Release/netstandard2.1/`):

```bash
dotnet build LockViewMod/LockViewMod.csproj   -c Release
dotnet build DirectFlight/DirectFlight.csproj -c Release
dotnet build DirectGround/DirectGroundMod.csproj -c Release
dotnet build AceCombat/AceCombat.csproj       -c Release
```

### License

[MIT](LICENSE)

Third-party code: the mouse auto-flight control law in `DirectFlight/DirectFlightMouseFlight.cs` is adapted from [MouseFlight](https://github.com/brihernandez/MouseFlight) by Brian Hernandez (MIT). See [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

## 中文

Sea Power 的 AnchorChain 模组，提供相机视角与直接操控功能。本仓库包含发布包 `StreamingAssets/More Camera/` 中全部 4 个 DLL 的源代码。

| DLL | 源码目录 | 功能 |
|-----|----------|------|
| `MoreCameraMod.dll` | [`LockViewMod/`](LockViewMod/) | 更多相机：摄像机中心锁定任意目标（单位/导弹），相机本体跟随另一选中单位或保持手动偏移；第一人称 / 第三人称 / 自由视角、FOV 调节；管理面板与可配置键位；兼容 3PAC。 |
| `DirectFlightMod.dll` | [`DirectFlight/`](DirectFlight/) | 直接飞行控制（固定翼）：0.7 秒线性增长/回中的轴响应、键盘操纵、鼠标自动飞控、HUD / RWR / PPI / 光学与热成像相机等。 |
| `DirectGroundMod.dll` | [`DirectGround/`](DirectGround/) | 地面单位直接操控：战雷式 WASD 驾驶、炮塔跟随 AIM、稳定炮镜、激光测距装密位、切弹、雷达目标、Z 锁定与导弹。F8 接管，Ctrl+F9 打开设置。 |
| `AceCombatMod.dll` | [`AceCombat/`](AceCombat/) | 皇牌空战扩展：开启皇牌空战模式后全场飞机最大转向率 × 倍数、可扛 N 次命中、打完 15 秒重新装填；并可对选中单位单独保存 BOSS 机动参数。需先装 DirectFlight。 |

### 依赖

- 正版 [Sea Power](https://store.steampowered.com/app/1286220/) 游戏本体
- 游戏目录内的 BepInEx 与 Harmony（`BepInEx/core/0Harmony.dll`）
- [AnchorChain](https://steamcommunity.com/sharedfiles/filedetails/?id=3380210757) 模组框架（创意工坊 id `3380210757`），插件通过它加载
- 可选：[3PAC](https://steamcommunity.com/sharedfiles/filedetails/?id=3758683628)（More Camera 的锁定目标同步会与其联动，未安装则自动跳过）

### 安装

将编译好的 DLL 和仓库里的资源文件复制到：

```
Sea Power_Data/StreamingAssets/More Camera/
```

也就是：

- `MoreCameraMod.dll`、`DirectFlightMod.dll`、`DirectGroundMod.dll`、`AceCombatMod.dll`
- `_info.ini`
- `language_cn/`、`language_en/`
- `lockview.cfg`、`directflight.cfg`、`directground.cfg`、`acecombat.cfg`
- `DirectFlight/ui/rwr/rwr_txt.ini` → `More Camera/ui/rwr/rwr_txt.ini`
- `DirectFlight/audio/rwr_audio.ini` → `More Camera/audio/rwr_audio.ini`

（各 `*.cfg` 首次运行会自动生成默认值，按需覆盖即可。）

### 构建

需要 .NET SDK 8.0 或更新版本。

本仓库的 `.csproj` 默认按 Steam 标准安装路径查找游戏：

```
C:\Program Files (x86)\Steam\steamapps\common\Sea Power
```

如果游戏装在其他位置，请在**仓库根目录**创建 `Directory.Build.props`（已加入 `.gitignore`，不会被提交）：

```xml
<Project>
  <PropertyGroup>
    <SeaPowerDir>D:\SteamLibrary\steamapps\common\Sea Power</SeaPowerDir>
    <AnchorChainDir>D:\SteamLibrary\steamapps\workshop\content\1286220\3380210757</AnchorChainDir>
  </PropertyGroup>
</Project>
```

也可以改用环境变量 `SeaPowerDir` / `AnchorChainDir`，或命令行 `-p:SeaPowerDir=...`。

编译（Release 产物在 `<工程>/bin/Release/netstandard2.1/`）：

```bash
dotnet build LockViewMod/LockViewMod.csproj   -c Release
dotnet build DirectFlight/DirectFlight.csproj -c Release
dotnet build DirectGround/DirectGroundMod.csproj -c Release
dotnet build AceCombat/AceCombat.csproj       -c Release
```

### 许可

[MIT](LICENSE)

第三方代码：`DirectFlight/DirectFlightMouseFlight.cs` 的鼠标自动飞控控制律移植自 [MouseFlight](https://github.com/brihernandez/MouseFlight)（作者 Brian Hernandez，MIT 许可），详见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

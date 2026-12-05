<div align="center">
  <img src="docs/assets/endfield-icon.png" alt="EndfieldStudio Logo" width="144" height="144" />
  <h1>EndfieldStudio</h1>
  <p>Unity 游戏资源提取工具，支持外层 VFS 解密、UnityFS 反混淆与多媒体解码</p>
  <p>
    <img src="https://img.shields.io/badge/.NET_9-18181B?style=flat-square&logo=dotnet&logoColor=512BD4" alt=".NET 9" />
    <img src="https://img.shields.io/badge/C%23-18181B?style=flat-square" alt="C#" />
    <img src="https://img.shields.io/badge/UnityFS-18181B?style=flat-square&logo=unity&logoColor=white" alt="UnityFS" />
    <img src="https://img.shields.io/badge/Linux_%7C_Windows_x64-18181B?style=flat-square" alt="Linux | Windows x64" />
  </p>
  <p>
    <a href="README.md">English</a> | <strong>简体中文</strong>
  </p>
  <p>
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="docs/assets/epigraph-en-dark.svg" />
      <source media="(prefers-color-scheme: light)" srcset="docs/assets/epigraph-en-light.svg" />
      <img src="docs/assets/epigraph-en-light.svg" alt="You can clearly identify different lines and symbols. Every piece of data converges in your gaze. — Endfield Industries" width="720" />
    </picture>
    <br />
    <sub>“您能清晰地辨别诸多线条与符号，信息在您的目光中收敛。” —— 终末地工业</sub>
  </p>
</div>

---

基于 [Escartem/AnimeStudio](https://github.com/Escartem/AnimeStudio)，外层 VFS 解密移植自 [fluffy-dumper](https://github.com/Escartem/fluffy-dumper)，并构建了完整的命令行提取管线（`endfield-dump`）。

## 模块来源

| 模块                                         | 来源                                                                           | 用途                                                                      |
| -------------------------------------------- | ------------------------------------------------------------------------------ | ------------------------------------------------------------------------- |
| AnimeStudio 核心                             | [Escartem/AnimeStudio](https://github.com/Escartem/AnimeStudio)                | Unity 资源解析、VFSAES 反混淆、Texture2D 解码                             |
| `AnimeStudio.Endfield`                       | 移植自 [fluffy-dumper](https://github.com/Escartem/fluffy-dumper)（Rust → C#） | 外层 VFS 解密：ChaCha20、CRC32、`.blc`/`.chk`、SparkBuffer、AKPK、USM     |
| `AnimeStudio.Endfield.Cli` (`endfield-dump`) | 原创                                                                           | 串联 Stage 1 + 2 + 3 管线与 `model` / `vfx` / `scene` / `audio` / `video` |

## 功能特性

* **VFS 与常规资源提取（`extract`、`original`）**：ChaCha20 外层解密（`.blc`/`.chk`，支持 codeVersion 4/5）→ UnityFS 反混淆（VFSAES + LZ4Inv）→ `Texture2D`（PNG/BMP/TGA）、`Mesh`（OBJ）、`TextAsset`（原始字节）及 `Material`/`Mesh`/`Shader` JSON 附属文件。支持 51 类自动分类（`--classify`）、跳过 `T_` PBR 贴图（`--exclude-material`）、正则匹配与 `_index.jsonl` 索引。
* **角色模型、特效与场景（`model`、`vfx`、`scene`）**：带骨骼绑定 FBX 与 ACL 骨骼/表情关键帧（[角色导出](docs/character-export.md)）、VFX 预制体/曲线/网格（[特效导出](docs/vfx-export.md)）、流式 PC 静态 LOD0 FBX 场景（[场景导出](docs/scene-export.md)）。
* **表格与 Lua（`dump`）**：SparkBuffer 二进制表转 JSON（与 `fluffy-dumper` 逐字节一致），Lua 脚本自动执行 XXTEA + base64 解密。
* **音频（`audio`）**：Wwise AKPK `.pck` 解包与 `AudioDialog` 路径映射，支持输出 WEM / WAV（`vgmstream-cli`）/ MP3（`vgmstream` stdout 管道直传 `ffmpeg libmp3lame`，无中间 WAV 落盘），支持多语言筛选、路径过滤、热更新回退与 `PLUG` 保留。
* **视频（`video`）**：C# 原生 CRI USM 解复用（MPEG-2 + HCA/ADX/AIX）→ `ffmpeg -c copy` 无损封装为 MP4。
* **吞吐与内存控制**：有界 `Channel` 背压（Stage 1 串行 → N 线程 Stage 2+3）、Chunk 分批、内存上限控制、每 200 个 bundle 执行一次 LOH 压缩 GC（25 万+ bundle 无 OOM）、原子文件名占位防覆盖与二进制边界校验。实测数据见 [docs/performance.md](docs/performance.md)。

## 系统架构

```mermaid
flowchart LR
    VFS[("StreamingAssets / VFS")] --> S1["Stage 1: 外层 VFS<br/>(AnimeStudio.Endfield · ChaCha20)"]
    S1 -->|"Channel (背压)"| S2["Stage 2: 内层 UnityFS<br/>(AnimeStudio · VFSAES + LZ4Inv)"]
    S2 --> S3["Stage 3: 资源解码<br/>(PNG / OBJ / FBX / VFX / Scene)"]
    S1 --> Data["SparkBuffer / XXTEA<br/>(Table JSON · Lua)"]
    S1 --> Audio["AKPK + AudioDialog<br/>(vgmstream-cli → ffmpeg → MP3)"]
    S1 --> Video["C# USM 解复用<br/>(ffmpeg -c copy → MP4)"]
```

## 仓库结构

```text
EndfieldStudio/
├── AnimeStudio.Endfield/              # 外层 VFS 解密、SparkBuffer、Lua、AKPK、USM
│   ├── Keys.cs                        # ChaCha20 / XXTEA / UnityHashSecret 密钥
│   ├── BlockType.cs                   # 25 种 BlockType 枚举
│   ├── BlockHashes.cs                 # 25 个 VFS 目录哈希
│   ├── ChaCha20.cs                    # ChaCha20 流密码
│   ├── VfsParser.cs                   # .blc 元数据解析 + CRC32
│   ├── VfsLoader.cs                   # .chk 流式读取
│   ├── Xxtea.cs                       # XXTEA 解密
│   └── Processors/
│       ├── LuaProcessor.cs            # Lua base64 + XXTEA
│       ├── SparkBuffer.cs             # 二进制 Table → JSON
│       ├── AkpkCrypto.cs              # AKPK ChaCha20 解混淆
│       ├── AkpkPackage.cs             # Wwise PCK 容器解析
│       ├── AudioMap.cs                # AudioDialog.bytes → WEM 路径映射
│       └── UsmDemuxer.cs              # CRI USM 解复用
├── AnimeStudio.Endfield.Cli/          # CLI 工具（endfield-dump）
│   ├── Program.cs                     # list / dump / inspect / extract / audio / video / model / vfx / scene
│   ├── Program.Audio.cs               # 音频筛选与转码输出
│   ├── Program.Original.cs            # 原始路径导出与对象解码
│   ├── Program.Original.Resources.cs  # 内嵌资源流与媒体区间置零
│   └── OriginalAssetManifest.cs       # BundleManifest 路径映射
├── AnimeStudio.Endfield.Tests/        # 回归测试
├── AnimeStudio/                       # 原版 AnimeStudio + Kyaru.Texture2DDecoder
├── AnimeStudio.GUI/                   # 原版 WPF 界面
├── AnimeStudio.CLI/                   # 原版 CLI
└── docs/                              # 性能数据、校验说明与专项导出文档
```

## 快速开始

### 环境准备

* **.NET 9 SDK**（Linux x64 / Windows x64，`Kyaru.Texture2DDecoder` 自动匹配对应平台原生库）
* **`vgmstream-cli`**（仅解码 WAV/MP3 音频时需要，安装方式见下文 [安装 `vgmstream-cli`](#安装-vgmstream-cli)）
* **`ffmpeg`**（仅导出 MP3 / MP4 时需要，自动从 `PATH` 检测）

### 编译

```bash
# Linux
cd EndfieldStudio
dotnet build AnimeStudio.Endfield.Cli/AnimeStudio.Endfield.Cli.csproj -c Release
# 输出：AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll
```

```powershell
# Windows
cd EndfieldStudio
dotnet build AnimeStudio.Endfield.Cli\AnimeStudio.Endfield.Cli.csproj -c Release
# 输出：AnimeStudio.Endfield.Cli\bin\Release\net9.0\endfield-dump.dll
```

`endfield-dump` 目标框架为 .NET 9。原版 Windows GUI 与 CLI 仍保留 `build.ps1` 所需的 `net8.0-windows` 与 `net9.0-windows` 目标框架。

### 配置全局命令（可选）

**Linux：**

```bash
./install.sh
```

或手动创建 `~/.local/bin/endfield-dump`：

```bash
cat > ~/.local/bin/endfield-dump << 'EOF'
#!/usr/bin/env bash
exec dotnet "/path/to/EndfieldStudio/AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll" "$@"
EOF
chmod +x ~/.local/bin/endfield-dump
```

**Windows（管理员 PowerShell）：**

```powershell
@'
@echo off
dotnet "C:\path\to\EndfieldStudio\AnimeStudio.Endfield.Cli\bin\Release\net9.0\endfield-dump.dll" %*
'@ | Set-Content "$env:ProgramFiles\endfield-dump\endfield-dump.cmd"
```

也可将编译输出目录加入 `PATH`，直接运行 `dotnet endfield-dump.dll`：

```powershell
$env:PATH += ";C:\path\to\EndfieldStudio\AnimeStudio.Endfield.Cli\bin\Release\net9.0"
dotnet endfield-dump.dll extract --vfs .\StreamingAssets --out .\out --exclude-material --classify --threads 16
```

### 安装 `vgmstream-cli`

WAV/MP3 解码依赖 `vgmstream-cli`，可选方式如下：

1. **使用 `fluffy-dumper` 内置版本（推荐，已验证可用）**：

   ```bash
   git clone https://github.com/Escartem/fluffy-dumper.git
   # 按 fluffy-dumper README 编译：
   # Linux:   fluffy-dumper/vgmstream/bin/linux/vgmstream-cli
   # Windows: fluffy-dumper\vgmstream\bin\windows\vgmstream-cli.exe
   ```

   将 `fluffy-dumper/` 置于 `EndfieldStudio/` 同级目录时会自动检测；位于其他路径时通过 `--vgmstream` 指定：

   ```bash
   endfield-dump audio --vfs ./StreamingAssets --out ./audio \
       --vgmstream ./fluffy-dumper/vgmstream/bin/linux/vgmstream-cli \
       --language chinese --format mp3 --threads 16
   ```

2. **通过包管理器或源码安装**：Ubuntu/Debian 使用 `sudo apt install vgmstream`（版本可能较旧），Windows 使用 `winget install vgmstream`，或从 [vgmstream.org](https://vgmstream.org/) 下载/编译并加入 `PATH`。加入 `PATH` 后无需指定 `--vgmstream`。

3. **跳过解码**：指定 `--format wem` 直接导出原始 `.wem` 文件，无需安装 `vgmstream-cli`。

## 使用与命令参考

> Windows 下若未配置全局命令，将 `endfield-dump` 替换为 `dotnet endfield-dump.dll`。
> `--vfs` 应指向包含 `VFS/` 的目录（通常为 `<游戏目录>/Endfield_Data/StreamingAssets`），而非游戏安装根目录。

| 资源类型 / 用途                                                     | 命令       | 说明                                                                          |
| ------------------------------------------------------------------- | ---------- | ----------------------------------------------------------------------------- |
| [图像与贴图](#1-图像与贴图extract)                                  | `extract`  | Stage 1 + 2 + 3 完整管线，按正则导出图像（PNG / BMP / TGA）                   |
| [3D 模型、动画、特效与场景](#2-3d-模型动画特效与场景model--vfx--scene) | `model`    | [导出角色绑定 FBX](docs/character-export.md)、ACL 动画、PNG 贴图与材质映射    |
| [3D 模型、动画、特效与场景](#2-3d-模型动画特效与场景model--vfx--scene) | `vfx`      | [归档特效预制体](docs/vfx-export.md)、曲线、材质槽位、PNG 与 OBJ 网格         |
| [3D 模型、动画、特效与场景](#2-3d-模型动画特效与场景model--vfx--scene) | `scene`    | [导出流式 PC 场景](docs/scene-export.md)（静态 LOD0 FBX + 材质/PNG 附属文件） |
| [音频](#3-音频audio)                                                | `audio`    | 解包 Wwise 音频（WEM / WAV / MP3）并按 `AudioDialog` 映射路径                 |
| [视频](#4-视频video)                                                | `video`    | 原生解复用 + `ffmpeg` 导出视频（USM / MP4）                                   |
| [数据表与 Lua 脚本](#5-数据表与-lua-脚本dump)                       | `dump`     | Stage 1 解密落盘（Lua 自动解密，Table→JSON，USM 及其余原样输出）              |
| [按原始路径导出非媒体资源](#6-按原始路径导出非媒体资源original)     | `original` | 按源路径导出非媒体资源并生成 `_index.jsonl`                                   |
| [VFS 索引与资源检查](#7-vfs-索引与资源检查list--inspect)            | `list`     | 列出所有 BlockType 及 chunk/文件数（`--list-files` / `--json`）               |
| [VFS 索引与资源检查](#7-vfs-索引与资源检查list--inspect)            | `inspect`  | 统计 bundle 内部对象类型分布并导出匹配清单                                    |

---

### 1. 图像与贴图（`extract`）

```bash
# 按 51 个分类创建子目录，跳过 T_* 前缀的 PBR 材质贴图
endfield-dump extract \
    --vfs ./StreamingAssets --out ./out \
    --exclude-material --classify --threads 16 \
    --format png --png-compression fast --max-memory-gb 64

# 按正则匹配特定名称的贴图
endfield-dump extract \
    --vfs ./StreamingAssets --out ./out \
    --asset-name '^pic_\d+_chr_\d+_[a-z]+$' --threads 16 --format png
```

| 参数                    | 默认值                 | 说明                             |
| ----------------------- | ---------------------- | -------------------------------- |
| `--vfs <path>`          | 必填                   | StreamingAssets 目录             |
| `--out <dir>`           | 必填                   | 输出目录                         |
| `--asset-name <regex>`  | 无                     | 按资源名正则过滤                 |
| `--bundle-name <regex>` | 无                     | 按 bundle 文件名正则过滤         |
| `--types <T>`           | Texture2D              | 要导出的对象类型（可多次传入）   |
| `--block <type>`        | Bundle                 | 要处理的 BlockType（可多次传入） |
| `--threads N`           | min(CPU, 16)           | 并行线程数                       |
| `--limit N`             | 0（全部）              | 仅处理最大的 N 个 bundle         |
| `--min-size N`          | 0                      | 跳过小于 N 字节的文件            |
| `--format <f>`          | png                    | 输出格式：png / bmp / tga        |
| `--png-compression <c>` | fast                   | PNG 压缩：none / fast / default  |
| `--max-memory-gb N`     | 64                     | 内存上限（GB）                   |
| `--exclude-material`    | false                  | 跳过 `T_` 前缀的 PBR 贴图        |
| `--classify`            | false                  | 自动分类至 51 个子目录           |
| `--scratch <dir>`       | /dev/shm/efend-bundles | 中间临时目录                     |
| `--keep-bundles`        | false                  | 保留中间 bundle 文件（调试用）   |
| `--no-chunk-batching`   | false                  | 关闭按 chunk 分批（调试用）      |

---

### 2. 3D 模型、动画、特效与场景（`model` / `vfx` / `scene`）

```bash
# 角色绑定 FBX + 解码后 ACL 动画 + PNG 贴图（Windows x64）
endfield-dump model --vfs ./StreamingAssets --out ./models --asset-path '<regex>'

# VFX 特效预制体、曲线、材质槽位、PNG 与 OBJ 网格
endfield-dump vfx --vfs ./StreamingAssets --out ./vfx --asset-path '<regex>'

# 流式 PC 静态 LOD0 场景 FBX（Windows x64）
endfield-dump scene --vfs ./StreamingAssets --out ./scenes --scene-id <pc_streaming_id>
```

可用参数：

```text
endfield-dump model --vfs <streaming_assets_path> --out <dir> --asset-path <regex>
                    [--root-name <regex>] [--model-path <regex>] [--list] [--threads N]
                    [--base-vfs <fallback_streaming_assets>] [--split-animations]
                    [--no-animations] [--animation-name <regex>]
                    [--animation-rules <root_clip_rules.json>]
                    [--max-memory-gb N] [--scratch <dir>] [--keep-bundles]

endfield-dump vfx   --vfs <streaming_assets_path> --out <dir> --asset-path <regex>
                    [--base-vfs <fallback_streaming_assets>] [--list] [--threads N]
                    [--max-memory-gb N] [--scratch <dir>] [--keep-bundles]

endfield-dump scene --vfs <streaming_assets_path> --out <dir> --scene-id <pc_streaming_id>
                    [--base-vfs <fallback_streaming_assets>] [--list]
```

专项文档：[角色导出](docs/character-export.md) · [特效导出](docs/vfx-export.md) · [场景导出](docs/scene-export.md) · [着色器导出方案](docs/shader-export-plan.md)。

---

### 3. 音频（`audio`）

```bash
# 仅导出原始 WEM（最快，中文语音约 6 秒，1.2 GB）
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language chinese --format wem --block voice --threads 16

# 转为 WAV（PCM 16-bit，约 23 秒，12 GB）
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language chinese --format wav --block voice --threads 16

# 转为 VBR MP3（约 3 分钟，约 2.7 GB）
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language chinese --format mp3 --mp3-quality high --block voice --threads 16

# 全语言、全音频块（music + sfx + voice + audit）
endfield-dump audio --vfs ./StreamingAssets --out ./audio \
    --language all --format mp3 --block all --threads 16

# 跳过未映射条目与 PLUG 容器
endfield-dump audio --vfs ./StreamingAssets --out ./named-audio \
    --language chinese --format wem --skip-unmapped

# 读取/解码前按干员路径过滤
endfield-dump audio --vfs ./StreamingAssets --out ./operator-audio \
    --language chinese --block voice --operator-only --format wem

# 指定热更新目录，并使用基础安装包作为 AudioDialog 映射回退
endfield-dump audio --vfs ./Endfield_HotUpdate/Endfield_Data/StreamingAssets \
    --base-vfs ./Endfield/Endfield_Data/StreamingAssets --out ./hotfix-audio \
    --language chinese --block hotfixaudio --skip-unmapped
```

输出路径依据 `AudioDialog.bytes` 映射生成（如 `voice/chinese/v1d1/characters/chr_0027_tangtang/chr_xxx_combat.mp3`，映射变更见 [docs/audio-v144-mapping-issue.md](docs/audio-v144-mapping-issue.md)）；未映射的 WEM 输出至 `unmapped/<id>.{wem,wav,mp3}`。`--audio-filter <regex>` 不区分大小写且跳过未映射条目；`--operator-only` 等价于匹配 `Characters/chr_\d+`。未过滤导出时，合法的 `PLUG` 容器按字节原样保留至 `plugins/<Block>/<PCK basename>/<id>.plug`；启用 `--skip-unmapped` 或路径过滤时将被排除。

`nonvoice` 对应 `Audio`、`InitialAudio`、`AuditAudio` 与 `HotfixAudio`（`HotfixAudio` 中可能仍包含语音内容）；`hotfixaudio` 同时选中所请求语言块与 `HotfixAudio`。从基础安装目录启动且未指定 `--base-vfs` 时，自动检测同级 `<game>_HotUpdate` 目录；显式指定 `--base-vfs` 仅在主目录缺少 `AudioDialog` 时提供映射回退，不会合并两侧音频包。

| 参数                     | 默认值     | 说明                                                                     |
| ------------------------ | ---------- | ------------------------------------------------------------------------ |
| `--vfs <path>`           | 必填       | StreamingAssets 目录                                                     |
| `--out <dir>`            | 必填       | 输出目录                                                                 |
| `--language <l>`         | all        | chinese / english / japanese / korean / all                              |
| `--format <f>`           | wem        | wem / wav / mp3（wav/mp3 依赖 `vgmstream-cli`）                          |
| `--block <b>`            | all        | all / audio / initialaudio / auditaudio / voice / hotfixaudio / nonvoice |
| `--vgmstream <path>`     | auto       | `vgmstream-cli` 路径（自动检测）                                         |
| `--ffmpeg <path>`        | auto       | `ffmpeg` 路径（自动检测，MP3 需要）                                      |
| `--mp3-bitrate <kbps>`   | 192        | CBR 码率（8-320）                                                        |
| `--mp3-quality <q>`      | 无         | VBR 预设：best/high/medium/low/minimum 或 0-9                            |
| `--threads N`            | CPU 核心数 | 并行解码线程数                                                           |
| `--skip-unmapped`        | false      | 仅导出存在 `AudioDialog` 映射路径的音频，跳过 PLUG                       |
| `--audio-filter <regex>` | 无         | 不区分大小写过滤已映射路径；跳过未映射条目与 PLUG                        |
| `--operator-only`        | false      | 等价于 `--audio-filter 'Characters/chr_\d+'`                             |
| `--base-vfs <path>`      | 无         | 主目录缺少 `AudioDialog` 表时用于回退的基础端 StreamingAssets            |

---

### 4. 视频（`video`）

```bash
# 全部视频块（Video + AuditVideo）：464 个 USM → 464 个 MP4（约 23 秒）
endfield-dump video --vfs ./StreamingAssets --out ./video --format mp4 --block all --threads 16
```

通过 `ffmpeg` 流拷贝保留原始 MPEG-2 视频与 HCA/ADX 音频，不进行重编码。

| 参数              | 默认值     | 说明                                |
| ----------------- | ---------- | ----------------------------------- |
| `--vfs <path>`    | 必填       | StreamingAssets 目录                |
| `--out <dir>`     | 必填       | 输出目录                            |
| `--format <f>`    | mp4        | mp4（ffmpeg 转封装）/ usm（原文件） |
| `--block <b>`     | all        | all / video / auditvideo            |
| `--ffmpeg <path>` | auto       | `ffmpeg` 路径（自动检测）           |
| `--threads N`     | CPU 核心数 | 并行转换线程数                      |

---

### 5. 数据表与 Lua 脚本（`dump`）

```bash
# SparkBuffer → JSON（./out/Table/<TableName>.json，共 629 个文件）
endfield-dump dump --vfs ./StreamingAssets --out ./out --block Table

# 自动解密 Lua 脚本
endfield-dump dump --vfs ./StreamingAssets --out ./out --block Lua
```

```text
endfield-dump dump --vfs <streaming_assets_path> --out <dir> [--block <type>...] [--threads N]
```

执行 Stage 1 VFS 解密并落盘：`Table` 块解码为 JSON，`Lua` 块自动解密，其余块按解密后的原始字节输出。省略 `--block` 时处理全部可解包块类型。

---

### 6. 按原始路径导出非媒体资源（`original`）

```bash
# 按源路径顺序导出前 2 个 Bundle
endfield-dump original --vfs ./StreamingAssets --out ./original-sample \
    --block Bundle --limit 2 --threads 1

# 全量导出受支持的块（精简模式）
endfield-dump original --vfs ./StreamingAssets --out ./original --threads 4

# 导出单个指定源，并附加序列化 .raw 对象字节
endfield-dump original --vfs ./StreamingAssets --out ./original-raw \
    --source Bundle/Data/Bundles/Windows/main/3b7bfa16963dba2ba14f1976.ab --raw
```

Bundle 名称随游戏版本变化，可先通过 `list --list-files` 或 `list --json` 获取精确的 `Block/source_path` 标识（`--source` 区分大小写，可多次传入）。

在 Unity bundle 中，`Texture2D` 解码为 PNG，可渲染 `Mesh` 解码为 OBJ，`TextAsset` 输出为原始字节，转换后的后缀追加在原路径末尾（如 `texture.tga.png`）。材质槽位与网格辅助数据（含蒙皮/绑定姿势）写入 `.Material.json` / `.Mesh.json`。Shader 另输出 `.Shader.json`（属性、关键字、LOD/chunk 信息、转换状态）；可转换的 `.shader.txt` 仅用于分析，**并非**原始 Shader 源码。流式或暂不支持的 Shader 保持未解析状态，如需保留序列化字节请添加 `--raw`（详见 [docs/vfx-export.md](docs/vfx-export.md)）。

子资源输出至 `.subassets/<Type>/...`，未解析到路径的对象输出至 `_unmapped/...`。其他受支持的 VFS 文件保留原始路径，仅 `.lua` 文件执行解密与规范化。

所有处理过的对象均记录在 `_index.jsonl` 中（来源 bundle、序列化文件、path ID、class ID、偏移/大小、输出路径、状态）。`source_offset` 为相对于解压后序列化文件的偏移量，而非外层 bundle 或 chunk。`indexed` 表示仅建索引、无独立解码文件；空纹理与不可渲染网格可能标记为 `raw_only`（不代表已写入 `.raw`）。失败记录为 `decode_error` 或 `error`，进程返回非零退出码。

| 模式          | 额外输出                               | Material/Mesh 详情位置                                                    |
| ------------- | -------------------------------------- | ------------------------------------------------------------------------- |
| 默认          | 解码后的文件 + `_index.jsonl`          | 独立的 `.Material.json`/`.Mesh.json`/`.Shader.json`（由 `details_path` 指向） |
| `--raw`       | 序列化 `.raw` 对象                     | 同默认模式                                                                |
| `--metadata`  | 单对象 `.metadata.json`                | 写入 metadata 的 `details` 字段                                           |
| `--resources` | `_resources/` 下的内嵌流及资源元数据   | 同默认模式（除非同时启用 `--metadata`）                                   |
| `--full`      | `--raw` + `--metadata` + `--resources` | 写入 metadata 的 `details` 字段                                           |

以上参数可组合使用。共享资源流保留非媒体字节与偏移，已知音视频区间置零并在资源元数据中标注。音视频块、媒体对象及已分类的 Table/JsonData 不在 `original` 处理范围内，需使用对应专用子命令。每次运行会覆盖 `_index.jsonl` 并保留已有文件，变更参数组合时建议使用新的输出目录。

| 参数                           | 默认值               | 说明                                                                     |
| ------------------------------ | -------------------- | ------------------------------------------------------------------------ |
| `--vfs <path>`                 | 必填                 | StreamingAssets 目录                                                     |
| `--out <dir>`                  | 必填                 | 输出目录；每次运行覆盖 `_index.jsonl`                                    |
| `--block <type>`               | 所有受支持且存在的块 | 可多次传入；指定不存在的块将报错                                         |
| `--source <Block/source_path>` | 无                   | 精确源标识（可多次传入）；不能与 `--bundle-name` 或 `--limit` 混用       |
| `--bundle-name <regex>`        | 无                   | 不区分大小写过滤源路径；需显式指定 Bundle / InitialBundle                |
| `--limit N`                    | 全部                 | 按顺序仅处理前 N 个源；需显式指定 Bundle / InitialBundle                 |
| `--threads N`                  | min(CPU, 4)          | Stage 1 线程数；随内存预算自动下调                                       |
| `--max-memory-gb N`            | 4                    | 0.25–128 GiB 的工作线程/解析器预算（非硬性 RSS 上限）                    |
| `--scratch <dir>`              | 系统临时目录         | 临时导出目录的父目录                                                     |
| `--raw`                        | false                | 同时输出序列化 `.raw` 对象                                               |
| `--metadata`                   | false                | 输出单对象 `.metadata.json`（Material/Mesh 详情移入其中）                |
| `--resources`                  | false                | 导出内嵌资源流与元数据（媒体区间置零）                                   |
| `--full`                       | false                | 等价于 `--raw` + `--metadata` + `--resources`                            |
| `--shader-index`               | false                | 输出着色器索引信息                                                       |
| `--shader-program`             | 无                   | `<platform-index:blob-index>`，需配合 `--shader-path-id` 与 `--shader-lod` |
| `--shader-compile-probe`       | false                | 着色器编译探测（配合 `--shader-probe-material` / `--shader-probe-*`）     |

---

### 7. VFS 索引与资源检查（`list` / `inspect`）

```bash
# 查看 BlockType 统计或输出机器可读的索引元数据
endfield-dump list --vfs ./StreamingAssets
endfield-dump list --vfs ./StreamingAssets --block Bundle --json > bundle-index.json

# 检查 bundle 内部对象类型分布，或将匹配的对象与引用保存为 JSON
endfield-dump inspect --vfs ./StreamingAssets --limit 50
endfield-dump inspect --vfs ./StreamingAssets --skip 10 --limit 2 \
    --names 'M_ui_.*' --manifest ./inspect-matches.json
```

```text
endfield-dump list    --vfs <streaming_assets_path> [--block <type>...] [--list-files | --json]
endfield-dump inspect --vfs <streaming_assets_path> [--limit N] [--skip N] [--min-size N] [--names <regex>] [--manifest <json>]
```

* `list --json` 仅读取块索引，按固定顺序输出 schema 1 JSON（不含版本号与加密头）。所选块必须全部存在；可通过 `--block` 指定目标块以跳过缺失的可选块。`--json` 与 `--list-files` 不能同时使用。
* `inspect` 先按文件大小降序排列，再应用 `--skip`（默认 `0`）与 `--limit`（默认 `1`）。`--names` 为区分大小写的正则表达式，配合 `--manifest` 可将匹配的命名对象、容器路径及材质引用输出为 JSON 数组。

## 测试与验证

```bash
dotnet run --project AnimeStudio.Endfield.Tests/AnimeStudio.Endfield.Tests.csproj -c Release
```

针对本地游戏数据的音频校验、`original` 冒烟测试及 `ENDFIELD_DEBUG=1` 排错说明见 [docs/validation.md](docs/validation.md)。

## 性能表现

全量 **25.7 万个 bundle** 端到端图像提取耗时约 **9 分钟**（相比上游 `AnimeStudio.CLI` 提速约 **70×**），无 OOM 风险。完整基准数据与优化项见 [docs/performance.md](docs/performance.md)。

## 已知限制

* **角色与动画导出**：[`model`](docs/character-export.md) 在 Windows x64 下可导出绑定 FBX、ACL 骨骼/变形关键帧及 PNG 贴图；游戏自定义着色器与程序化 Animator/玩法参数需在目标 3D 软件中重建，源材质槽位与未支持的绑定类会记录在报告中。
* **流式 PC 场景导出**：[`scene`](docs/scene-export.md) 可将静态 LOD0 网格摆放重建为 FBX 并附带材质与 PNG 附属文件（已在角色训练室验证）。
* **网格导出**：`original` 仅将可渲染几何体导出为 OBJ 并在 JSON 中保留辅助数据，不重建完整 FBX、带骨骼场景或 Unity 工程（空网格与烘焙碰撞单独记录）。
* **平台支持**：支持 Windows x64（内置 `Texture2DDecoder.Windows` 与 `Ooz.dll`；音视频需配备 Windows 版 `vgmstream-cli` 与 `ffmpeg`）及 Linux x64。macOS 未测试。

## 许可证

基于 [MIT](LICENSE) 许可证发布。

# 终末地角色资产提取交接

交接核对时间：2026-11-13（实际导出与最近代码修改发生在 2026-11-07）。本任务尚未完成；先读取本文件并重新核实当前文件与 Git 状态，不要把现有导出直接当成最终交付。

## 用户目标与约束

- 从本机游戏 `D:\Hypergryph Launcher\games\Endfield Game` 中提取「祀」和「庄方宜」的完整可用 3D 资产：模型、UV、贴图、材质、骨骼、蒙皮、形态及动作等，并涵盖相关模型与动作。
- 交付必须能导入主流软件，例如 FBX、PNG、可编辑 Blender 文件；解密后的游戏资源包本身不算完成。
- 使用已有工具，缺失功能沿项目现有逻辑实现为可复用逻辑。结果存项目内的新目录并由 Git 排除；每完成一个有意义的步骤就提交 Git，**不要 push**。
- 不要处理无关的未跟踪 `.vscode/`；不要覆盖现有结果或清理用户数据。大导出顺序执行，避免多个进程同时占用大量内存。

## 当前 Git 与工作区

- 分支 `main`，交接时最新提交 `a54e052 fix: preserve supplemental facial control rigs in Blender`。已经有多次任务提交，使用 `git log --oneline` 查看；保留现有签名和 hook，不要 amend。
- **有未提交的任务工作，必须保留并审查**：`AnimeStudio.Endfield.Cli/CharacterModelExporter.cs`、`AnimeStudio.Endfield.Tests/SkeletalMorphRegression.cs`、`AnimeStudio.Utility/EndfieldSkeletalMorph.cs`、`AnimeStudio.Utility/ModelConverter.cs`；以及未跟踪的 `AnimeStudio.Endfield.Cli/EndfieldCameraAnimationExporter.cs`、`AnimeStudio.Endfield.Tests/CameraAnimationRegression.cs`、`AnimeStudio.Endfield.Tests/UnityAnimationScalarSamplerRegression.cs`、`AnimeStudio.Utility/UnityAnimationScalarSampler.cs`、`tools/prepare_camera_blend.py`、`tools/test_prepare_camera_blend.py`。另有无关 `.vscode/`。
- 这些未提交改动涉及表情 Y/Z 源控制器保留、通用曲线采样、相机导出、FBX 单位和测试。它们尚未作为整体完成构建及正式资产验证；不要假定已提交或已应用于现有批量导出。
- 最近一次全项目回归通过的记录是 `ExtractedAssets/_work/facial-source-data-tests.log`；后续改动只做过部分独立 probe。重新构建并执行完整回归，注册遗漏的测试，再按逻辑拆分提交。
- 交接核对时未发现仍在运行的项目导出或 Blender 进程。之前的后台任务已结束，不要等待旧 session。

## 已有产物和真实状态

输出根目录 [`ExtractedAssets/Characters/`](./ExtractedAssets/Characters/) 已被 `.gitignore` 排除；中间证据在 [`ExtractedAssets/_work/`](./ExtractedAssets/_work/)，也被排除。素材不应加入提交。

| 项目 | 主模型报告 | 实际状态 |
| --- | --- | --- |
| 祀 | `Success=true`；1064 个选中动作，其中 1062 个有 FBX，2 个无 FBX | 86 网格、179083 顶点、80 张 PNG；175 个动作报告存在未匹配轨道，需分类审计。两个无 FBX 片段为相机动作，不可简单视为已完成。 |
| 庄方宜 | **`Success=false`**；1288 个选中动作，其中 1285 个有 FBX，3 个无 FBX | 52 网格、178926 顶点、40 张 PNG；187 个动作报告存在未匹配轨道。一个表情片段失败，其他无 FBX 条目亦需分类。 |

报告分别位于 `ExtractedAssets/Characters/祀/model-report.json`、`ExtractedAssets/Characters/庄方宜/model-report.json`；每个模型子目录也有报告。批量日志 `ExtractedAssets/_work/main-final.log` 末尾确认庄方宜任务以退出码 2 结束。

实际 Blender 5.2.3 检查：祀与庄方宜基础模型导入、蒙皮、纹理通过；祀攻击、点头和两人各一个真实表情片段已检查骨骼及顶点变形。证据见 `ExtractedAssets/_work/si-scoped-test/`、`zhuang-bind-test/blender-verification.json`、`facial-live-blender-verification.json`、`zhuang-facial-smoke/blender-facial-verification.json`。这只是代表性片段检查，不代表所有动作逐个实测。

附属模型的旧版纯模型导出在 `ExtractedAssets/_work/related-exports-final-v2/`：祀 18 个、庄方宜 7 个层级均通过 Blender 逐个导入检查，报告在各自 `RelatedModels/blender-verification.json`。它们**尚未放入最终角色目录**，而且该批次没有采用后来补充的附属动作规则，不能直接宣称完整。祀墨幻影源文件的 4 个网格指针均为 null，属于运行时填充的占位层级；当前导出保留层级、1 个材质和 5 张贴图，不能声称恢复了网格。墨狮有 60 个重复三角面被 Blender 清理，已有原始 FBX 精确比对证据。

## 必须继续处理的事项

1. **完成庄方宜 Y/Z 特例。** `dlgtl_e9m4_19_sub_1_npc_chr_0030_zhuangfy_1` 的 `r_eye_ctrls/eye_relax_a_R_ctrl` 路径哈希 `446203526` 的 X 为 0，Y/Z 实际变化到约 0.5358，旧正式导出因此报错。未提交实现拟用 X 烘焙骨骼，同时以单独的可编辑 source-control FBX 保留 XYZ 曲线，报告中说明 Y/Z 没有被当作已知权重。不要仅提高容差或丢弃 Y/Z。独立试验见 `ExtractedAssets/_work/zhuang-facial-yz-bake-report.json` 和 `zhuang-facial-source-controls-verification.json`；需完整构建、测试并实际重导此片段，再决定重跑庄方宜主导出或安全地修复报告和产物。
2. **完成相机动作。** 祀 `A_actor_jsspsi_battle_skill_ult_cam`、`A_actor_jsspsi_gacha_cam` 和庄方宜终极相机有独立相机曲线。已识别 Unity `field of view` 属性哈希 `3138646591`；未提交的相机导出和 Blender 脚本需接入可复用 CLI，验证位置、旋转、视角、坐标系与采样，并形成可导入的相机/动画交付。当前主模型报告中的无 FBX 项不能忽略。
3. **校正单位并验证。** 旧批量 FBX 使用 `scaleFactor=1`，FBX 系统单位为厘米，Unity 坐标按米理解时 Blender 中人物约为预期的 1/100；未提交 exporter 改为 `scaleFactor=100`。已提交 `tools/set_fbx_units.py` 可只修改二进制 FBX 单位元数据，`ExtractedAssets/_work/fbx-units-regression.log` 有实际 Blender 小样验证。先核实现有输出是否已经修正，再对一份副本验证单位、模型和动作一起导入时的比例/蒙皮/动作；通过后才批量处理并记录。不要在已修正的文件上重复缩放几何。
4. **重跑有动作的附属模型。** 当前 [`tools/export_characters.ps1`](./tools/export_characters.ps1) 和 [`tools/character_related_animations.json`](./tools/character_related_animations.json) 已包含附属网格、武器、召唤物和庄方宜终极形态的对应骨架规则；终极形态与普通形态骨架不同。祀 `A_actor_jsspsi_battle_skill_ult_long02` 应绑定墨龙 02，旧主导出曾把它部分应用到主骨架，当前脚本规则已排除。已有规则证据 `ExtractedAssets/_work/related-rules-validation.json`、`related-animation-rig-matches.json`。在新空目录以最新构建重跑 `-Parts Related`，核对每条规则实际匹配的资源和零/部分匹配，不能把旧 v2 纯模型结果误当成动作齐全。
5. **审计未匹配动作轨道、源材质和导出完整性。** 现有报告中大量 `UnresolvedTracks` 可能来自其他骨架、相机或引擎参数，逐类核实并明确交付限制，不能因 `Success=true` 就认为完整。游戏自定义 shader 无法由标准 FBX 完整复现；PNG 和 `materials.json` 保留了额外贴图槽及参数，交付说明应说明材质重建范围。为两人生成可直接打开的 `.blend`，选择代表性身体、表情动作实际播放和顶点变形，再验证额外源控制器与相机。使用 `tools/audit_model_exports.py` 对最终目录核对 FBX、PNG CRC、报告错误和 SHA-256 清单。
6. **最终组织和提交。** 将经过验证的两人主模型、相关模型及动作整理到 `ExtractedAssets/Characters/` 的各自中文目录，写中文导入说明与验证范围。保留失败报告和中间结果以免误覆盖；导出脚本要求目标为空。确认 Git 忽略素材、仅剩无关 `.vscode/`，逐步提交代码与文档，不 push。真实限制必须如实说明。

## 实施与验证入口

- 说明文档：[`docs/character-export.md`](./docs/character-export.md)；通用 CLI 实现：[`Program.Model.cs`](./AnimeStudio.Endfield.Cli/Program.Model.cs)、[`CharacterModelExporter.cs`](./AnimeStudio.Endfield.Cli/CharacterModelExporter.cs)。
- 骨骼和表情：[`ModelConverter.cs`](./AnimeStudio.Utility/ModelConverter.cs)、[`EndfieldSkeletalMorph.cs`](./AnimeStudio.Utility/EndfieldSkeletalMorph.cs)、[`ManagedReferenceTypeTreeReader.cs`](./AnimeStudio/ManagedReferenceTypeTreeReader.cs)。ACL 原生解码在 `AnimeStudio.ACLNative/`，已有回归。
- Blender 准备/验证：`tools/prepare_character_blend.py`、`tools/validate_character_fbx.py`、`tools/validate_prepared_blend.py`；可用 Blender 为 `C:\Program Files\Blender Foundation\Blender 5.2\blender.exe`。
- Windows 上 SDK 为 .NET 10，项目目标 net9，当前环境没有 net9 runtime；运行用 `dotnet --roll-forward Major AnimeStudio.Endfield.Tests/bin/Release/net9.0/AnimeStudio.Endfield.Tests.dll`。先执行 `dotnet build AnimeStudio.Endfield.Tests/AnimeStudio.Endfield.Tests.csproj -c Release --no-restore`，然后运行回归。运行中的导出依赖同一组 DLL，不要并发重建。
- 正式运行示例：`./tools/export_characters.ps1 -Character Both -Parts Main -SkipBuild`；附属模型使用 `-Parts Related` 和新的 `-OutputRoot`。脚本的空目录检查是有意的，不要禁用后覆盖已有结果。
- 当前机器约 16 GB 内存；完整加载一人的资源曾占用数 GB。逐人、逐批执行，避免并行多个完整导出或 Blender 作业。
- 用户曾提供 MessagePack 漏洞警告，已在提交 `f66710d` 升级至 3.1.12。依赖图中另有 ImageSharp 警告；曾发现 3.2.0 构建需要商业授权，未绕过授权，也不要声称整个依赖图无漏洞。

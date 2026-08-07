# 受控分叉说明

## 范围与来源

- 上游仓库：`https://github.com/RazTools/Studio.git`
- 本受控基线提交：`e1d7f5301aa015a3386e245312205969f763c9ae`
- 本仓库用于受控构建与审计；任何上游同步、业务行为修改和发布授权均须单独评审。

## 供应链状态

- 上游发布物、NuGet 包和仓库内原生二进制未在此仓库中提供可验证签名链；当前基线按**未签名**处理。
- 受控构建使用 `global.json` 锁定 .NET SDK `8.0.423`，并禁用 SDK roll-forward。
- CLI 锁定为 `net8.0-windows`，其托管引用项目锁定为 `net8.0`；依赖由 `packages.lock.json` 固化，构建时使用 locked restore。
- 图像依赖锁定为 Apache-2.0 的 `SixLabors.ImageSharp.Drawing 1.0.0` 和显式覆盖传递下限的 `SixLabors.ImageSharp 2.1.13`；当前 NuGet 漏洞审计没有公告。升级到使用 Six Labors Split License 的 Drawing 2.x 或 ImageSharp 3.x 前必须重新评审使用场景与许可资格。
- `scripts/New-SupplyChainMetadata.ps1` 会联网执行 `dotnet restore --locked-mode --no-cache --force --packages <唯一临时目录>`，绝不信任既有全局 NuGet 缓存。每个包只有在临时缓存的 `.nupkg.metadata` `contentHash` 精确匹配 `packages.lock.json`，且原始 `.nupkg` 的 SHA-512 精确匹配 `.nupkg.sha512` 后，才从该 ZIP 内读取 `.nuspec` 和许可证文件。NuGet content hash 与原始包文件 SHA-512 是两个独立校验值，不要求二者相同。任一证据链断裂时该包输出 `NOASSERTION` / `NOT VERIFIED`，不得声称许可证证据；临时 packages 目录仅在本进程 finally 中清理。所有第三方 notices 在人工核验实际许可证文本和再分发义务前均为未完成状态，不得作为完整 notices 发布。

## 构建命令

在仓库根目录以 PowerShell 7 运行，输出目录必须位于仓库外：

```powershell
pwsh -NoProfile -File .\scripts\Build-Release.ps1 -OutputDir D:\__Study\AiProject\project\common\_app\rimworld-rogue\.local\state\rimworld-assets\toolchain\raztools-studio\release
pwsh -NoProfile -File .\scripts\New-SupplyChainMetadata.ps1 -OutputDir D:\__Study\AiProject\project\common\_app\rimworld-rogue\.local\state\rimworld-assets\toolchain\raztools-studio\release-metadata
```

构建脚本执行 locked restore 与 Release、framework-dependent publish，并生成排序稳定的 `SHA256SUMS.json`。`OutputDir` 必须原本不存在；脚本只创建带随机 buildId、规范仓库根和最终输出路径 marker 的 UUID staging 目录，并仅在三项 marker 精确匹配时清理本进程失败 staging。所有 managed 项目的 `bin/obj` 都隔离在该 staging，最终目录仅移动 `publish` 和 manifest，因此绝不会删除、替换或接管既有 `OutputDir`。

受控 Stage A 发布为保证可复现性，不携带调试符号或 PDB。需要调试时应单独进行本机构建；调试产物不属于受控发布物。

Stage A 仅承诺 `Texture2D` 与 `AudioClip` 的 CLI 提取。`AssetStudio.FBXNative` 的 Visual C++ 产物不构建、不读取且不进入 Stage A 发布；FBX 导出不在本阶段能力范围内。

## 已知边界

Stage A CLI 已移除 `AssetStudio.FBXNative` 的复制目标，发布目录不得包含来源不明的 `x86/AssetStudio.FBXNative.dll` 或 `x64/AssetStudio.FBXNative.dll`。上游 GUI 工程仍保留 FBX 原生依赖，但不属于本阶段构建图；未来若需要 FBX 导出，必须单独固定原生源码、构建环境和发布哈希后再启用。

## Stage B 批处理与完成契约

- AssetMap 与 Both 构建会把待处理文件固定为不可变快照；进度总数固定，逐项记录 `visited`、`valid`、`invalid`，且每项结束都会清理加载状态。零输入或没有任何有效 Unity 资产文件都会失败。
- CLI 的 map 构建必须传入 `--completion <path>`；该路径存在为文件或目录都会拒绝。无论 `AssetMap`、`Both` 或 `All`，completion 只会在整个命令其余加载/导出步骤成功后写入一次。完成文件不记录绝对输入路径，且失败不会留下最终 completion 文件。
- XML、JSON、MessagePack 与 CABMap 都先写入同目录临时文件并 `Flush(true)`，随后用不覆盖 move 提交；`Both` 将 CABMap 与 AssetMap 放入同一批次，任一 writer 或 rename 失败会回滚本次已提交文件。map 名称只能是单个安全文件名，输出路径还会进行根目录 containment 校验。
- `BuildAssetMap` 与 `BuildBoth` 返回 `Task`，CLI 等待其完成并传播参数、游戏选择、解析、I/O、取消和 writer 异常为非零退出码。completion 命令会启用底层 `AssetsManager.ThrowOnError`，使损坏输入的读取/解析错误不能被日志后继续处理；普通 GUI 保持默认宽容读取，三个 map 构建入口会记录错误并恢复控件状态。
- `AssetStudio.StageB.Tests` 与 `scripts/Test-StageB.ps1` 只验证快照遍历、清理、原子输出、completion 时序、模式校验和 CLI 控制流。它们不含合法 Unity 或 RimWorld 资产 fixture：单文件和单文件目录测试仅证明会进入处理后因 zero-valid 失败，不能证明真实游戏数据的端到端提取结果。

## Stage C canonical map

- `--canonical_map` 接受 `RimWorldWin64_Data` 或其中的单文件、子目录作为输入，且枚举时不跟随 reparse point；输出只包含 `Texture2D` 与 `AudioClip`。记录使用相对根目录、统一 `/` 的 source，固定 camelCase schema、字段类型和字段顺序，按 `sourceFile + classId + pathId` 排序；重复身份、根目录逃逸或缺少必要字段都会失败。
- canonical JSON 不含时间戳或绝对来源路径，可直接进行内容哈希比较；输出目录和 completion 必须位于 `RimWorldWin64_Data` 之外，且现有祖先链不得包含 reparse point。当前 source-lock 只覆盖已选取的 Unity 文件，不代表也不声明完整 124 个游戏数据文件均已锁定；full probe 使用独立的 124 文件 inventory 锁定与审计实际遍历集合。本阶段仅覆盖 RimWorld 当前的 loose serialized/resource 文件；ZIP/Web/Bundle 等容器输入会在解析前明确失败，不会生成可能漏项的 canonical map。

## Stage D 精确选择

- 最终命令为：`AssetStudio.CLI <RimWorldWin64_Data> <payload-dir> --game Normal --selection_manifest <selection.json> --completion <completion.json>`。selection 是 camelCase envelope，包含 `schemaVersion`、固定 `adapterId`、`sourceLockHash`、`upstreamSelectionHash`、`entries` 与 `contentHash`；contentHash 使用不含自身字段、递归按键排序的紧凑 JSON SHA-256，与 Node `stableJsonHash` 对齐。
- 每项按 `sourceFile + classId + pathId` 精确匹配，且校验 expected name/container。未知、重复、expected 不符、少导、多导、输出目录非空和导出失败都会失败。完成文件只在全部成功后原子写入，包含 `adapterId`、selectionHash 和逐项 identity、relativePath、conversion、bytes、sha256。
- CLI 发布明确包含上游已跟踪的 `x86/fmod.dll` 与 `x64/fmod.dll`，因为 AudioClip 转 WAV 会按进程架构从该子目录预加载 FMOD；仍不包含与本阶段无关的 `AssetStudio.FBXNative.dll`。
- Stage D 测试只验证 selection 与 completion 契约，不使用真实 Unity fixture，也不宣称已验证实际 Texture2D/AudioClip 转换。

旧基线中 `SixLabors.ImageSharp 2.1.3` 的 High 与 Moderate 级公告已通过上述依赖升级消除；真实 RimWorld `Texture2D` 探针的 PNG 字节数与 SHA-256 均保持不变。这只证明当前锁定版本和已授权本机数据的兼容性，不把本 fork 扩展声明为可安全处理任意不可信输入。

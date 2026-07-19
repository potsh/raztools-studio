# 受控分叉说明

## 范围与来源

- 上游仓库：`https://github.com/RazTools/Studio.git`
- 本受控基线提交：`e1d7f5301aa015a3386e245312205969f763c9ae`
- 本仓库用于受控构建与审计；任何上游同步、业务行为修改和发布授权均须单独评审。

## 供应链状态

- 上游发布物、NuGet 包和仓库内原生二进制未在此仓库中提供可验证签名链；当前基线按**未签名**处理。
- 受控构建使用 `global.json` 锁定 .NET SDK `8.0.423`，并禁用 SDK roll-forward。
- CLI 锁定为 `net8.0-windows`，其托管引用项目锁定为 `net8.0`；依赖由 `packages.lock.json` 固化，构建时使用 locked restore。
- `scripts/New-SupplyChainMetadata.ps1` 会联网执行 `dotnet restore --locked-mode --no-cache --force --packages <唯一临时目录>`，绝不信任既有全局 NuGet 缓存。每个包只有在临时缓存的 `.nupkg.metadata` `contentHash` 精确匹配 `packages.lock.json`，且原始 `.nupkg` 的 SHA-512 精确匹配 `.nupkg.sha512` 后，才从该 ZIP 内读取 `.nuspec` 和许可证文件。NuGet content hash 与原始包文件 SHA-512 是两个独立校验值，不要求二者相同。任一证据链断裂时该包输出 `NOASSERTION` / `NOT VERIFIED`，不得声称许可证证据；临时 packages 目录仅在本进程 finally 中清理。所有第三方 notices 在人工核验实际许可证文本和再分发义务前均为未完成状态，不得作为完整 notices 发布。

## 构建命令

在仓库根目录以 PowerShell 7 运行，输出目录必须位于仓库外：

```powershell
pwsh -NoProfile -File .\scripts\Build-Release.ps1 -OutputDir D:\__Study\AiProject\project\common\_app\rimworld-rogue\.local\state\rimworld-assets\toolchain\raztools-studio\release
pwsh -NoProfile -File .\scripts\New-SupplyChainMetadata.ps1 -OutputDir D:\__Study\AiProject\project\common\_app\rimworld-rogue\.local\state\rimworld-assets\toolchain\raztools-studio\release-metadata
```

构建脚本执行 locked restore 与 Release、framework-dependent publish，并生成排序稳定的 `SHA256SUMS.json`。`OutputDir` 必须原本不存在；脚本只创建带随机 buildId、规范仓库根和最终输出路径 marker 的 UUID staging 目录，并仅在三项 marker 精确匹配时清理本进程失败 staging。成功时使用不覆盖的目录移动，因此绝不会删除、替换或接管既有 `OutputDir`。该清单包含分叉提交、SDK、目标框架、配置、每个发布文件的相对路径/字节数/SHA-256，以及整个发布目录的 `distributionHash`。

## 已知边界

CLI 项目的 FBX 原生 DLL 由 `AssetStudio.FBXNative` 的 Visual C++ 工程提供，但 PowerShell/.NET CLI 构建不会构建该工程。本基线未包含其 `Win32` 或 `x64` Release 产物时，项目中的复制目标会继续执行，因此发布目录可能缺少 `x86/AssetStudio.FBXNative.dll` 和 `x64/AssetStudio.FBXNative.dll`。这是已知警告边界，不应被解释为 FBX 导出能力已经验证。

NuGet 漏洞审计报告传递依赖 `SixLabors.ImageSharp 2.1.3` 存在 High 与 Moderate 级公告。本阶段只冻结已验证可构建的上游基线，不把它声明为可安全处理任意不可信输入；升级该依赖需要单独验证 Unity 纹理转换兼容性。在完成升级评审前，本 fork 只处理用户已授权的本机 RimWorld 安装数据。

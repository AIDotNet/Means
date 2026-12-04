---
name: release
description: >-
  Standard release workflow for the Means repository. Use whenever the user asks
  to prepare a release, bump version numbers, update CHANGELOG.md, create a
  release commit/tag, or publish a GitHub Release following the x.x.xxxx version
  format (e.g. 1.0.0000, 1.0.0001).
---

# Means Release Workflow

本技能规范 Means 项目的正式版本发布流程，确保所有模块版本号一致、变更日志完整、构建测试通过，并正确创建 Git Tag 与 GitHub Release。

## 版本号规范

- **格式**：`x.x.xxxx`，必须严格匹配正则 `^\d+\.\d+\.\d{4}$`（例如 `1.0.0000`、`1.0.0001`、`1.1.0000`）。
  - 第一段 `x`：主版本号（Major），包含架构级或破坏性变更时递增，递增后其余位归零（如 `2.0.0000`）。
  - 第二段 `x`：次版本号（Minor），包含向后兼容的新特性或里程碑更新时递增，递增后末四位归零（如 `1.1.0000`）。
  - 第三段 `xxxx`：4 位零填充修订号（Build / Patch），常规修复、安全加固或小迭代递增（如 `1.0.0000` -> `1.0.0001`）。
- **Git Tag / GitHub Release 名称**：`v<x.x.xxxx>`（例如 `v1.0.0000`）。
- **各生态兼容说明**：
  - **.NET 服务端与核心库**：通过根目录 `Directory.Build.props` 中的 `<VersionPrefix>` 统一管理；服务端运行时（Console API、OpenTelemetry）通过 `MeansVersion.Current` 读取 `AssemblyInformationalVersionAttribute`，精确输出 `x.x.xxxx`。
  - **C# SDK (`Means.Client`)**：`SDKs/csharp/Means.Client.csproj` 的 `<VersionPrefix>` 同步设为 `x.x.xxxx`。注意 NuGet 打包时会自动去掉第三段前导零（例如 `1.0.0000` 生成 `Means.Client.1.0.0.nupkg`，`1.0.0001` 生成 `Means.Client.1.0.1.nupkg`），`SDKs/csharp/README.md` 中的包名示例由脚本自动同步为 NuGet 规范化后的名称。
  - **TypeScript SDK / Web Console / Docs Site**：各 `package.json` 与 `package-lock.json` 同步写入 `x.x.xxxx`。若未来向公共 npm registry 执行 `npm publish`，需注意 npm registry 强制校验无前导零 SemVer（仅在发布 npm 前按需转换）。

## 统一受控的版本文件清单

所有版本号修改必须通过脚本 [bump-version.mjs](./scripts/bump-version.mjs) 执行，严禁手动零散修改遗漏文件：

1. `Directory.Build.props`（`<VersionPrefix>`）
2. `SDKs/csharp/Means.Client.csproj`（`<VersionPrefix>`）
3. `SDKs/csharp/README.md`（`.nupkg` / `.snupkg` 示例文件名）
4. `SDKs/typescript/package.json`
5. `SDKs/typescript/packages/sdk/package.json`
6. `SDKs/typescript/packages/sdk-node/package.json`（含 `@means/sdk` 依赖版本）
7. `SDKs/typescript/package-lock.json`
8. `SDKs/examples/typescript/package-lock.json`
9. `web/package.json` 与 `web/package-lock.json`
10. `docs-site/package.json` 与 `docs-site/package-lock.json`

---

## 标准发布步骤

严格按以下顺序执行，任何一步失败均应中止并先修复问题。

### 1. 发布前检查（Pre-flight）

1. 确认当前处于目标发布分支（`master`），且工作区干净（待发布的功能/修复改动须已独立提交，不要混在 release commit 中）：
   ```bash
   git status
   git branch --show-current
   ```
2. 拉取远端状态与 Tag，确认目标版本 `v<x.x.xxxx>` 尚未存在：
   ```bash
   git fetch origin --tags
   git tag -l "v<x.x.xxxx>"
   ```
3. 核对上次发布至今的所有提交记录，避免遗漏变更日志：
   ```bash
   # 若已有 tag，使用 git log <last-tag>..HEAD --oneline
   # 若无 tag，使用上一个 "chore: release" 提交作为起点
   git log --oneline -n 30
   ```

### 2. 修改版本号

使用版本脚本批量更新所有受控文件，并执行一致性校验：

```bash
node .agents/skills/release/scripts/bump-version.mjs <x.x.xxxx>
node .agents/skills/release/scripts/bump-version.mjs --check <x.x.xxxx>
```

### 3. 更新版本日志（`CHANGELOG.md`）

1. 打开根目录 `CHANGELOG.md`。
2. 核对 `## Unreleased` 内容与步骤 1 中查出的 git 提交记录，补全遗漏的重要变更（新功能、安全加固、Bug 修复、性能优化、文档/SDK 更新等）。
3. 将本次发布内容归档到新标题下，格式严格为：
   ```markdown
   ## Unreleased

   ## <x.x.xxxx> - YYYY-MM-DD

   ### Highlights / Security / Features / Fixes / Performance ...
   ```
   日期使用发布当日的本地日期 `YYYY-MM-DD`，顶部保留空的 `## Unreleased` 供下一周期使用。

### 4. 构建与全量验证

必须全部通过后才可提交与打 Tag：

```bash
# 1) .NET 全量测试（Release 模式，会同时打包 Means.Client）
dotnet test Means.slnx --configuration Release --nologo

# 2) 验证 C# SDK 打包产物
dotnet pack SDKs/csharp/Means.Client.csproj -c Release --no-build

# 3) 前端 Console 校验与构建
(cd web && npm run lint && npm run build)

# 4) TypeScript SDK 构建（如无 node_modules 先执行 npm ci）
(cd SDKs/typescript && ([ -d node_modules ] || npm ci) && npm run build)

# 5) 再次确认版本号一致性
node .agents/skills/release/scripts/bump-version.mjs --check <x.x.xxxx>
```

注意：`cd web && npm run build` 可能会更新被 Git 跟踪的 `src/Means/wwwroot/index.html`；如果前端源码未变更导致该文件被无意改动，或需要随构建产物同步，请在 `git diff` 中核对确认。

### 5. 提交 Release Commit 与打 Tag

```bash
git status
git diff --stat
git add -A
git commit -m "chore: release <x.x.xxxx>"
git tag -a "v<x.x.xxxx>" -m "Release v<x.x.xxxx>"
```

### 6. 推送并发布 GitHub Release

1. 推送分支与 Tag 到远端：
   ```bash
   git push origin master
   git push origin "v<x.x.xxxx>"
   ```
2. 使用 `CHANGELOG.md` 中 `## <x.x.xxxx>` 对应小节作为 Release Notes，通过 GitHub CLI 发布正式 Release：
   ```bash
   gh release create "v<x.x.xxxx>" \
     --title "v<x.x.xxxx>" \
     --notes-file <extracted-release-notes.md>
   ```
   > 如需随 Release 附带 C# SDK 产物，可在命令末尾附加 `SDKs/csharp/bin/Release/Means.Client.<nugetVer>.nupkg` 和 `SDKs/csharp/bin/Release/Means.Client.<nugetVer>.snupkg`。
3. 推送 Tag 后，`.github/workflows/docker-release.yml` 会自动构建并发布 `linux/amd64` 与 `linux/arm64` Docker 镜像：
   - 始终发布到 `ghcr.io/aidotnet/means:<x.x.xxxx>` 与 `ghcr.io/aidotnet/means:latest`。
   - 若仓库配置了 `DOCKERHUB_USERNAME` / `DOCKERHUB_TOKEN`，同时发布到 `hejiale010426/means:<x.x.xxxx>` 与 `hejiale010426/means:latest`。
   - 补发当前最新版本可执行：`gh workflow run docker-release.yml --ref master -f version=<x.x.xxxx>`；补发历史版本时应追加 `-f push_latest=false`，避免回滚 `latest` 镜像。

### 7. 发布后验收

```bash
gh release view "v<x.x.xxxx>"
gh run list --workflow docker-release.yml --limit 3
git status
git log -n 2 --decorate --oneline
```

确认：
- GitHub Release 页面已发布且非 Draft、非 Pre-release（正式版本）。
- Docker release workflow 成功完成，且目标版本镜像 tag 已发布。
- 远端 `master` 分支与 `v<x.x.xxxx>` Tag 指向同一 release commit。
- 本地工作区干净。

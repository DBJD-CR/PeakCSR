<!-- markdownlint-disable MD029 -->
# 🤝 为 PeakCSR 模组做出贡献

感谢您有兴趣为 **PeakCSR 模组** 做出贡献！无论是修复 Bug，添加新功能，还是改进文档，您的每一次贡献都能让这个项目变得更好。

为了营造一个开放和热情的社区环境，我们采用了 [贡献者契约](CODE_OF_CONDUCT.md) 作为我们的行为准则。请确保您在参与贡献之前，已经阅读并同意遵守它。

在参与贡献之前，请仔细阅读以下指南：

## 📄 提交 Issue

### 🐛 报告 Bug

如果您在使用过程中发现了 Bug，请通过提交 [**Bug 报告**](https://github.com/DBJD-CR/PeakCSR/issues/new?template=bug_report.yml) 来帮助我们。请在提交 Issue 之前：

1. **搜索现有 Issue**：检查是否已经有人报告过类似的问题。
2. **更新到最新版本**：确保您使用的是插件的最新版本，问题可能已经在新版本中修复。
3. **纯净环境复现**：模组对第三方插件有完整性校验，请尽量在仅安装 PCSR 与必需前置的环境中复现一次。

### ✨ 提出功能建议 (Feature)

如果您对插件的未来有任何绝妙的想法，欢迎通过提交 [**功能建议**](https://github.com/DBJD-CR/PeakCSR/issues/new?template=feature_request.yml) 来与我们分享。请详细描述您的想法和它的使用场景。

### ❓ 使用咨询 / 问题讨论 (Discussion)

如果您暂时不能确定这是否是插件 Bug，或者希望就网络与代理、安装配置、规则理解、兼容性排查等问题先进行讨论，欢迎提交 [**使用咨询 / 问题讨论**](https://github.com/DBJD-CR/PeakCSR/issues/new?template=discussion.yml)。

### 📚 文档改进建议 (Docs)

如果您发现 README、反作弊说明、云端部署教程或示例存在错误、缺失或表述不清的问题，欢迎提交 [**文档改进建议**](https://github.com/DBJD-CR/PeakCSR/issues/new?template=docs.yml) 帮助我们持续完善文档体验。

### 🎨 设计 / 交互建议 (Design)

如果您对排位中心、赛后战报、个人档案、PCSR 手册或整体使用体验有改进想法，欢迎提交 [**设计 / 交互建议**](https://github.com/DBJD-CR/PeakCSR/issues/new?template=design.yml) 与我们讨论。

## 💻 代码贡献

我们非常欢迎您直接通过代码来改进这个项目！**对于新功能的添加，请先通过 Issue 等方式讨论。**

标准的贡献流程如下：

### 开发环境准备

0. 确保你要 `开发的功能` 或 `修复的问题` 没有与现有的最新进度重复（先搜 Issue，再看 `dev/*` 分支）。
1. Fork 本仓库到您的 GitHub 账号。
2. 克隆您的 Fork 仓库到本地：

    ```bash
    git clone https://github.com/your-username/PeakCSR.git
    ```

3. 安装工具链：
    - **Windows 10/11**：模组只面向 Windows 构建
    - **.NET SDK 8.0+**：`build.ps1` 依赖 `dotnet msbuild -getProperty`，低版本读不到部署路径
    - **PowerShell 7+**（`pwsh`，随 .NET SDK 或单独安装）
    - **正版《PEAK》**：编译需要游戏的托管 DLL，这是硬性前置

4. 安装前置模组（缺少 `RankedPeak.dll` 会直接编译失败）。在 Thunderstore Mod Manager 或 r2modman 中创建 PEAK 配置档，并安装：

    - `BepInEx-BepInExPack_PEAK-5.4.75301`
    - `PeakCode-PEAK_RANKED-1.6.0`

5. 配置本地游戏与配置档路径。优先级为 **环境变量 > `local.props` > 内置默认值**，任选一种：

    方式 A：在仓库根目录新建 `local.props`（该文件已被 `.gitignore` 忽略，不会误提交）

    ```xml
    <Project>
      <PropertyGroup>
        <GameManagedDir>D:\SteamLibrary\steamapps\common\PEAK\PEAK_Data\Managed</GameManagedDir>
        <ProfileDir>C:\Users\你的用户名\AppData\Roaming\Thunderstore Mod Manager\DataFolder\PEAK\profiles\RANKED</ProfileDir>
      </PropertyGroup>
    </Project>
    ```

    方式 B：设置会话级环境变量

    ```powershell
    $env:PEAK_MANAGED_DIR = "D:\SteamLibrary\steamapps\common\PEAK\PEAK_Data\Managed"
    $env:PEAK_PROFILE_DIR = "C:\Users\你的用户名\AppData\Roaming\Thunderstore Mod Manager\DataFolder\PEAK\profiles\RANKED"
    ```

6. 一键构建并验证环境：

    ```powershell
    .\build.ps1
    ```

    成功标志：`bin\DBJD-CR-PeakCSR-<版本>.zip` 生成，且已自动部署到配置档的 `BepInEx\plugins\DBJD-CR-PeakCSR\`。启动游戏后能打开 `PCSR 1v1` 木牌即代表环境就绪。

7. 如果只想验证代码能编译、不希望改动游戏配置档（例如在无游戏的机器上）：

    ```powershell
    .\build.ps1 -SkipDeploy
    ```

8. 可选：如需同时改动云端逻辑，参考 [`cloudflare/README_DEPLOY.md`]。`wrangler.toml` 含个人 `database_id`，**不入库**，需自行创建。

    ```powershell
    cd cloudflare
    npm install
    npx wrangler dev
    ```

> [!IMPORTANT]
> **改规则必须双端同步**：`shared/rating-rules.json` 是客户端与 Cloudflare Worker 共用的单一事实源。修改后请确认 [`EloEngine.cs`] 与 [`rating.js`] 的取整方式（`MidpointRounding` 与 `Math.round`）、钳制边界与倍率表口径完全一致，否则本地预估分与云端权威分会长期偏差。

### 代码风格

为了保持代码的一致性和可读性，请遵循以下规范：

- **一键检查**：仓库根目录提供 `check.ps1`，**提交 PR 前跑一次即可**，CI 执行的也是同一个脚本：

    ```powershell
    .\check.ps1          # 只检查，不改文件
    .\check.ps1 -Fix     # 自动修复 C# 空白/风格与 JS 格式
    ```

    它会依次检查 C# 空白与缩进、C# 代码风格、`manifest.json` 与 `PluginVersion.g.cs` 的版本一致性，以及云端 JS 的 Prettier 格式与语法。全部通过时返回 `0`，否则返回 `1`。

    可用开关：`-SkipWorker` 跳过云端检查，`-SkipVersion` 跳过版本校验。

- **底层命令**：脚本使用的是 `dotnet format`（随 .NET SDK 自带，无需额外安装），规则全部由仓库根目录的 `.editorconfig` 定义：

    ```powershell
    # PcsrSkipGameRefs 会跳过游戏与前置模组 DLL 引用，无游戏环境也能跑
    $env:PcsrSkipGameRefs = 'true'
    dotnet restore PeakCSR.csproj
    dotnet format whitespace PeakCSR.csproj --verify-no-changes --no-restore
    dotnet format style PeakCSR.csproj --verify-no-changes --no-restore --severity warn
    ```

- **基础规则**：`.editorconfig` 约定了缩进（4 空格）、编码（无 BOM 的 UTF-8）、换行符、大括号位置、空格与 using 排序。
- **命名**：类型与方法使用 `PascalCase`，局部变量与参数使用 `camelCase`，与现有写法保持一致。
- **命名空间**：全部位于 `PeakCSR` 根命名空间下，模块划分跟随目录（`Core` / `Ladder` / `Matchmaking` / `Patches` / `Audio` / `Boot`），避免引入无关命名空间。
- **云端代码**：`cloudflare/` 下的 JavaScript 使用 `prettier` 格式化，`check.ps1` 已包含，也可单独运行 `npx prettier --check src`。

### 提交 Pull Request (PR)

1. **创建分支**：从仓库的最新开发分支，在本项目通常是 `dev/X.X.X` 或 `dev/local` 分支创建一个新的功能分支。

    ```bash
    git checkout -b feat/your-feature-name
    # 或者
    git checkout -b fix/your-bug-fix
    ```

2. **提交更改**

- 编写代码并提交。我们鼓励您使用 AI 进行编码辅助，但请进行基本的 Review，并确保你知道自己在改什么。
- 提交更改时，请使用**简体中文**撰写清晰、描述性的提交信息（推荐遵循 [Conventional Commits](https://www.conventionalcommits.org/) (约定式提交规范)）。
  - `feat`: 新功能
  - `fix`: 修复 Bug
  - `docs`: 文档变更
  - `style`: 代码格式调整（不影响逻辑）
  - `refactor`: 代码重构
  - `perf`: 性能优化
  - `chore`: 杂务

3. **推送到远程**：

    ```bash
    git push origin feat/your-feature-name
    ```

4. **发起 PR**：在 GitHub 上发起 Pull Request，指向目前进度最新的分支，参照模板内容使用**简体中文**详细描述您的更改内容和目的。如果您的更改内容涉及 UI 等视觉效果的调整，请提供截图或视频演示等信息。
5. **代码审查**：等待维护者审查您的代码。如果有修改建议，请及时响应并更新代码。

> [!TIP]
> 提交 PR 前和进行开发时与仓库维护者提前交流可以提高你的 PR 被合并的概率 :)

## 📝 文档贡献

文档与代码同样重要。如果您发现 `README.md`、`CHANGELOG.md` 或其他文档中有错别字、表述不清或过时的内容，欢迎直接提交 PR 进行修正。

---

## ❤️ 特别感谢

感谢所有为 PeakCSR 做出任何形式贡献的个人、团体，包括但不限于：

- [@wuhuly](https://github.com/wuhuly) 为模组反馈并测试出了大量 Bug。
- @绳斤，[@猫尾的草。](https://github.com/fonystar) 在模组的早期开发中协助进行了大量测试。@Kiartge 提供部分 Bug 复现手段。
- [@cafeawa](https://github.com/cafeawa) 为模组提供网络中转和网站门面服务资源。
- 所有为 PeakCSR 提供建议和反馈的朋友。

🤖 以及我最好的 AI 朋友们:

- @DeepSeek-v4.1-flash 1017
- @Gemini-4-Argon
- @GLM 5.3 Flash
- @K3.1 Pro
- @K2.8 Preview

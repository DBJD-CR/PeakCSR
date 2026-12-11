[CmdletBinding()]
param(
    # 跳过图标生成、Profile 部署、音效部署与 mods.yml 同步, 仅编译并打出 Thunderstore zip
    [switch]$SkipDeploy,
    # 无游戏 DLL 环境的轻量模式: 不编译, 只校验 csproj 求值与版本号生成链路
    [switch]$SkipGameRefs,
    # 开发构建: 定义 PCSR_DEV, 把实时日志窗口等诊断工具编进 dll。
    # 仅供本地排障, 该模式下不产出 Thunderstore zip (含调试代码, 禁止上传)
    [switch]$Dev
)

$ErrorActionPreference = "Stop"
$ProjectRoot = $PSScriptRoot

# 用 MSBuild 自己的求值结果读取 ProfileDir (需要 .NET SDK 8+ 的 -getProperty)
# 这段必须定义在 $ErrorActionPreference 生效后的脚本顶部; 失败时安静返回空串交给兜底
function Get-MsBuildProfileDir {
    param([string]$ProjectFile)
    if (-not (Test-Path $ProjectFile)) { return "" }
    try {
        $value = & dotnet msbuild $ProjectFile -nologo -v:q -getProperty:ProfileDir 2>$null
        if ($LASTEXITCODE -ne 0) { return "" }
        if ($null -eq $value) { return "" }
        return ([string]$value).Trim()
    }
    catch {
        return ""
    }
}

# 游戏运行时 DLL 会被进程锁定, 复制会抛 IOException; 这里做带提示的重试
function Copy-WithRetry {
    param([string]$Source, [string]$Target, [int]$Retries = 15)
    for ($i = 1; $i -le $Retries; $i++) {
        try {
            Copy-Item -Path $Source -Destination $Target -Force -ErrorAction Stop
            return
        }
        catch {
            if ($i -eq $Retries) { throw }
            if ($i -eq 1) {
                Write-Host "[PeakCSR] 目标文件被占用 (游戏可能在运行), 等待释放..." -ForegroundColor DarkYellow
            }
            Start-Sleep -Milliseconds 700
        }
    }
}
$BinDir      = Join-Path $ProjectRoot "bin"
$csproj      = Join-Path $ProjectRoot "PeakCSR.csproj"

# 无游戏环境: 只跑 GeneratePluginVersion, 验证 manifest.json -> PluginVersion.g.cs 链路
if ($SkipGameRefs) {
    Write-Host "[PeakCSR] 跳过游戏引用, 仅校验版本生成链路..." -ForegroundColor Cyan
    & dotnet msbuild $csproj -nologo -v:minimal -t:GeneratePluginVersion -p:PcsrSkipGameRefs=true
    if ($LASTEXITCODE -ne 0) {
        throw "版本生成失败 (exit code: $LASTEXITCODE)"
    }
    Write-Host "[PeakCSR] 版本文件已生成: src\Boot\PluginVersion.g.cs" -ForegroundColor Green
    return
}

# Profile 路径必须是 MSBuild 实际求值出来的那个
$ProfileRoot = $env:PEAK_PROFILE_DIR
if ([string]::IsNullOrWhiteSpace($ProfileRoot)) {
    $ProfileRoot = Get-MsBuildProfileDir $csproj
}
if ([string]::IsNullOrWhiteSpace($ProfileRoot)) {
    # 兜底: MSBuild 不可用 (例如尚未安装 SDK) 时才退回文本匹配
    $propsFile = Join-Path $ProjectRoot "local.props"
    if (Test-Path $propsFile) {
        Get-Content $propsFile | ForEach-Object {
            if ($_ -match "<ProfileDir>(.+)</ProfileDir>") {
                # local.props 是 XML: 路径里的 & 会写成 &, 必须按 XML 解码后再用
                $ProfileRoot = [System.Net.WebUtility]::HtmlDecode($Matches[1].Trim())
            }
        }
    }
}
if ([string]::IsNullOrWhiteSpace($ProfileRoot)) {
    $ProfileRoot = "C:\Users\ASUS\AppData\Roaming\Thunderstore Mod Manager\DataFolder\PEAK\profiles\RANKED"
}

# 作者名改为个人 (Thunderstore 显示为 "PeakCSR vX by DBJD-CR")
$AuthorName  = "DBJD-CR"
$PackageName = "$AuthorName-PeakCSR"

# 版本号以 manifest.json 为唯一真相源, 避免多处硬编码不一致
$manifestPath = Join-Path $ProjectRoot "manifest.json"
$manifest = Get-Content -Path $manifestPath -Raw | ConvertFrom-Json
$Version = [string]$manifest.version_number
if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "manifest.json 缺少 version_number 字段"
}
$parts = $Version.Split('.')
$VerMajor = [int]$parts[0]
$VerMinor = [int]$parts[1]
$VerPatch = if ($parts.Length -gt 2) { [int]$parts[2] } else { 0 }
Write-Host "[PeakCSR] 目标版本 (来自 manifest.json): $Version" -ForegroundColor Cyan

$LegacyDirs  = @(
    (Join-Path $ProfileRoot "BepInEx\plugins\PeakCSR"),
    (Join-Path $ProfileRoot "BepInEx\plugins\PancakesLabs-PeakCSR")
)
$DeployDir   = Join-Path $ProfileRoot "BepInEx\plugins\$PackageName"

New-Item -ItemType Directory -Force -Path $BinDir | Out-Null
if (-not $SkipDeploy) {
    New-Item -ItemType Directory -Force -Path $DeployDir | Out-Null

    # 清理旧的组织名部署目录, 避免管理器里出现重复条目
    #
    # 注意: 绝不能 Remove-Item -Recurse 整个目录!
    # 只删"本 mod 的部署产物", 目录里其它文件一律保留。
    $DeployArtifacts = @("PeakCSR.dll", "manifest.json", "README.md", "icon.png")
    # 音效目录整体替换: 它完全由本仓库的 assets/sfx 派生, 不存在玩家数据
    $DeployDirs = @("audio")
    foreach ($dir in $LegacyDirs) {
        if (Test-Path $dir) {
            foreach ($artifact in $DeployArtifacts) {
                $file = Join-Path $dir $artifact
                if (Test-Path $file) { Remove-Item -Path $file -Force }
            }
            foreach ($sub in $DeployDirs) {
                $subDir = Join-Path $dir $sub
                if (Test-Path $subDir) { Remove-Item -Path $subDir -Recurse -Force }
            }
            # 目录彻底空了才删目录, 有残留数据 (存档等) 就留着并提示
            if (-not (Get-ChildItem $dir -Force)) {
                Remove-Item -Path $dir -Force
                Write-Host "[PeakCSR] Removed empty legacy deploy dir: $dir" -ForegroundColor DarkYellow
            }
            else {
                Write-Host "[PeakCSR] 旧目录仍有数据, 已保留: $dir" -ForegroundColor DarkYellow
            }
        }
    }
}

$outDll = Join-Path $BinDir "PeakCSR.dll"

Write-Host "[PeakCSR] Building with modern .NET SDK..." -ForegroundColor Cyan
$buildArgs = @($csproj, "-c", "Release", "-o", $BinDir, "--nologo", "-v", "minimal")
# PCSR_DEV 只在开发构建里注入, csproj 内部按追加方式合并到 DefineConstants
if ($Dev) { $buildArgs += "-p:PcsrDevBuild=true" }
& dotnet build @buildArgs
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code: $LASTEXITCODE"
}
if ($Dev) {
    Write-Host "[PeakCSR] 开发构建: 已定义 PCSR_DEV (含实时日志窗口)" -ForegroundColor DarkYellow
}

# 1. 生成专属图标
# 判定依据是 logo.ps1 的内容哈希, 而不是 icon.png 是否存在:
# 只要绘制脚本被改过 (哪怕 icon.png 还躺在那里), 就必须重新生成
$iconPath   = Join-Path $ProjectRoot "icon.png"
$logoScript = Join-Path $ProjectRoot "logo.ps1"
$logoStamp  = Join-Path $ProjectRoot ".logo.stamp"

if ((-not $SkipDeploy) -and (Test-Path $logoScript)) {
    $logoHash = (Get-FileHash $logoScript -Algorithm SHA256).Hash
    $stampHash = ""
    if (Test-Path $logoStamp) {
        $stampHash = (Get-Content $logoStamp -Raw -ErrorAction SilentlyContinue)
        if ($null -ne $stampHash) { $stampHash = $stampHash.Trim() }
    }

    if ((Test-Path $iconPath) -and ($stampHash -eq $logoHash)) {
        Write-Host "[PeakCSR] 图标已是最新 (logo.ps1 未变更)" -ForegroundColor DarkGray
    }
    else {
        if (Test-Path $iconPath) {
            Write-Host "[PeakCSR] 检测到 logo.ps1 变更, 重新生成图标..." -ForegroundColor Cyan
        }
        & powershell -NoProfile -ExecutionPolicy Bypass -File $logoScript
        if ($LASTEXITCODE -ne 0) {
            throw "logo.ps1 执行失败 (exit code: $LASTEXITCODE), 图标未更新"
        }
        if (-not (Test-Path $iconPath)) {
            throw "logo.ps1 执行完毕但没有产出 icon.png"
        }
        Set-Content -Path $logoStamp -Value $logoHash -NoNewline -Encoding ASCII
        Write-Host "[PeakCSR] 图标已重新生成并写入版本标记" -ForegroundColor Green
    }
}

# 2. 部署到 Thunderstore Profile
# 原版道具基线: VanillaItemBaseline 按"插件目录/vanilla-items.json"解析, 缺了只是不判定
$VanillaItemsSource = Join-Path $ProjectRoot "shared\vanilla-items.json"

# 音效文件: PcsrSfx 按 "插件 dll 同目录/audio/" 解析, 目录名不能改
$SfxSourceDir = Join-Path $ProjectRoot "assets\sfx"
$SfxTargetDir = Join-Path $DeployDir "audio"
# 打包用的音效来源: 跳过部署时直接从仓库取, 部署时用已同步好的 audio/
$SfxPackSource = if ($SkipDeploy) { $SfxSourceDir } else { $SfxTargetDir }

if (-not $SkipDeploy) {
    Copy-WithRetry -Source $outDll -Target (Join-Path $DeployDir "PeakCSR.dll")
    Copy-Item -Path $manifestPath -Destination (Join-Path $DeployDir "manifest.json") -Force
    Copy-Item -Path (Join-Path $ProjectRoot "README.md") -Destination (Join-Path $DeployDir "README.md") -Force
    if (Test-Path $iconPath) {
        Copy-Item -Path $iconPath -Destination (Join-Path $DeployDir "icon.png") -Force
    }
    if (Test-Path $VanillaItemsSource) {
        Copy-Item -Path $VanillaItemsSource -Destination (Join-Path $DeployDir "vanilla-items.json") -Force
    }

    if (Test-Path $SfxSourceDir) {
        if (Test-Path $SfxTargetDir) { Remove-Item -Path $SfxTargetDir -Recurse -Force }
        New-Item -ItemType Directory -Force -Path $SfxTargetDir | Out-Null
        $sfxFiles = Get-ChildItem -Path $SfxSourceDir -File |
            Where-Object { $_.Extension -in @(".ogg", ".mp3", ".wav") }
        foreach ($sfx in $sfxFiles) {
            Copy-Item -Path $sfx.FullName -Destination (Join-Path $SfxTargetDir $sfx.Name) -Force
        }
        Write-Host "[PeakCSR] 已部署 $($sfxFiles.Count) 个音效文件到 audio/"
    }
}

# 3. 打包标准 Thunderstore .zip
# 开发构建含调试工具, Thunderstore 明确拒收, 这里直接不放行
if ($Dev) {
    Write-Host "[PeakCSR] 已跳过 Thunderstore 打包 (-Dev 构建仅供本地调试, 禁止上传)" -ForegroundColor DarkYellow
    return
}
$zipPath = Join-Path $BinDir "$PackageName-$Version.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
$tempPack = Join-Path $BinDir "_pack_temp"
if (Test-Path $tempPack) { Remove-Item $tempPack -Recurse -Force }
New-Item -ItemType Directory -Force -Path $tempPack | Out-Null
Copy-WithRetry -Source $outDll -Target (Join-Path $tempPack "PeakCSR.dll")
Copy-Item -Path $manifestPath -Destination (Join-Path $tempPack "manifest.json") -Force
Copy-Item -Path (Join-Path $ProjectRoot "README.md") -Destination (Join-Path $tempPack "README.md") -Force
if (Test-Path $iconPath) {
    Copy-Item -Path $iconPath -Destination (Join-Path $tempPack "icon.png") -Force
}
# 原版道具基线一起打包
if (Test-Path $VanillaItemsSource) {
    Copy-Item -Path $VanillaItemsSource -Destination (Join-Path $tempPack "vanilla-items.json") -Force
}
# 音效目录必须一起打包, 否则玩家装上后完全没声音
if (Test-Path $SfxPackSource) {
    Copy-Item -Path $SfxPackSource -Destination (Join-Path $tempPack "audio") -Recurse -Force
}

# 打包硬自检: 缺任何一个必需文件立即失败
if (-not (Test-Path $VanillaItemsSource)) {
    throw "打包中止: 缺少 $VanillaItemsSource"
}
$RequiredArtifacts = @("PeakCSR.dll", "manifest.json", "README.md", "vanilla-items.json")
foreach ($artifact in $RequiredArtifacts) {
    if (-not (Test-Path (Join-Path $tempPack $artifact))) {
        throw "打包中止: zip 缺少必需文件 $artifact"
    }
}
if (-not (Test-Path (Join-Path $tempPack "audio"))) {
    throw "打包中止: zip 缺少 audio 目录"
}

Compress-Archive -Path "$tempPack\*" -DestinationPath $zipPath -Force
Remove-Item $tempPack -Recurse -Force

# 4. 同步 Thunderstore Profile 的 mods.yml (仅本地部署时)
$modsYmlPath = Join-Path $ProfileRoot "mods.yml"
if ((-not $SkipDeploy) -and (Test-Path $modsYmlPath)) {
    $modsContent = Get-Content -Path $modsYmlPath -Raw

    # 旧组织名条目: 先整体改名为个人条目, 后续统一同步字段
    if ($modsContent -match "name:\s*PancakesLabs-PeakCSR") {
        $modsContent = $modsContent -replace "(?m)^(\s*)name:\s*PancakesLabs-PeakCSR", "`$1name: $PackageName"
        $modsContent = $modsContent -replace "(?m)^(\s*)authorName:\s*PancakesLabs", "`$1authorName: $AuthorName"
        Write-Host "[PeakCSR] mods.yml 旧条目已更名为 $PackageName" -ForegroundColor Yellow
    }

    if ($modsContent -match "name:\s*$([regex]::Escape($PackageName))") {
        # 已存在条目: 就地同步 authorName / websiteUrl / versionNumber 三行
        $lines = $modsContent -split "`r?`n"
        $entryStart = -1
        for ($i = 0; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match "name:\s*$([regex]::Escape($PackageName))\s*$") { $entryStart = $i; break }
        }
        if ($entryStart -ge 0) {
            # 找到本条目内的 versionNumber 段并重写数字
            $verIdx = -1
            for ($i = $entryStart; $i -lt [Math]::Min($entryStart + 40, $lines.Count); $i++) {
                if ($lines[$i] -match "^\s*versionNumber:\s*$") { $verIdx = $i; break }
            }
            if ($verIdx -ge 0) {
                for ($k = $verIdx + 1; $k -lt [Math]::Min($verIdx + 4, $lines.Count); $k++) {
                    if ($lines[$k] -match "^(\s*)major:\s*\d+")     { $lines[$k] = "$($Matches[1])major: $VerMajor" }
                    elseif ($lines[$k] -match "^(\s*)minor:\s*\d+") { $lines[$k] = "$($Matches[1])minor: $VerMinor" }
                    elseif ($lines[$k] -match "^(\s*)patch:\s*\d+") { $lines[$k] = "$($Matches[1])patch: $VerPatch" }
                }
            }
            # 顺带修正作者名与仓库地址
            for ($i = $entryStart; $i -lt [Math]::Min($entryStart + 40, $lines.Count); $i++) {
                if ($lines[$i] -match "^(\s*)authorName:")  { $lines[$i] = "$($Matches[1])authorName: $AuthorName" }
                if ($lines[$i] -match "^(\s*)websiteUrl:")  { $lines[$i] = "$($Matches[1])websiteUrl: https://github.com/$AuthorName/PeakCSR" }
            }
            Set-Content -Path $modsYmlPath -Value ($lines -join "`r`n") -Encoding UTF8
            Write-Host "[PeakCSR] mods.yml 已同步: author=$AuthorName, version=$Version" -ForegroundColor Yellow
        }
    }
    else {
        # 版本号与依赖关系全部来自 manifest.json, 禁止在此硬编码
        $depLines = @()
        if ($null -ne $manifest.dependencies) {
            foreach ($dep in $manifest.dependencies) {
                $depLines += "    - $dep"
            }
        }
        $entry = @"
- manifestVersion: 1
  name: $PackageName
  authorName: $AuthorName
  websiteUrl: https://github.com/DBJD-CR/PeakCSR
  displayName: PeakCSR
  description: >-
    PCSR 1v1 Live Ranked extension for PEAK RANKED. Real-time same-seed 1v1
    matchmaking, Sudden Death rulesets, WebSocket ELO handshake, and native UI.
  gameVersion: '0'
  networkMode: both
  packageType: other
  installMode: managed
  installedAtTime: 1792750000000
  loaders: []
  dependencies:
$($depLines -join "`r`n")
  incompatibilities: []
  optionalDependencies: []
  versionNumber:
    major: $VerMajor
    minor: $VerMinor
    patch: $VerPatch
  enabled: true
  onlineSource: false
  trustedPackage: false
"@
        Add-Content -Path $modsYmlPath -Value $entry -Encoding UTF8
        Write-Host "[PeakCSR] Registered $PackageName into Thunderstore mods.yml!" -ForegroundColor Yellow
    }
}

if ($SkipDeploy) {
    Write-Host "[PeakCSR] 已跳过部署 (SkipDeploy)" -ForegroundColor DarkYellow
    Write-Host "[PeakCSR] Thunderstore Zip ready at: $zipPath" -ForegroundColor Green
}
else {
    Write-Host "[PeakCSR] Built & deployed to $DeployDir" -ForegroundColor Green
    Write-Host "[PeakCSR] Thunderstore Zip ready at: $zipPath" -ForegroundColor Green
}

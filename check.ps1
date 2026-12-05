[CmdletBinding()]
param(
    # 就地修复 C# 格式问题（默认只检查，不改文件）
    [switch]$Fix,
    # 跳过云端 cloudflare/ 的 JS 检查
    [switch]$SkipWorker,
    # 跳过 manifest.json 与 PluginVersion.g.cs 的版本一致性校验
    [switch]$SkipVersion
)

$ErrorActionPreference = "Stop"
$ProjectRoot = $PSScriptRoot
$csproj      = Join-Path $ProjectRoot "PeakCSR.csproj"
$manifestPth = Join-Path $ProjectRoot "manifest.json"
$versionFile = Join-Path $ProjectRoot "src\Boot\PluginVersion.g.cs"
$workerDir   = Join-Path $ProjectRoot "cloudflare"

# 无游戏 DLL 环境下可选的跳过引用, 只在本脚本的 dotnet 调用里显式传参
$SkipRefsArg = "-p:PcsrSkipGameRefs=true"

$script:failed = $false

function Write-Step([string]$Text) {
    Write-Host ""
    Write-Host "[PeakCSR] $Text" -ForegroundColor Cyan
}
function Write-Ok([string]$Text) {
    Write-Host "  OK  $Text" -ForegroundColor Green
}
function Write-Bad([string]$Text) {
    Write-Host "  FAIL  $Text" -ForegroundColor Red
    $script:failed = $true
}
function Write-Skip([string]$Text) {
    Write-Host "  --  $Text" -ForegroundColor DarkGray
}

# 外部环境残留检测
if ($env:PcsrSkipGameRefs) {
    Write-Host ""
    Write-Host "[PeakCSR] 检测到当前终端残留 PcsrSkipGameRefs=$env:PcsrSkipGameRefs" -ForegroundColor Yellow
    Write-Host "          该变量会让后续 dotnet build 跳过游戏引用 (满屏 CS0246), 已自动清除。" -ForegroundColor Yellow
    Write-Host "          注意: 只影响本脚本进程, 其他已打开的终端需自行重新打开。" -ForegroundColor DarkGray
    Remove-Item Env:\PcsrSkipGameRefs -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------- C# 格式
Write-Step "C# 空白与缩进 (dotnet format whitespace)"

# restore 时显式跳过游戏引用: 仓库不含游戏 DLL
# 注意 dotnet format 用 --no-restore 继承这份结果, 不会再触发一次带引用的 restore
dotnet restore $csproj --nologo -v q $SkipRefsArg | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Bad "dotnet restore 失败, 请检查 .NET SDK 是否已安装"
    Write-Host ""
    Write-Host "[PeakCSR] 检查中断" -ForegroundColor Red
    exit 1
}

if ($Fix) {
    dotnet format whitespace $csproj --no-restore
    if ($LASTEXITCODE -eq 0) { Write-Ok "已就地修复空白与缩进" } else { Write-Bad "dotnet format whitespace 执行失败" }
}
else {
    dotnet format whitespace $csproj --verify-no-changes --no-restore
    if ($LASTEXITCODE -eq 0) { Write-Ok "空白与缩进无问题" } else { Write-Bad "存在空白或缩进问题, 可用 -Fix 修复" }
}

# ---------------------------------------------------------------- C# 风格
Write-Step "C# 代码风格 (dotnet format style)"

if ($Fix) {
    dotnet format style $csproj --no-restore --severity warn
    if ($LASTEXITCODE -eq 0) { Write-Ok "已就地修复风格问题" } else { Write-Bad "dotnet format style 执行失败" }
}
else {
    dotnet format style $csproj --verify-no-changes --no-restore --severity warn
    if ($LASTEXITCODE -eq 0) { Write-Ok "代码风格无问题" } else { Write-Bad "存在代码风格问题, 可用 -Fix 修复" }
}

# ---------------------------------------------------------------- 版本一致性
if (-not $SkipVersion) {
    Write-Step "版本号一致性 (manifest.json -> PluginVersion.g.cs)"

    if (-not (Test-Path $manifestPth)) {
        Write-Bad "找不到 manifest.json"
    }
    elseif (-not (Test-Path $versionFile)) {
        Write-Bad "找不到 src\Boot\PluginVersion.g.cs, 请先运行 tools\gen-version.ps1"
    }
    else {
        $manifest = Get-Content $manifestPth -Raw | ConvertFrom-Json
        $version  = [string]$manifest.version_number
        if ($version -notmatch "^\d+\.\d+\.\d+$") {
            Write-Bad "manifest.json 的 version_number 不是 x.y.z 格式: '$version'"
        }
        else {
            $generated = Get-Content $versionFile -Raw
            if ($generated -match [regex]::Escape('Version = "' + $version + '"')) {
                Write-Ok "版本 $version 已同步"
            }
            else {
                Write-Bad "PluginVersion.g.cs 与 manifest.json ($version) 不一致, 请运行 tools\gen-version.ps1"
            }
        }
    }
}
else {
    Write-Step "版本号一致性"
    Write-Skip "已跳过 (-SkipVersion)"
}

# ---------------------------------------------------------------- 云端 Worker
if (-not $SkipWorker) {
    Write-Step "云端 Worker (prettier + 语法)"

    if (-not (Test-Path (Join-Path $workerDir "package.json"))) {
        Write-Skip "未找到 cloudflare/package.json, 跳过"
    }
    elseif (-not (Get-Command node -ErrorAction SilentlyContinue)) {
        Write-Skip "未安装 Node.js, 跳过云端检查"
    }
    else {
        Push-Location $workerDir
        try {
            # 有本地依赖时用已安装的 prettier, 否则临时拉取; 避免污染 package.json
            $localPrettier = Test-Path (Join-Path $workerDir "node_modules\prettier")
            if ($localPrettier) {
                $prettierArgs = @("prettier")
            }
            else {
                $prettierArgs = @("--yes", "prettier@3")
            }

            if ($Fix) {
                & npx @prettierArgs --write src
                if ($LASTEXITCODE -eq 0) { Write-Ok "已就地格式化 JS" } else { Write-Bad "prettier --write 执行失败" }
            }
            else {
                & npx @prettierArgs --check src
                if ($LASTEXITCODE -eq 0) { Write-Ok "JS 格式符合 prettier" } else { Write-Bad "存在 JS 格式问题, 可用 -Fix 修复" }
            }

            # node --check 只做语法解析, 不执行模块
            $syntaxBad = 0
            Get-ChildItem -Path (Join-Path $workerDir "src") -Recurse -Filter *.js -File | ForEach-Object {
                node --check $_.FullName 2>&1 | Out-Null
                if ($LASTEXITCODE -ne 0) {
                    Write-Bad "语法错误: $($_.FullName.Substring($ProjectRoot.Length + 1))"
                    $syntaxBad++
                }
            }
            if ($syntaxBad -eq 0) { Write-Ok "JS 语法全部通过" }
        }
        finally {
            Pop-Location
        }
    }
}
else {
    Write-Step "云端 Worker"
    Write-Skip "已跳过 (-SkipWorker)"
}

# ---------------------------------------------------------------- 汇总
Write-Host ""
if ($script:failed) {
    Write-Host "[PeakCSR] 检查未通过" -ForegroundColor Red
    if (-not $Fix) {
        Write-Host "          运行 .\check.ps1 -Fix 可自动修复格式问题" -ForegroundColor Yellow
    }
    exit 1
}

Write-Host "[PeakCSR] 全部检查通过" -ForegroundColor Green
exit 0

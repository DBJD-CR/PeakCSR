#requires -Version 7.0
<#
.SYNOPSIS
  打包当前 manifest.json 版本的 PeakCSR 安装包，更新门户 releases.json，并同步到 VPS 下载镜像目录与 GitHub Releases。
.DESCRIPTION
  - zip 上传到 VPS 的 /var/www/pcsr-releases/（独立于 /var/www/pcsr/，不会被 website/deploy.sh 的 rsync --delete 删除）
  - 只有显式传 -SyncMirror 才会上传 zip 到 VPS；传 -UploadGitHub 才会用 gh 上传附件到 GitHub Release（没有 Release 会自动创建）
.PARAMETER SkipBuild
  不重新编译，直接使用 bin/DBJD-CR-PeakCSR-<version>.zip（若不存在则报错）
.PARAMETER SyncMirror
  上传 zip 到 VPS 镜像目录（默认主机 38.65.95.65:2222，用户 dbjd）
.PARAMETER UploadGitHub
  使用 gh CLI 上传 zip 到 GitHub Release v<version>
.PARAMETER EntryText
  可选的新版本一句话更新说明（可多次传入）；不传则保留 entries 为空，待后续统一整理
.EXAMPLE
  pwsh -File tools/publish-release.ps1 -SyncMirror -UploadGitHub
.EXAMPLE
  pwsh -File tools/publish-release.ps1 -SkipBuild -SyncMirror -EntryText "修复某某问题"
#>
param(
    [switch]$SkipBuild,
    [switch]$SyncMirror,
    [switch]$UploadGitHub,
    [string[]]$EntryText = @(),
    [string]$RemoteHost = "38.65.95.65",
    [string]$RemoteUser = "dbjd",
    [int]$RemotePort = 2222,
    [string]$SshKey = ""
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($SshKey)) {
    $defaultKey = Join-Path $env:USERPROFILE ".ssh/id_ed25519"
    $pcKey = Join-Path $env:USERPROFILE ".ssh/id_ed25519_pc"
    if (Test-Path $defaultKey) { $SshKey = $defaultKey } else { $SshKey = $pcKey }
}
if (-not (Test-Path $SshKey) -and $env:PCSR_SSH_KEY) {
    $SshKey = $env:PCSR_SSH_KEY
}

$manifestPath = Join-Path $Root "manifest.json"
$manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
$version = [string]$manifest.version_number
if ($version -notmatch '^\d+\.\d+\.\d+$') {
    throw "manifest.json version_number 格式异常: $version"
}

if (-not $SkipBuild) {
    & (Join-Path $Root "build.ps1") -SkipDeploy
    if ($LASTEXITCODE -ne 0) { throw "build.ps1 执行失败" }
}

$zipPath = Join-Path $Root "bin/DBJD-CR-PeakCSR-$version.zip"
if (-not (Test-Path $zipPath)) { throw "找不到安装包: $zipPath" }

$size = (Get-Item $zipPath).Length
$sha = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
$fileName = Split-Path $zipPath -Leaf

$catalogPath = Join-Path $Root "website/assets/releases.json"
$catalog = Get-Content $catalogPath -Raw | ConvertFrom-Json
$existing = @($catalog.releases | Where-Object { $_.version -eq $version }) | Select-Object -First 1

if ($null -ne $existing) {
    $existing.size = $size
    $existing.sha256 = $sha
    $existing.mirror = [bool]$SyncMirror -or [bool]$existing.mirror
    if ($EntryText.Count -gt 0) {
        $existing.entries = @($EntryText | ForEach-Object { [pscustomobject]@{ type = "feature"; text = $_ } })
    }
} else {
    $entryObj = [pscustomobject]@{
        version     = $version
        date        = (Get-Date -Format "yyyy-MM-dd")
        size        = $size
        sha256      = $sha
        mirror      = [bool]$SyncMirror
        githubAsset = "https://github.com/DBJD-CR/PeakCSR/releases/download/v$version/$fileName"
        releaseUrl  = "https://github.com/DBJD-CR/PeakCSR/releases/tag/v$version"
        summary     = ""
        entries     = @($EntryText | ForEach-Object { [pscustomobject]@{ type = "feature"; text = $_ } })
    }
    $newList = @($entryObj) + @($catalog.releases | Where-Object { $_.version -ne $version })
    $catalog.releases = $newList
}
$catalog.updatedAt = Get-Date -Format "yyyy-MM-dd"
$catalog.dependencies = @($manifest.dependencies)

# 深拷贝为纯 JSON 友好的对象并写回（PSCustomObject 属性顺序稳定）
$jsonText = $catalog | ConvertTo-Json -Depth 10
[IO.File]::WriteAllText($catalogPath, $jsonText + "`n", (New-Object Text.UTF8Encoding $false))
Write-Host "[publish] 已更新 $catalogPath : v$version ($([math]::Round($size/1MB,2)) MB, sha256=$($sha.Substring(0,12))...)" -ForegroundColor Cyan

if ($SyncMirror) {
    if (-not (Test-Path $SshKey)) { throw "找不到 SSH 私钥 $SshKey，请通过 -SshKey 或环境变量 PCSR_SSH_KEY 指定" }
    $sshBase = @("-p", "$RemotePort", "-i", $SshKey, "-o", "IdentitiesOnly=yes", "-o", "StrictHostKeyChecking=accept-new")
    & scp @("-P", "$RemotePort", "-i", $SshKey, "-o", "IdentitiesOnly=yes") $zipPath "${RemoteUser}@${RemoteHost}:/tmp/$fileName"
    if ($LASTEXITCODE -ne 0) { throw "scp 上传临时目录失败" }
    & ssh @sshBase "$RemoteUser@$RemoteHost" "mv -f /tmp/$fileName /var/www/pcsr-releases/$fileName && chmod 0644 /var/www/pcsr-releases/$fileName"
    if ($LASTEXITCODE -ne 0) { throw "移动安装包到 /var/www/pcsr-releases 失败（请确认该目录属主为 $RemoteUser）" }
    Write-Host "[publish] 已同步到 VPS /var/www/pcsr-releases/$fileName" -ForegroundColor Green
}

if ($UploadGitHub) {
    gh release view "v$version" --repo DBJD-CR/PeakCSR 2>$null
    if ($LASTEXITCODE -ne 0) {
        gh release create "v$version" --repo DBJD-CR/PeakCSR --title "PeakCSR v$version" --notes "PCSR 安装包 v$version。全量更新日志请访问门户更新日志页面查看。" $zipPath
    } else {
        gh release upload "v$version" --repo DBJD-CR/PeakCSR --clobber $zipPath
    }
    if ($LASTEXITCODE -ne 0) { throw "gh 上传 Release 附件失败" }
    Write-Host "[publish] 已上传 GitHub Release v$version" -ForegroundColor Green
}

Write-Host "[publish] 完成。记得重新部署 website/ 让新的 releases.json 生效。" -ForegroundColor Yellow

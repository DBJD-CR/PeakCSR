# PeakCSR Ladder Admin CLI (PowerShell)
#
# NOTE: This file is intentionally ASCII-only so Windows PowerShell 5.1
#       parses it correctly regardless of file encoding.
#
# Setup:
#   $env:PCSR_ADMIN_TOKEN = '<your ADMIN_TOKEN>'
#
# Usage (run from repo root):
#   .\tools\pcsr-admin.ps1 -Action recent
#   .\tools\pcsr-admin.ps1 -Action recent -VerifyMethod reporter_self_win_unverified
#   .\tools\pcsr-admin.ps1 -Action void -MatchKey "ABC123|123456789" -Note "opponent left"
#   .\tools\pcsr-admin.ps1 -Action void -InviteCode ABC123 -Seed 123456789
#   .\tools\pcsr-admin.ps1 -Action set-elo -SteamId 7656119xxxxxxxxxx -Elo 1500
#   .\tools\pcsr-admin.ps1 -Action set-nickname -SteamId 7656119xxxxxxxxxx -Nickname "NewName"
#   .\tools\pcsr-admin.ps1 -Action set-nickname -SteamId 7656119xxxxxxxxxx -ClearNickname
#   .\tools\pcsr-admin.ps1 -Action list-pbs -SteamId 7656119xxxxxxxxxx
#   .\tools\pcsr-admin.ps1 -Action delete-pb -SteamId 7656119xxxxxxxxxx -Category 3 -SubKey 4
#   .\tools\pcsr-admin.ps1 -Action reset
#   .\tools\pcsr-admin.ps1 -Action wipe

param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("recent", "void", "purge-non-pcsr", "set-elo", "set-nickname", "list-pbs", "delete-pb", "reset", "wipe")]
    [string]$Action,

    # Worker root URL (official priority relay by default)
    [string]$BaseUrl = "https://pcsr.dbjd.cafenya.top",

    # Admin token; falls back to env var PCSR_ADMIN_TOKEN
    [string]$Token = $env:PCSR_ADMIN_TOKEN,

    # void: give match_key directly (inviteCode|seed)
    [string]$MatchKey,

    # void: or give room code + seed
    [string]$InviteCode,
    [long]$Seed = 0,

    # set-elo
    [string]$SteamId,
    [int]$Elo = 0,

    # set-nickname: new PCSR nickname; empty string means "fall back to Steam name"
    [string]$Nickname = "",
    # set-nickname: explicitly clear the nickname (same as -Nickname "")
    [switch]$ClearNickname,
    # set-nickname: skip the cross-namespace collision check
    [switch]$Force,
    # set-nickname: keep the 24h cooldown timestamp (default resets it)
    [switch]$KeepCooldown,

    # list-pbs / delete-pb: PB category and subKey
    #   category 0=AllPeak 1=Ascent 2=Sprint 3=BiomeSegment
    #   subKey = biome index (see PcsrBiomes.All) for sprint/segment, ascent level for ascent
    #   MESA (mesa biome) = biome index 4
    [int]$Category = -1,
    [int]$SubKey = -1,

    # purge-non-pcsr: dry run by default; pass -Execute to actually void
    [switch]$Execute,

    # recent
    [int]$Limit = 20,
    # optional filter for recent: exact match on verify_method
    # common value: reporter_self_win_unverified (self-reported win without proof; audit periodically)
    [string]$VerifyMethod = "",

    # audit note
    [string]$Note = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Token)) {
    Write-Host "Missing ADMIN_TOKEN." -ForegroundColor Red
    Write-Host "Set it first:  `$env:PCSR_ADMIN_TOKEN = '<your token>'" -ForegroundColor Yellow
    Write-Host "Or pass -Token '<your token>' on the command line." -ForegroundColor Yellow
    exit 1
}

$BaseUrl = $BaseUrl.TrimEnd("/")
$uri = "$BaseUrl/api/admin"

$payload = @{ action = $Action; note = $Note }

switch ($Action) {
    "recent" {
        $payload.limit = $Limit
        if (-not [string]::IsNullOrWhiteSpace($VerifyMethod)) {
            $payload.verifyMethod = $VerifyMethod
        }
    }
    "void" {
        if (-not [string]::IsNullOrWhiteSpace($MatchKey)) {
            $payload.matchKey = $MatchKey.Trim()
        }
        elseif (-not [string]::IsNullOrWhiteSpace($InviteCode)) {
            $payload.inviteCode = $InviteCode.Trim().ToUpperInvariant()
            $payload.seed = $Seed
        }
        else {
            Write-Host "void requires -MatchKey, or -InviteCode plus -Seed" -ForegroundColor Red
            exit 1
        }
    }
    "purge-non-pcsr" {
        $payload.limit = $Limit
        $payload.dryRun = -not $Execute
        if (-not $Execute) {
            Write-Host "DRY RUN: pass -Execute to actually void the matched matches." -ForegroundColor Yellow
        }
    }
    "set-elo" {
        if ([string]::IsNullOrWhiteSpace($SteamId) -or $Elo -le 0) {
            Write-Host "set-elo requires -SteamId and -Elo" -ForegroundColor Red
            exit 1
        }
        $payload.steamId = $SteamId.Trim()
        $payload.elo = $Elo
    }
    "list-pbs" {
        if ([string]::IsNullOrWhiteSpace($SteamId)) {
            Write-Host "list-pbs requires -SteamId" -ForegroundColor Red
            exit 1
        }
        $payload.steamId = $SteamId.Trim()
    }
    "set-nickname" {
        if ([string]::IsNullOrWhiteSpace($SteamId)) {
            Write-Host "set-nickname requires -SteamId" -ForegroundColor Red
            exit 1
        }
        if (-not $ClearNickname -and [string]::IsNullOrWhiteSpace($Nickname)) {
            Write-Host "set-nickname requires -Nickname '<name>' or -ClearNickname" -ForegroundColor Red
            exit 1
        }
        $payload.steamId = $SteamId.Trim()
        $payload.nickname = $(if ($ClearNickname) { "" } else { $Nickname.Trim() })
        $payload.force = [bool]$Force
        $payload.resetCooldown = -not $KeepCooldown
        $shown = $(if ($ClearNickname) { "(clear -> Steam name)" } else { $Nickname.Trim() })
        Write-Host ("WARNING: setting nickname of " + $SteamId.Trim() + " to " + $shown) -ForegroundColor Yellow
    }
    "delete-pb" {
        if ([string]::IsNullOrWhiteSpace($SteamId) -or $Category -lt 0) {
            Write-Host "delete-pb requires -SteamId and -Category" -ForegroundColor Red
            exit 1
        }
        $payload.steamId = $SteamId.Trim()
        $payload.category = $Category
        # omit SubKey = delete every entry under this category
        if ($SubKey -ge 0) { $payload.subKey = $SubKey }
        $subLabel = if ($SubKey -ge 0) { "$SubKey" } else { "*" }
        Write-Host ("WARNING: deleting PB for " + $SteamId.Trim() + " category=" + $Category + " subKey=" + $subLabel) -ForegroundColor Yellow
    }
    "reset" { }
    "wipe" {
        Write-Host "WARNING: wipe deletes ALL players and match records." -ForegroundColor Red
        $answer = Read-Host "Type WIPE to confirm"
        if ($answer -ne "WIPE") {
            Write-Host "Cancelled." -ForegroundColor Yellow
            exit 0
        }
    }
}

$body = $payload | ConvertTo-Json -Compress
Write-Host "POST $uri" -ForegroundColor DarkGray
Write-Host "body: $body" -ForegroundColor DarkGray

try {
    $resp = Invoke-RestMethod -Uri $uri -Method Post `
        -ContentType "application/json; charset=utf-8" `
        -Headers @{ "X-Admin-Token" = $Token } `
        -Body ([System.Text.Encoding]::UTF8.GetBytes($body)) `
        -TimeoutSec 20
}
catch {
    Write-Host ("Request failed: " + $_.Exception.Message) -ForegroundColor Red
    try {
        $stream = $_.Exception.Response.GetResponseStream()
        if ($stream) {
            $reader = New-Object System.IO.StreamReader($stream)
            $detail = $reader.ReadToEnd()
            if ($detail) { Write-Host ("Server said: " + $detail) -ForegroundColor Red }
        }
    }
    catch { }
    exit 1
}

if ($Action -eq "list-pbs" -and $resp.pbs) {
    $catNames = @("AllPeak", "Ascent", "Sprint", "Segment")
    Write-Host ""
    Write-Host ("PBs for " + $resp.steamId + " (" + $resp.count + " entries):") -ForegroundColor Cyan
    $resp.pbs | ForEach-Object {
        [pscustomobject]@{
            Category = $catNames[$_.category]
            SubKey   = $_.sub_key
            TimeMs   = $_.time_ms
            Time     = ([timespan]::FromMilliseconds([double]$_.time_ms)).ToString("mm\:ss\.fff")
            Level    = $_.level_index
            Seed     = $_.seed
            Format   = $_.format
        }
    } | Format-Table -AutoSize
}
elseif ($Action -eq "recent" -and $resp.matches) {
    $epoch = [datetime]"1970-01-01T00:00:00Z"
    $modeNames = @("FullPeak", "Hardcore", "Sprint")

    Write-Host ""
    Write-Host ("Recent " + $resp.count + " settled matches:") -ForegroundColor Cyan
    $resp.matches | ForEach-Object {
        [pscustomobject]@{
            Time      = $epoch.AddMilliseconds($_.settledAt).ToLocalTime().ToString("MM-dd HH:mm:ss")
            MatchKey  = $_.matchKey
            Winner    = $_.winner
            Loser     = $_.loser
            WinDelta  = $_.winnerDelta
            LoseDelta = $_.loserDelta
            Mode      = $modeNames[$_.format]
            Verify    = $_.verifyMethod
            IsVoid    = $(if ($_.isVoid) { "YES" } else { "" })
        }
    } | Format-Table -AutoSize
}
else {
    $resp | ConvertTo-Json -Depth 6
}

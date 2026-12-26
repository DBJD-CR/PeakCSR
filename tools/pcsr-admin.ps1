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
#   .\tools\pcsr-admin.ps1 -Action set-pb -SteamId 7656119xxxxxxxxxx -Category 0 -SubKey 0 -TimeMs 1285814
#   .\tools\pcsr-admin.ps1 -Action delete-pb -SteamId 7656119xxxxxxxxxx -Category 3 -SubKey 4
#   .\tools\pcsr-admin.ps1 -Action reset
#   .\tools\pcsr-admin.ps1 -Action wipe
#   .\tools\pcsr-admin.ps1 -Action broadcast -Title "Maintenance" -Message "Server restarts in 5 minutes!"

param(
    [Parameter(Mandatory = $true)]
    [ValidateSet("recent", "integrity", "inspect", "void", "void-batch", "send-message", "list-messages", "purge-non-pcsr", "set-elo", "set-nickname", "reset-nickname-cooldowns", "list-pbs", "set-pb", "delete-pb", "ban", "unban", "list-bans", "behavior-stats", "reset", "wipe", "broadcast")]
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

    # void-batch: comma-separated steamIds (pairs are rolled back newest-first)
    [string]$SteamIds = "",
    [string[]]$MatchKeys = @(),
    [long]$SinceMs = 0,

    # send-message
    [string[]]$RecipientIds = @(),
    [string]$BodyText = "",
    [string]$MessageType = "WARNING",
    [switch]$Markdown,
    [int]$ExpiresInDays = 0,

    # set-elo
    [string]$SteamId,
    [int]$Elo = 0,

    # set-nickname: new PCSR nickname; empty string means "fall back to Steam name"
    [string]$Nickname = "",
    # set-nickname: explicitly clear the nickname (same as -Nickname "")
    [switch]$ClearNickname,
    # set-nickname: skip the cross-namespace collision check
    [switch]$Force,
    # set-nickname: keep the 31-day cooldown timestamp (default resets it)
    [switch]$KeepCooldown,

    # list-pbs / delete-pb: PB category and subKey
    #   category 0=AllPeak 1=Ascent 2=Sprint 3=BiomeSegment
    #   subKey = biome index (see PcsrBiomes.All) for sprint/segment, ascent level for ascent
    #   MESA (mesa biome) = biome index 4
    [int]$Category = -1,
    [int]$SubKey = -1,

    # set-pb: overwrite one PB entry (bypasses "only if faster" guard)
    [int]$Playstyle = 0,
    [long]$TimeMs = 0,
    [int]$LevelIndex = 0,
    [int]$Ascent = 0,
    [int]$Format = 0,
    [long]$AchievedAt = 0,
    [int]$Finishes = 0,
    [long]$TotalMs = 0,

    # purge-non-pcsr: dry run by default; pass -Execute to actually void
    [switch]$Execute,

    # ban: duration in days (0 = permanent), optional reason
    [int]$BanDays = 0,
    [string]$Reason = "",
    # behavior-stats: lookback window in hours (default 24)
    [int]$Hours = 24,

    # recent
    [int]$Limit = 20,
    # optional filter for recent: exact match on verify_method
    # common value: reporter_self_win_unverified (self-reported win without proof; audit periodically)
    [string]$VerifyMethod = "",

    # audit note
    [string]$Note = "",

    # broadcast: admin announcement to global chat + banner toast + vote start sound
    [string]$Message = "",
    [string]$Title = "",
    [switch]$NoSound,
    # pass -NoBanner to send a chat-only notice without the top banner toast
    [switch]$NoBanner,
    [int]$Duration = 12
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($Token)) {
    Write-Host "Missing ADMIN_TOKEN." -ForegroundColor Red
    Write-Host "Set it first:  `$env:PCSR_ADMIN_TOKEN = '<your token>'" -ForegroundColor Yellow
    Write-Host "Or pass -Token '<your token>' on the command line." -ForegroundColor Yellow
    exit 1
}

$BaseUrl = $BaseUrl.TrimEnd("/")

if ($Action -eq "broadcast") {
    if ([string]::IsNullOrWhiteSpace($Message)) {
        Write-Host "broadcast requires -Message '<text>' (optional -Title, -NoSound, -Duration)" -ForegroundColor Red
        exit 1
    }
    # 管理员喊话直连 VPS Go 实时服务 /api/chat/announce, 1 秒级直达全服聊天室
    $uri = "$BaseUrl/api/chat/announce"
    $payload = @{
        title    = $Title
        message  = $Message
        sound    = (-not $NoSound)
        duration = $Duration
        banner   = (-not $NoBanner)
    }
    $body = $payload | ConvertTo-Json -Compress
    Write-Host "POST $uri" -ForegroundColor DarkGray
    try {
        $resp = Invoke-RestMethod -Uri $uri -Method Post `
            -ContentType "application/json; charset=utf-8" `
            -Headers @{ "X-Admin-Token" = $Token } `
            -Body ([System.Text.Encoding]::UTF8.GetBytes($body)) `
            -TimeoutSec 20
        Write-Host ("Broadcast sent! Online receivers: " + $resp.delivered) -ForegroundColor Green
    }
    catch {
        Write-Host ("Broadcast failed: " + $_.Exception.Message) -ForegroundColor Red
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
    exit 0
}

$uri = "$BaseUrl/api/admin"

$payload = @{ action = $Action; note = $Note }

switch ($Action) {
    "recent" {
        $payload.limit = $Limit
        if (-not [string]::IsNullOrWhiteSpace($VerifyMethod)) {
            $payload.verifyMethod = $VerifyMethod
        }
    }
    "integrity" {
        $payload.limit = $Limit
        if (-not [string]::IsNullOrWhiteSpace($SteamId)) { $payload.steamId = $SteamId.Trim() }
    }
    "inspect" {
        if (-not [string]::IsNullOrWhiteSpace($MatchKey)) { $payload.matchKey = $MatchKey.Trim() }
        elseif (-not [string]::IsNullOrWhiteSpace($InviteCode) -and $Seed -ne 0) { $payload.inviteCode = $InviteCode; $payload.seed = $Seed }
        else { Write-Host "inspect requires -MatchKey or -InviteCode plus -Seed" -ForegroundColor Red; exit 1 }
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
    "void-batch" {
        $payload.dryRun = -not $Execute
        if ($SinceMs -gt 0) { $payload.sinceMs = $SinceMs }
        if ($MatchKeys.Count -gt 0) {
            $payload.matchKeys = $MatchKeys
        }
        elseif (-not [string]::IsNullOrWhiteSpace($SteamIds)) {
            $payload.steamIds = $SteamIds.Split(",") | ForEach-Object { $_.Trim() } | Where-Object { $_ }
        }
        else {
            Write-Host "void-batch requires -SteamIds 'id1,id2' or -MatchKeys" -ForegroundColor Red
            exit 1
        }
        if (-not $Execute) {
            Write-Host "DRY RUN: pass -Execute to actually void the matched matches." -ForegroundColor Yellow
        }
    }
    "send-message" {
        $targets = @()
        if ($RecipientIds.Count -gt 0) { $targets += $RecipientIds }
        if (-not [string]::IsNullOrWhiteSpace($SteamId)) { $targets += $SteamId }
        if ($targets.Count -eq 0 -or [string]::IsNullOrWhiteSpace($Title) -or [string]::IsNullOrWhiteSpace($BodyText)) {
            Write-Host "send-message requires -SteamId (or -RecipientIds) plus -Title and -BodyText" -ForegroundColor Red
            exit 1
        }
        $sent = 0
        foreach ($tid in $targets) {
            $mp = @{ action = "send-message"; steamId = $tid.Trim(); title = $Title; body = $BodyText; type = $MessageType; markdown = [bool]$Markdown; note = $Note }
            if ($ExpiresInDays -gt 0) { $mp.expiresInDays = $ExpiresInDays }
            $r = Invoke-RestMethod -Uri $uri -Method Post -ContentType "application/json; charset=utf-8" -Headers @{ "X-Admin-Token" = $Token } -Body ([System.Text.Encoding]::UTF8.GetBytes(($mp | ConvertTo-Json -Compress)))
            $r | ConvertTo-Json -Depth 4
            $sent++
            if ($sent -lt $targets.Count) { Start-Sleep -Seconds 12 }
        }
        exit 0
    }
    "list-messages" {
        if (-not [string]::IsNullOrWhiteSpace($SteamId)) { $payload.steamId = $SteamId.Trim() }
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
    "set-pb" {
        if ([string]::IsNullOrWhiteSpace($SteamId) -or $Category -lt 0 -or $SubKey -lt 0 -or $TimeMs -le 0) {
            Write-Host "set-pb requires -SteamId, -Category, -SubKey and -TimeMs" -ForegroundColor Red
            exit 1
        }
        $payload.steamId = $SteamId.Trim()
        $payload.category = $Category
        $payload.subKey = $SubKey
        $payload.playstyle = $Playstyle
        $payload.timeMs = $TimeMs
        $payload.levelIndex = $LevelIndex
        $payload.seed = $Seed
        $payload.ascent = $Ascent
        $payload.format = $Format
        if ($AchievedAt -gt 0) { $payload.achievedAt = $AchievedAt }
        if ($Finishes -gt 0) { $payload.finishes = $Finishes }
        if ($TotalMs -gt 0) { $payload.totalMs = $TotalMs }
        Write-Host ("WARNING: overwriting PB for " + $SteamId.Trim() + " category=" + $Category + " subKey=" + $SubKey + " -> " + $TimeMs + "ms") -ForegroundColor Yellow
    }
    "ban" {
        if ([string]::IsNullOrWhiteSpace($SteamId)) {
            Write-Host "ban requires -SteamId" -ForegroundColor Red
            exit 1
        }
        $payload.steamId = $SteamId.Trim()
        $payload.untilAt = $(if ($BanDays -gt 0) { [long]([DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() + [long]$BanDays * 86400000) } else { 0 })
        $payload.reason = $Reason
    }
    "unban" {
        if ([string]::IsNullOrWhiteSpace($SteamId)) {
            Write-Host "unban requires -SteamId" -ForegroundColor Red
            exit 1
        }
        $payload.steamId = $SteamId.Trim()
    }
    "list-bans" { $payload.limit = $Limit }
    "behavior-stats" { $payload.hours = $Hours }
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
        $psLabel = "*"
        if ($PSBoundParameters.ContainsKey("Playstyle") -and $Playstyle -ge 0) {
            $payload.playstyle = $Playstyle
            $psLabel = "$Playstyle"
        }
        Write-Host ("WARNING: deleting PB for " + $SteamId.Trim() + " category=" + $Category + " subKey=" + $subLabel + " playstyle=" + $psLabel) -ForegroundColor Yellow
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

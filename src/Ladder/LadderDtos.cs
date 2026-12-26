using System;
using System.Collections.Generic;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 云端天梯条目 (原 CloudRankEntry; 分赛制战绩按 ModeRecord 语义平铺映射 DB 列)
    public sealed class CloudRankEntry
    {
        public int Rank;
        public string SteamId;
        public string PlayerName;
        // 玩家自定的 PCSR 昵称, 为空时回退到 Steam 昵称
        public string Nickname = "";
        public int Elo;
        public int Wins;
        public int Losses;
        public int Streak;
        public int BestStreak;
        // 分赛制战绩: 0 = 全山, 1 = 高难天阶, 2 = 单群系
        public int WinsAllPeak;
        public int LossesAllPeak;
        // 历史最高分
        public int PeakElo;
        public int WinsHardcore;
        public int LossesHardcore;
        public int WinsSprint;
        public int LossesSprint;
        public int GamesAllPeak;
        public int GamesHardcore;
        public int GamesSprint;
        public int FavoriteMap = -1;
        public int DislikedMap = -1;
        public int FavoriteAscent = -999;
        public int FavoriteFormat = -1;
        // 国籍 (ISO 3166-1 alpha-2 大写), 空串 = 未设置
        public string Country = PcsrCountries.Unset;

        public string DisplayName
        {
            get
            {
                string nick = PlayerNameSanitizer.Clean(Nickname);
                if (!string.IsNullOrEmpty(nick)) return nick;
                string steam = PlayerNameSanitizer.Clean(PlayerName);
                return string.IsNullOrEmpty(steam) ? "" : steam;
            }
        }
    }

    // BPT 最优组合中的一段赛段 PB
    public sealed class PbBoardRouteItem
    {
        public int Biome;
        public long Ms;
    }

    // 全服速通榜条目 (/api/pbs/board)
    public sealed class PbBoardEntry
    {
        public int Rank;
        public string SteamId = "";
        public string PlayerName = "";
        public string Nickname = "";
        public string Country = PcsrCountries.Unset;
        public int Elo = 1000;
        public int SubKey;
        public long ValueMs;
        public int Finishes;
        public long TotalMs;
        public long AchievedAtMs;
        public readonly List<PbBoardRouteItem> Segments = new List<PbBoardRouteItem>();

        public string DisplayName
        {
            get
            {
                string nick = PlayerNameSanitizer.Clean(Nickname);
                if (!string.IsNullOrEmpty(nick)) return nick;
                string steam = PlayerNameSanitizer.Clean(PlayerName);
                return string.IsNullOrEmpty(steam) ? "" : steam;
            }
        }

        // 复用档案卡入口: 构造最小云档案行
        public CloudRankEntry ToRankEntry()
        {
            return new CloudRankEntry
            {
                Rank = Rank,
                SteamId = SteamId,
                PlayerName = PlayerName,
                Nickname = Nickname,
                Elo = Elo,
                Country = Country
            };
        }
    }

    // 一次速通榜请求的完整结果
    public sealed class PbBoardResult
    {
        public bool Ok;
        public string Error = "";
        public long RefreshedAtMs;
        public int Total;
        public readonly List<PbBoardEntry> Entries = new List<PbBoardEntry>();
        public readonly List<PbBoardEntry> Overview = new List<PbBoardEntry>();
    }

    // 档案账号状态 (由云端 /api/profile 的 account_status 提供)
    public sealed class CloudAccountStatus
    {
        public string Status = "good";
        public string Reason = "";
        public bool Banned;
        public bool Permanent;
        public long BanUntilAtMs;
        public long CooldownUntilMs;
        public bool CooldownActive;
        public long RemainingMs;
        public int CooldownStage;
        public bool Marked;
        public int Warnings;
        public int StrikesInCycle;
        public int HardHits;
        public int BlockingHits;
        public int SuspiciousRows;
        public int ForceWinEvents;
        public long LastExploitAtMs;
        public string LastExploitKinds = "";
        public long LastRecordAtMs;
        public string LastReasons = "";
        public readonly List<KeyValuePair<string, int>> KindCounts = new List<KeyValuePair<string, int>>();
    }

    // 定向系统邮件
    public sealed class CloudInboxMessage
    {
        public string Id = "";
        public string Title = "";
        public string Body = "";
        public string Type = "SYSTEM";
        public bool Markdown;
        public long CreatedAtMs;
    }

    // 云端个人档案 (原 CloudProfile)
    public sealed class CloudProfile
    {
        public string SteamId = "";
        public string PlayerName = "";
        public string Nickname = "";
        public int Elo = 1000;
        public int PeakElo = 1000;
        public int Wins;
        public int Losses;
        public int Draws;
        public int Streak;
        public int BestStreak;
        public int WinsAllPeak;
        public int LossesAllPeak;
        public int WinsHardcore;
        public int LossesHardcore;
        public int WinsSprint;
        public int LossesSprint;
        public int GamesAllPeak;
        public int GamesHardcore;
        public int GamesSprint;
        public int FavoriteMap = -1;
        public int DislikedMap = -1;
        public int FavoriteAscent = -999;
        public int FavoriteFormat = -1;
        public string Country = PcsrCountries.Unset;
        public int GlobalRank;
        public bool Loaded;
        public CloudAccountStatus AccountStatus;

        public string DisplayName
        {
            get
            {
                string nick = PlayerNameSanitizer.Clean(Nickname);
                if (!string.IsNullOrEmpty(nick)) return nick;
                string steam = PlayerNameSanitizer.Clean(PlayerName);
                return string.IsNullOrEmpty(steam) ? "" : steam;
            }
        }

        // 工厂: 从天梯行构造档案预览 (取代 UI 层 20 行手工字段搬运)
        public static CloudProfile FromEntry(CloudRankEntry e)
        {
            return new CloudProfile
            {
                SteamId = e.SteamId,
                PlayerName = e.PlayerName,
                Nickname = e.Nickname,
                Elo = e.Elo,
                // 榜单行缺失 peak_elo 时退回当前分, 不能凭空显示成 0
                PeakElo = e.PeakElo > 0 ? e.PeakElo : e.Elo,
                Wins = e.Wins,
                Losses = e.Losses,
                Streak = e.Streak,
                BestStreak = e.BestStreak,
                WinsAllPeak = e.WinsAllPeak,
                LossesAllPeak = e.LossesAllPeak,
                WinsHardcore = e.WinsHardcore,
                LossesHardcore = e.LossesHardcore,
                WinsSprint = e.WinsSprint,
                LossesSprint = e.LossesSprint,
                GamesAllPeak = e.GamesAllPeak,
                GamesHardcore = e.GamesHardcore,
                GamesSprint = e.GamesSprint,
                FavoriteMap = e.FavoriteMap,
                DislikedMap = e.DislikedMap,
                FavoriteAscent = e.FavoriteAscent,
                FavoriteFormat = e.FavoriteFormat,
                Country = e.Country,
                GlobalRank = e.Rank,
                Loaded = true
            };
        }

        public int TotalGames { get { return Wins + Losses + Draws; } }
        public int WinRatePercent
        {
            get
            {
                int total = Wins + Losses;
                return total > 0 ? Mathf.RoundToInt(Wins * 100f / total) : 0;
            }
        }
        public int ModeWinRatePercent(int format)
        {
            int w = format == 2 ? WinsSprint : (format == 1 ? WinsHardcore : WinsAllPeak);
            int l = format == 2 ? LossesSprint : (format == 1 ? LossesHardcore : LossesAllPeak);
            return (w + l) > 0 ? Mathf.RoundToInt(w * 100f / (w + l)) : 0;
        }
    }

    // 云端历史战绩行 (原 CsrHistoryEntry)
    // 云端战报分段行 (与 match_splits 的 JSON 结构一致)
    public sealed class CloudSplitDto
    {
        public string Key = "";
        public long SegMs;
        public long CumMs;
        public bool Estimated;
        public bool Reached;
        // 非真实篝火打卡 (进度点兜底/天底入口过渡/完赛段): 曲线不画营火
        public bool NoCampfire;
        // 天底段记录的进入天底入口时刻 (仅 NADIR 段携带), 供网页直接算天底单段净用时
        public long NadirEntryMs;
    }

    public sealed class CsrHistoryEntry
    {
        public string MatchKey = "";
        public string InviteCode = "";
        public int Seed;
        // 本局宝石类型 (0 黄 / 1 蓝 / 2 红 / 3 绿, -1 未知)
        public int SeedType = -1;
        public bool Won;
        public bool IsVoid;
        // 云端完赛原因 (summit / loser_died / loser_forfeit / loser_left / void) 与作废原因码
        public string EndReason = "";
        public string VoidReason = "";
        public string VerifyMethod = "";
        public bool MyEnteredNadir;
        public bool OppEnteredNadir;
        public string OpponentSteamId = "";
        // 云端 history 现在 LEFT JOIN players 带回对手昵称, 老库没留行时为空
        public string OpponentName = "";
        public int Delta;
        public int EloBefore;
        public int EloAfter;
        public int OpponentEloAfter;
        public int LevelIndex;
        public string BiomeLabel = "";
        public int Ascent;
        public int Format;
        public int Playstyle;
        public int Route;
        public long DurationMs;
        public float MyProgress;
        public float OppProgress;
        public long SettledAtMs;
    }

    // 全服在线聚合 (来自 /api/presence)
    public sealed class PresenceSnapshot
    {
        public int Online;
        public int Lobby;
        public int Waiting;
        public int Active;
        public int Spectating;
        public long RefreshedAtMs;
        public bool Empty;
        public readonly List<PresenceFormatRow> Formats = new List<PresenceFormatRow>();
        public readonly List<PresenceCellRow> Cells = new List<PresenceCellRow>();
    }

    public sealed class PresenceFormatRow
    {
        public int Format;
        public int Waiting;
        public int Active;
        public int Players;
    }

    public sealed class PresenceCellRow
    {
        public int Format;
        public int Ascent;
        public int Playstyle;
        public int Waiting;
        public int Active;
        public int Players;
    }

    // 全服公开战报流条目 (/api/matches/recent)
    public sealed class CloudRecentMatch
    {
        public string MatchKey = "";
        public string InviteCode = "";
        public int Seed;
        public string WinnerSteamId = "";
        public string LoserSteamId = "";
        public string WinnerName = "";
        public string LoserName = "";
        public int WinnerDelta;
        public int LoserDelta;
        public int WinnerEloBefore;
        public int WinnerEloAfter;
        public int LoserEloBefore;
        public int LoserEloAfter;
        public int LevelIndex;
        public int Ascent;
        public int Format;
        public int Playstyle;
        public int Route;
        public int SeedType = -1;
        public string BiomeCode = "";
        public string EndReason = "";
        public long DurationMs;
        public float WinnerProgress;
        public float LoserProgress;
        public bool WinnerEnteredNadir;
        public bool LoserEnteredNadir;
        public string VerifyMethod = "";
        public long SettledAtMs;
    }

    // 一次全服对局拉取的完整结果
    public sealed class RecentMatchesResult
    {
        public bool Ok;
        public string Error = "";
        public long RefreshedAtMs;
        public readonly List<CloudRecentMatch> Matches = new List<CloudRecentMatch>();
    }

    // 一次 HTTP 往返的完整快照
    public sealed class HttpResult
    {
        public bool Ok;
        public long Code;
        public string Error = "";
        public string Text = "";
        public string Url = "";
        public int ElapsedMs;
    }

    // MapCatalog 的安全包装 (Ladder 层不直接 try-catch 游戏类型)
    internal static class MapCatalogHelper
    {
        public static string BiomeLabel(int levelIndex)
        {
            try { return RankedPeak.Services.MapCatalog.GetBiomeLabel(levelIndex) ?? ""; }
            catch { return ""; }
        }

        // 原始群系签名 (未经 S->G 的显示替换)
        // GetBiomeLabel 会把下标 >=1 的 'S' 改成 'G', 按位反查会把非首位的海岸误判成雾沼
        public static string RawBiomeSignature(int levelIndex)
        {
            try { return RankedPeak.Services.MapCatalog.GetBiomeId(levelIndex) ?? ""; }
            catch { return ""; }
        }
    }
}

using System;
using System.Collections.Generic;
using HarmonyLib;
using RankedPeak.Services;
using RankedPeak.Timer;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 结算前遮蔽地图序号与群系名
    //
    // 遮蔽期判定统一走 MapRevealGate, 由本局状态机驱动
    public static class MapRevealMask
    {
        // 按"独立词"替换, 不碰子串
        public static string ReplaceToken(string text, string token, string replacement)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(token)) return text;
            int start = 0;
            System.Text.StringBuilder sb = null;
            while (true)
            {
                int idx = text.IndexOf(token, start, StringComparison.Ordinal);
                if (idx < 0) break;
                int after = idx + token.Length;
                bool okBefore = idx == 0 || !IsWordChar(text[idx - 1]);
                bool okAfter = after >= text.Length || !IsWordChar(text[after]);
                if (sb == null) sb = new System.Text.StringBuilder(text.Length + 8);
                if (okBefore && okAfter)
                {
                    sb.Append(text, start, idx - start).Append(replacement);
                }
                else
                {
                    // 子串命中: 原样保留, 只推进游标
                    sb.Append(text, start, after - start);
                }
                start = after;
            }
            if (sb == null) return text;
            sb.Append(text, start, text.Length - start);
            return sb.ToString();
        }

        // 中文群系名 (海岸/雨林) 与自己文字的边界
        private static bool IsWordChar(char c)
        {
            return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                || (c >= '0' && c <= '9') || c == '_';
        }

        // token 缓存
        private static int _tokLevel = int.MinValue;
        private static int _tokRoute = int.MinValue;
        private static int _tokSeed = int.MinValue;
        private static string _tokBiome;
        private static string _tokRouteText;
        private static string _tokSeedText;

        private static void RefreshTokens(RaceInfo race)
        {
            if (race.LevelIndex == _tokLevel && race.Route == _tokRoute && race.Seed == _tokSeed) return;
            _tokLevel = race.LevelIndex;
            _tokRoute = race.Route;
            _tokSeed = race.Seed;
            _tokBiome = SafeBiomeLabel(race.LevelIndex);
            _tokRouteText = race.Route > 0 ? SafeRouteName(race.Route, race.LevelIndex) : null;
            _tokSeedText = race.Seed > 0 ? race.Seed.ToString() : null;
        }

        // 把 text 里的地图名/群系名/种子按语义分别替换成占位符
        public static string MaskAll(string text, RaceInfo race)
        {
            if (string.IsNullOrEmpty(text) || race == null) return text;
            try
            {
                RefreshTokens(race);

                string masked = text;
                // 种子: RANKED 只在 lobby 期遮, 开赛后就写明文, 这里补遮到结算前
                if (_tokSeedText != null)
                {
                    masked = ReplaceToken(masked, _tokSeedText, MapRevealGate.SeedText);
                }
                masked = ReplaceToken(masked, _tokBiome, MapRevealGate.HiddenText);

                // route 0 = 全山, 本身不含群系信息, 不动
                if (_tokRouteText != null)
                {
                    masked = ReplaceToken(masked, _tokRouteText, MapRevealGate.RouteText);
                }
                return CollapseAdjacentPlaceholders(masked);
            }
            catch
            {
                return text;
            }
        }

        // 场景名 + 种子版本 (计时卡两者都要遮)
        public static string MaskAll(string text, RaceTimer timer, RaceInfo race)
        {
            if (string.IsNullOrEmpty(text) || timer == null) return text;
            try
            {
                string masked = ReplaceToken(text, timer.CurrentMapName, MapRevealGate.HiddenText);
                int seed = timer.CurrentSeed;
                if (seed >= 0)
                {
                    masked = ReplaceToken(masked, seed.ToString(), MapRevealGate.SeedText);
                }
                return MaskAll(masked, race);
            }
            catch
            {
                return text;
            }
        }

        // 相邻同义占位合并
        // 计时卡里地图场景名与路线群系可能同时命中同一段文本, 合并后只剩一处, 不再并排堆叠
        private static readonly System.Text.RegularExpressions.Regex[] CollapseRegexes = BuildCollapseRegexes();

        private static System.Text.RegularExpressions.Regex[] BuildCollapseRegexes()
        {
            string[] tokens = { MapRevealGate.HiddenText, MapRevealGate.SeedText, MapRevealGate.RouteText };
            var list = new List<System.Text.RegularExpressions.Regex>();
            for (int i = 0; i < tokens.Length; i++)
            {
                if (string.IsNullOrEmpty(tokens[i])) continue;
                list.Add(new System.Text.RegularExpressions.Regex(
                    "(" + System.Text.RegularExpressions.Regex.Escape(tokens[i]) + ")(?:[ \\t\\u00B7\\|/,]*\\1)+",
                    System.Text.RegularExpressions.RegexOptions.Compiled));
            }
            return list.ToArray();
        }

        private static string CollapseAdjacentPlaceholders(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            string result = text;
            for (int i = 0; i < CollapseRegexes.Length; i++)
            {
                result = CollapseRegexes[i].Replace(result, "$1");
            }
            return result;
        }

        // LevelIndex 可能是 -1 (未初始化/占位房), 取不到就返回空串让 ReplaceToken 直接跳过
        public static string SafeBiomeLabel(int levelIndex)
        {
            try { return MapCatalog.GetBiomeLabel(levelIndex) ?? string.Empty; }
            catch { return string.Empty; }
        }

        public static string SafeRouteName(int route, int levelIndex)
        {
            try { return RunConfigService.GetRouteName(route, levelIndex) ?? string.Empty; }
            catch { return string.Empty; }
        }
    }

    // 左上角计时卡: 海拔行里的地图场景名与路线群系
    // 按 (原文 + 地图维度) 单槽缓存, 命中时直接复用上次结果
    [HarmonyPatch(typeof(NativeTimerPanel), "RefreshContent")]
    public static class TimerPanelMapRevealPatch
    {
        private static AccessTools.FieldRef<NativeTimerPanel, TextMeshProUGUI> _metaLabel;
        private static AccessTools.FieldRef<NativeTimerPanel, RaceTimer> _timer;

        private static string _cachedRaw;
        private static string _cachedMasked;
        private static int _cachedLevel = int.MinValue;
        private static int _cachedRoute = int.MinValue;
        private static int _cachedSeed = int.MinValue;
        private static string _cachedMapName;

        public static void Postfix(NativeTimerPanel __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (MapRevealGate.IsRevealed()) return;

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return;

                TextMeshProUGUI label = MetaLabel(__instance);
                if (label == null) return;

                string raw = label.text;
                if (raw == null) return;

                RaceTimer timer = Timer(__instance);
                string mapName = null;
                if (timer != null)
                {
                    try { mapName = timer.CurrentMapName; } catch { }
                }

                // 原文与地图维度都没变: 复用上次遮蔽结果, 只写回控件
                if (string.Equals(raw, _cachedRaw, StringComparison.Ordinal)
                    && race.LevelIndex == _cachedLevel
                    && race.Route == _cachedRoute
                    && race.Seed == _cachedSeed
                    && string.Equals(mapName ?? "", _cachedMapName ?? "", StringComparison.Ordinal))
                {
                    if (!string.Equals(raw, _cachedMasked, StringComparison.Ordinal))
                    {
                        label.text = _cachedMasked;
                    }
                    return;
                }

                string masked = MapRevealMask.MaskAll(raw, timer, race);
                _cachedRaw = raw;
                _cachedMasked = masked;
                _cachedLevel = race.LevelIndex;
                _cachedRoute = race.Route;
                _cachedSeed = race.Seed;
                _cachedMapName = mapName;

                if (masked != null && !string.Equals(raw, masked, StringComparison.Ordinal))
                {
                    label.text = masked;
                }
            }
            catch (Exception ex)
            {
                // 面板每帧刷新, 确定性异常必须一次性输出
                if (DiagOnce.First("mask.timer"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 计时卡地图遮蔽异常: " + DiagOnce.Describe(ex, "mask.timer"));
                }
            }
        }

        private static TextMeshProUGUI MetaLabel(NativeTimerPanel inst)
        {
            if (_metaLabel == null)
            {
                _metaLabel = AccessTools.FieldRefAccess<NativeTimerPanel, TextMeshProUGUI>("_metaLabel");
            }
            return _metaLabel(inst);
        }

        private static RaceTimer Timer(NativeTimerPanel inst)
        {
            if (_timer == null)
            {
                _timer = AccessTools.FieldRefAccess<NativeTimerPanel, RaceTimer>("_timer");
            }
            return _timer(inst);
        }
    }

    // Race 面板头部: "地图 XXX · 天阶 N · 路线 XXX"
    // RANKED 自己只在 lobby 期把地图打成 ?, 开赛后会解锁, 这里补上结算前全程遮蔽
    [HarmonyPatch(typeof(RaceBoardPanel), "RefreshHeader")]
    public static class RaceBoardMapRevealPatch
    {
        private static AccessTools.FieldRef<RaceBoardPanel, TextMeshProUGUI> _infoLabel;

        // 与计时卡同一套单槽缓存, 面板刷新是每帧调用
        private static string _cachedRaw;
        private static string _cachedMasked;
        private static int _cachedLevel = int.MinValue;
        private static int _cachedRoute = int.MinValue;
        private static int _cachedSeed = int.MinValue;

        public static void Postfix(RaceBoardPanel __instance, RaceInfo race)
        {
            try
            {
                if (__instance == null || race == null) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (MapRevealGate.IsRevealed()) return;

                TextMeshProUGUI label = InfoLabel(__instance);
                if (label == null) return;

                string raw = label.text;
                if (raw == null) return;

                if (string.Equals(raw, _cachedRaw, StringComparison.Ordinal)
                    && race.LevelIndex == _cachedLevel
                    && race.Route == _cachedRoute
                    && race.Seed == _cachedSeed)
                {
                    if (!string.Equals(raw, _cachedMasked, StringComparison.Ordinal))
                    {
                        label.text = _cachedMasked;
                    }
                    return;
                }

                string masked = MapRevealMask.MaskAll(raw, race);
                _cachedRaw = raw;
                _cachedMasked = masked;
                _cachedLevel = race.LevelIndex;
                _cachedRoute = race.Route;
                _cachedSeed = race.Seed;

                if (masked != null && !string.Equals(raw, masked, StringComparison.Ordinal))
                {
                    label.text = masked;
                }
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("mask.board"))
                {
                    PcsrLog.LogWarning("[PeakCSR] Race 面板地图遮蔽异常: " + DiagOnce.Describe(ex, "mask.board"));
                }
            }
        }

        private static TextMeshProUGUI InfoLabel(RaceBoardPanel inst)
        {
            if (_infoLabel == null)
            {
                _infoLabel = AccessTools.FieldRefAccess<RaceBoardPanel, TextMeshProUGUI>("_infoLabel");
            }
            return _infoLabel(inst);
        }
    }

    // 登机牌 (BoardingPass) 描述里的路线群系
    [HarmonyPatch(typeof(RankedPeak.Patches.BoardingPassPatch), "ShowRaceInfo")]
    public static class BoardingPassMapRevealPatch
    {
        public static void Postfix(BoardingPass boardingPass)
        {
            try
            {
                if ((UnityEngine.Object)(object)boardingPass == (UnityEngine.Object)null) return;
                if (boardingPass.ascentDesc == null) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (MapRevealGate.IsRevealed()) return;

                RaceInfo race = PcsrLiveRaceGate.CurrentRace;
                if (race == null) return;
                boardingPass.ascentDesc.text = MapRevealMask.MaskAll(boardingPass.ascentDesc.text, race);
            }
            catch (Exception ex)
            {
                if (DiagOnce.First("mask.boarding"))
                {
                    PcsrLog.LogWarning("[PeakCSR] 登机牌地图遮蔽异常: " + DiagOnce.Describe(ex, "mask.boarding"));
                }
            }
        }
    }

    // 大厅浏览器: 排位计分房在地图上打码, 防止玩家挑群系进房
    //
    // 只对 rated 的 PCSR 房生效, 练习/私密房保持原样
    [HarmonyPatch(typeof(RaceLobbyBrowser), "DescribeEntry")]
    public static class LobbyBrowserMapRevealPatch
    {
        public static void Postfix(RaceLobbyEntry entry, ref string __result)
        {
            try
            {
                if (entry == null || string.IsNullOrEmpty(__result)) return;
                if (!RoomMagicCodec.IsCurrentCsrMagicMs(entry.AutoEndMs)) return;
                if (!IsRated(entry.AutoEndMs)) return;

                string masked = __result;
                if (entry.LevelIndex.HasValue)
                {
                    masked = MapRevealMask.ReplaceToken(masked,
                        MapRevealMask.SafeBiomeLabel(entry.LevelIndex.Value), MapRevealGate.HiddenText);
                }
                if (entry.Route > 0)
                {
                    masked = MapRevealMask.ReplaceToken(masked,
                        MapRevealMask.SafeRouteName(entry.Route, entry.LevelIndex ?? (-1)), MapRevealGate.RouteText);
                }
                __result = masked;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 大厅浏览器地图遮蔽异常: " + ex.Message);
            }
        }

        private static bool IsRated(int autoEndMs)
        {
            PcsrRuleFormat fmt;
            int ascent;
            bool rated;
            RoomMagicCodec.ParseMagicAutoEndMs(autoEndMs, out fmt, out ascent, out rated);
            return rated;
        }
    }

    // Race 菜单 (RaceMenuKey, 默认 F11) 在赛中可随时打开, 里面的地图槽位/群系同样要遮
    [HarmonyPatch(typeof(CustomRunModal), "RefreshLevelDisplay")]
    public static class RaceMenuLevelRevealPatch
    {
        private static AccessTools.FieldRef<CustomRunModal, TextMeshProUGUI> _levelLabel;
        private static AccessTools.FieldRef<CustomRunModal, TextMeshProUGUI> _levelDescriptionLabel;

        public static void Postfix(CustomRunModal __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (MapRevealGate.IsRevealed()) return;

                TextMeshProUGUI level = LevelLabel(__instance);
                if (level != null)
                {
                    level.text = MapRevealGate.HiddenText;
                }

                TextMeshProUGUI desc = LevelDescriptionLabel(__instance);
                if (desc != null && !string.IsNullOrEmpty(desc.text))
                {
                    // 只替换群系串, 保留槽位号/版本/地图集等无害信息
                    desc.text = MapRevealMask.ReplaceToken(desc.text,
                        MapRevealMask.SafeBiomeLabel(CurrentSlot(__instance)), MapRevealGate.HiddenText);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] Race 菜单地图遮蔽异常: " + ex.Message);
            }
        }

        private static AccessTools.FieldRef<CustomRunModal, int> _levelSlot;

        private static int CurrentSlot(CustomRunModal inst)
        {
            try
            {
                if (_levelSlot == null)
                {
                    _levelSlot = AccessTools.FieldRefAccess<CustomRunModal, int>("_levelSlot");
                }
                return _levelSlot(inst);
            }
            catch
            {
                return -1;
            }
        }

        private static TextMeshProUGUI LevelLabel(CustomRunModal inst)
        {
            if (_levelLabel == null)
            {
                _levelLabel = AccessTools.FieldRefAccess<CustomRunModal, TextMeshProUGUI>("_levelLabel");
            }
            return _levelLabel(inst);
        }

        private static TextMeshProUGUI LevelDescriptionLabel(CustomRunModal inst)
        {
            if (_levelDescriptionLabel == null)
            {
                _levelDescriptionLabel = AccessTools.FieldRefAccess<CustomRunModal, TextMeshProUGUI>("_levelDescriptionLabel");
            }
            return _levelDescriptionLabel(inst);
        }
    }

    // Race 菜单底部摘要行 (种子 · 地图场景名 · 天阶 · 路线群系)
    [HarmonyPatch(typeof(CustomRunModal), "RefreshSummary")]
    public static class RaceMenuSummaryRevealPatch
    {
        private static AccessTools.FieldRef<CustomRunModal, TextMeshProUGUI> _summaryLabel;
        private static AccessTools.FieldRef<CustomRunModal, int> _levelSlot;
        private static AccessTools.FieldRef<CustomRunModal, int> _routeIndex;

        public static void Postfix(CustomRunModal __instance)
        {
            try
            {
                if (__instance == null) return;
                if (!PcsrLiveRaceGate.IsPcsrRoom()) return;
                if (MapRevealGate.IsRevealed()) return;

                TextMeshProUGUI label = SummaryLabel(__instance);
                if (label == null || string.IsNullOrEmpty(label.text)) return;

                int slot = Slot(__instance);
                string masked = label.text;

                // 场景名 (Level_x) 与群系签名都可能极短, 必须走边界校验
                string scene = null;
                try { scene = MapCatalog.GetSceneName(slot); } catch { }
                masked = MapRevealMask.ReplaceToken(masked, scene, MapRevealGate.HiddenText);

                masked = MapRevealMask.ReplaceToken(masked,
                    MapRevealMask.SafeBiomeLabel(slot), MapRevealGate.HiddenText);

                int route = Route(__instance);
                if (route > 0)
                {
                    masked = MapRevealMask.ReplaceToken(masked,
                        MapRevealMask.SafeRouteName(route, slot), MapRevealGate.RouteText);
                }

                // 摘要行还会写出种子明文 ("种子 123456789"), 结算前一并遮掉
                int seed = Seed(__instance);
                if (seed >= 0)
                {
                    masked = MapRevealMask.ReplaceToken(masked, seed.ToString(), MapRevealGate.SeedText);
                }
                label.text = masked;
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] Race 菜单摘要遮蔽异常: " + ex.Message);
            }
        }

        private static TextMeshProUGUI SummaryLabel(CustomRunModal inst)
        {
            if (_summaryLabel == null)
            {
                _summaryLabel = AccessTools.FieldRefAccess<CustomRunModal, TextMeshProUGUI>("_summaryLabel");
            }
            return _summaryLabel(inst);
        }

        private static int Slot(CustomRunModal inst)
        {
            if (_levelSlot == null)
            {
                _levelSlot = AccessTools.FieldRefAccess<CustomRunModal, int>("_levelSlot");
            }
            return _levelSlot(inst);
        }

        private static int Route(CustomRunModal inst)
        {
            if (_routeIndex == null)
            {
                _routeIndex = AccessTools.FieldRefAccess<CustomRunModal, int>("_routeIndex");
            }
            return _routeIndex(inst);
        }

        private static AccessTools.FieldRef<CustomRunModal, int> _seed;

        private static int Seed(CustomRunModal inst)
        {
            try
            {
                if (_seed == null)
                {
                    _seed = AccessTools.FieldRefAccess<CustomRunModal, int>("_seed");
                }
                return _seed(inst);
            }
            catch
            {
                return -1;
            }
        }
    }
}

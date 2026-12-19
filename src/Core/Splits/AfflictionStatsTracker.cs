using System;
using System.Collections.Generic;

namespace PeakCSR
{
    // 单名选手单局累计异常与昏迷/死亡统计 (前端战报详情 & 实时观战共用口径)
    public sealed class AffStatsDto
    {
        public int Downs;
        public int Deaths;
        public Dictionary<string, int> Aff;
    }

    // 本局异常状态累计采集器:
    //   - 对原版异常 (0..1f 浮点值，不含负重 wt) 按正增量累计 (恢复/治好不扣减), 输出放大 100 倍整数 (1 满管 = 100)
    //   - 统计昏迷 (passedOut 从 false->true 边沿跳变) 与死亡次数
    //   - 不含地图/种子信息, 严守盲打防剧透红线
    public sealed class AfflictionStatsTracker
    {
        private const int MaxAffValue = 99999;
        private const int MaxCount = 999;
        private const float MinDelta = 0.0005f;

        private static bool IsExcludedKey(string key)
        {
            return string.IsNullOrEmpty(key) || string.Equals(key, "wt", StringComparison.OrdinalIgnoreCase);
        }

        private readonly Dictionary<string, float> _selfPrev = new Dictionary<string, float>(StringComparer.Ordinal);
        private readonly Dictionary<string, float> _selfTotal = new Dictionary<string, float>(StringComparer.Ordinal);
        private bool _selfHasBaseline;
        private bool _selfPrevDown;
        private int _selfDowns;
        private int _selfDeaths;

        private bool _oppPrevDown;
        private int _oppDowns;
        private int _oppDeaths;

        public void Clear()
        {
            _selfPrev.Clear();
            _selfTotal.Clear();
            _selfHasBaseline = false;
            _selfPrevDown = false;
            _selfDowns = 0;
            _selfDeaths = 0;
            _oppPrevDown = false;
            _oppDowns = 0;
            _oppDeaths = 0;
        }

        // 采样本机当前状态: currentMap 为 shortKey -> [0..1] 浮点强度
        // allowClearMissing=true 表示 currentMap 是完整快照, 未出现的旧键可视为已清零;
        // allowClearMissing=false 表示局部快照 (如常规状态数组临时不可用、仅采到 petrifyAmount), 只更新显式传入的键
        public void ObserveSelf(Dictionary<string, float> currentMap, bool isPassedOut, int deaths, bool allowClearMissing = true)
        {
            if (deaths > _selfDeaths) _selfDeaths = Math.Min(MaxCount, deaths);
            if (isPassedOut && !_selfPrevDown && _selfDowns < MaxCount)
            {
                _selfDowns++;
            }
            _selfPrevDown = isPassedOut;

            if (currentMap == null) return;

            if (!_selfHasBaseline)
            {
                _selfHasBaseline = true;
                foreach (KeyValuePair<string, float> kv in currentMap)
                {
                    if (IsExcludedKey(kv.Key)) continue;
                    float v = Clamp01(kv.Value);
                    _selfPrev[kv.Key] = v;
                    if (v > MinDelta)
                    {
                        AddTotal(kv.Key, v);
                    }
                }
                return;
            }

            // 先对当前存在的键计算正增量
            foreach (KeyValuePair<string, float> kv in currentMap)
            {
                if (IsExcludedKey(kv.Key)) continue;
                float cur = Clamp01(kv.Value);
                float prev;
                _selfPrev.TryGetValue(kv.Key, out prev);
                if (cur > prev + MinDelta)
                {
                    AddTotal(kv.Key, cur - prev);
                }
                _selfPrev[kv.Key] = cur;
            }

            // 仅在完整状态快照下, 才把已经完全清零 (不在 currentMap 中) 的旧键重置 prev=0, 下次再中招时能完整计入
            if (allowClearMissing && _selfPrev.Count > 0)
            {
                List<string> cleared = null;
                foreach (KeyValuePair<string, float> kv in _selfPrev)
                {
                    if (!currentMap.ContainsKey(kv.Key) && kv.Value > 0f)
                    {
                        if (cleared == null) cleared = new List<string>();
                        cleared.Add(kv.Key);
                    }
                }
                if (cleared != null)
                {
                    for (int i = 0; i < cleared.Count; i++) _selfPrev[cleared[i]] = 0f;
                }
            }
        }

        // 观测对手昏迷/死亡次数 (仅作兜底, 云端优先采纳对手本人实报)
        public void ObserveOpp(bool isDown, int deaths)
        {
            if (deaths > _oppDeaths) _oppDeaths = Math.Min(MaxCount, deaths);
            if (isDown && !_oppPrevDown && _oppDowns < MaxCount)
            {
                _oppDowns++;
            }
            _oppPrevDown = isDown;
        }

        public void NoteSelfDeath()
        {
            if (_selfDeaths < 1) _selfDeaths = 1;
        }

        public void NoteOppDeath()
        {
            if (_oppDeaths < 1) _oppDeaths = 1;
        }

        public AffStatsDto ExportSelf()
        {
            Dictionary<string, int> aff = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, float> kv in _selfTotal)
            {
                int pts = (int)Math.Round(kv.Value * 100f);
                if (pts <= 0) continue;
                aff[kv.Key] = Math.Min(MaxAffValue, pts);
            }
            if (!_selfHasBaseline && _selfDowns == 0 && _selfDeaths == 0 && aff.Count == 0)
            {
                return null;
            }
            return new AffStatsDto
            {
                Downs = _selfDowns,
                Deaths = _selfDeaths,
                Aff = aff
            };
        }

        public AffStatsDto ExportOpp()
        {
            if (_oppDowns == 0 && _oppDeaths == 0) return null;
            return new AffStatsDto
            {
                Downs = _oppDowns,
                Deaths = _oppDeaths,
                Aff = new Dictionary<string, int>(StringComparer.Ordinal)
            };
        }

        private void AddTotal(string key, float delta)
        {
            if (string.IsNullOrEmpty(key) || delta <= 0f) return;
            float prev;
            _selfTotal.TryGetValue(key, out prev);
            float next = prev + delta;
            if (next > MaxAffValue / 100f) next = MaxAffValue / 100f;
            _selfTotal[key] = next;
        }

        private static float Clamp01(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }
    }
}

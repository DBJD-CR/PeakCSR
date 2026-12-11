using System;
using System.Collections.Generic;
using UnityEngine;

namespace PeakCSR
{
    // 消耗台账 (第 5 层)
    //
    // 原版 ItemInstanceData 由 ItemInstanceDataHandler 全局按 guid 只存一份对象,
    // 所以"同一 guid 两个实体"这个思路本身查不出东西 —— 一个 guid 在整局里天然
    // 只对应一个 Item 实体。真正不可能出现的是另一种状态:
    //   一份已被 Consume 终结的实例数据, 过一会儿又变回地面实体或新的手持物件。
    //
    // 只做记录与判定, 不改任何消耗流程。判据来自数据层而非输入层,
    // 作弊者把 ConsumeDropRacePatch 的本地拦截删掉也绕不过这一条。
    public static class ConsumedItemLedger
    {
        // 每局保留的终结实例上限, 防止异常局无界增长
        private const int MaxEntries = 2048;
        // 判定延迟: Consume 广播到本地清槽存在一帧误差, 留余量再开始判"再现"
        private const float GraceSeconds = 0.5f;
        // 同一实例号的最小告警间隔
        private const float RepeatSeconds = 5f;
        // 丢弃请求与消耗之间的竞态判定窗口
        private const float ConflictSeconds = 1f;

        private struct Entry
        {
            public float At;
            // Consume 的发送者当时是否真的持有这件物品
            // 是: 这条观察够格作废; 否: 可能是有人伪造广播, 只能作观察
            public bool Trusted;
            // 该实例号被观察到"复活"的次数
            public int Revives;
        }

        private static readonly Dictionary<Guid, Entry> _consumed = new Dictionary<Guid, Entry>();
        private static readonly Dictionary<Guid, float> _lastReported = new Dictionary<Guid, float>();
        // 房主端专用: 最近一次为某个 guid 放行丢弃请求的时刻
        private static readonly Dictionary<Guid, float> _recentDrops = new Dictionary<Guid, float>();

        // 按局重置, 由 MatchCoordinator.StartNewSession 调
        public static void Reset()
        {
            _consumed.Clear();
            _lastReported.Clear();
            _recentDrops.Clear();
        }

        // 房主端为一次丢弃请求放行时调用
        public static void MarkDropRequest(Guid guid)
        {
            try
            {
                if (guid == Guid.Empty) return;
                if (_recentDrops.Count >= MaxEntries) _recentDrops.Clear();
                _recentDrops[guid] = Time.realtimeSinceStartup;
            }
            catch
            {
            }
        }

        // 该 guid 是否刚刚被放行过丢弃请求
        // 用来把"先丢弃后消耗"这种结构性竞态识别出来
        public static bool WasDroppedRecently(Guid guid)
        {
            try
            {
                if (guid == Guid.Empty) return false;
                float at;
                if (!_recentDrops.TryGetValue(guid, out at)) return false;
                return Time.realtimeSinceStartup - at < ConflictSeconds;
            }
            catch
            {
                return false;
            }
        }

        // 本局已终结的实例数, 供诊断
        public static int Count { get { return _consumed.Count; } }

        // 供房主端拒绝生成使用
        public static bool IsConsumed(Guid guid)
        {
            try
            {
                if (guid == Guid.Empty) return false;
                Entry entry;
                if (!_consumed.TryGetValue(guid, out entry)) return false;
                // 宽限期内不判: Consume 广播到 DropItemRpc 之间有往返延迟,
                // 刚好压在窗口上属于正常时序, 不能据此拒生成
                return Time.realtimeSinceStartup - entry.At >= GraceSeconds;
            }
            catch
            {
                return false;
            }
        }

        // Item.Consume 入口调用, 记下这个实例号已经终结
        //
        // trusted 的含义: 广播的发送方就是这件物品的持有者。正常消耗必然满足,
        // 而"拿别人的实例号发一条 Consume 想把对方拖下水"不满足, 只降级为观察。
        public static void MarkConsumed(Guid guid, bool trusted)
        {
            try
            {
                if (guid == Guid.Empty) return;
                if (_consumed.Count >= MaxEntries) return;

                Entry old;
                if (_consumed.TryGetValue(guid, out old))
                {
                    // 只保留最强的那条: 不可信记录不许覆盖可信记录
                    if (old.Trusted) return;
                }

                _consumed[guid] = new Entry
                {
                    At = Time.realtimeSinceStartup,
                    Trusted = trusted
                };
            }
            catch
            {
            }
        }

        // 实体或手持物件出现时调用: 若这个实例号已经终结过, 就是复制品
        // 必须放过 Consume 广播到本地清槽的短暂窗口, 否则正常消耗也会命中
        public static void ObserveLive(Guid guid, string source, Vector3 position)
        {
            try
            {
                if (guid == Guid.Empty) return;

                Entry entry;
                if (!_consumed.TryGetValue(guid, out entry)) return;
                if (Time.realtimeSinceStartup - entry.At < GraceSeconds) return;

                float last;
                if (_lastReported.TryGetValue(guid, out last)
                    && Time.realtimeSinceStartup - last < RepeatSeconds) return;
                _lastReported[guid] = Time.realtimeSinceStartup;

                // 累计复活次数, 写回台账
                entry.Revives++;
                _consumed[guid] = entry;

                string detail = source + " 实例号 " + guid.ToString("N").Substring(0, 8)
                    + " 第 " + entry.Revives + " 次";

                // 定级规则:
                //   来源存疑                 -> 永远只记观察, 可能是伪造广播栽赃
                //   可信但只复活过一次         -> 记观察, 重连/重放也会长这样
                //   可信且复活两次及以上       -> 几乎只能是复制品, 够格作废
                if (!entry.Trusted)
                {
                    ExploitGuard.ReportSoft("revive_consumed_item_untrusted", position, detail);
                }
                else if (entry.Revives >= 2)
                {
                    ExploitGuard.ReportHard("revive_consumed_item", position, detail);
                }
                else
                {
                    ExploitGuard.ReportSoft("revive_consumed_item_once", position, detail);
                }
            }
            catch
            {
            }
        }
    }
}

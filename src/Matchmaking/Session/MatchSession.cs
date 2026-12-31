using System;
using System.Collections.Generic;
using RankedPeak.Live;
using RankedPeak.Models;
using RankedPeak.Services;
using UnityEngine;

namespace PeakCSR
{
    // 单局生命周期状态容器: 开局 new, 结束丢弃, 用对象生命周期天然隔离每一局,
    // 彻底取代旧 MatchController 的 48 行手写 ResetMatchRuntime 清零。
    // 与"面板偏好/全局后台任务"相关的字段留在 MatchCoordinator, 这里只放单局绑定状态。
    public sealed class MatchSession
    {
        // ===== 阶段/节奏常量 (原 MatchController 私有常量原值迁移) =====
        public const float LobbyPollIntervalSeconds = 2.5f;
        public const float StartCountdownSeconds = 5f;
        public const float ConvergePollIntervalSeconds = 3f;
        public const float ConvergeMinRoomAgeSeconds = 4f;
        // 握手宽限: 对手进房后给它 30 秒完成 PCSR 握手 (socket 重连窗口较慢)
        public const float HandshakeGraceSeconds = 30f;
        // LoadingLevel 卡死超时: 超时后主动提示并允许重试
        public const float LoadingWatchdogSeconds = 45f;
        // 断线观察窗: race 消失/连接中断后先观察这么久, 期间不判负
        // 60s 覆盖跨境链路常见的 30~60s 间歇性阻断窗口, 避免一次链路抖动就把对局作废
        public const float DisconnectObserveSeconds = 60f;
        // 本机连接异常持续这么久才确认掉线, 避开 socket 瞬断重连抖动
        public const float ConnectivityDownGraceSeconds = 25f;
        // 本机 HTTP 轮询/上报仍新鲜成功时, 不因其 WebSocket 重连而判"本机连接异常"
        public const float LocalHttpAliveGraceSeconds = 20f;
        // 观察窗内对手无实时心跳但服务端快照仍显示对手 HTTP 活跃时, 允许撤销观察窗继续对局
        public const float OpponentHttpAliveWindowSeconds = 25f;
        // 本机连接状态轮询间隔
        public const float ConnectivityCheckIntervalSeconds = 1f;
        // 存活探测 (PING) 发送间隔: 开赛前用来确认对手真的还挂在实时通道上
        public const float PingIntervalSeconds = 2f;
        // 对手连续这么久没发任何包, 判定为已离开 (PING 间隔 2s 的 3 倍容差)
        public const float OpponentPingStaleSeconds = 6f;
        // 大厅请求/房间操作的在途超时: 回调丢失时必须能自己爬起来
        public const float LobbyFetchTimeoutSeconds = 12f;
        public const float RoomOpTimeoutSeconds = 15f;
        // 进入新阶段后的静默期: 这段时间内不采信连接信号
        // 跑图阶段 socket 刚建连, 加载阶段场景切换本来就会短暂抖动, 都不能当掉线
        public const float ConnectivitySettleRunningSeconds = 4f;
        public const float ConnectivitySettleLoadingSeconds = 25f;
        // 对手实时心跳超过这个时长没更新, 才进入"疑似掉线"计时 (RANKED 每秒一帧)
        public const float OpponentHeartbeatStaleSeconds = 15f;
        // 判定对手掉线需要的连续陈旧采样次数
        public const int OpponentHeartbeatStaleProbes = 3;
        // 陈旧采样计数的节流间隔
        public const float OpponentHeartbeatStaleProbeIntervalSeconds = 2f;
        // 作废后留给 VOID 协议送达的时间, 之后才真正退出房间
        public const float VoidBroadcastGraceSeconds = 3f;
        // 结算后的强制回城兜底
        public const float AutoReturnAfterSettleSeconds = 30f;
        // 作废局房间收尾失败后的重试间隔
        public const float VoidRetryIntervalSeconds = 3f;
        // VOID 协议重发窗口: 作废那一刻 socket 往往正在抖动, 单次发送很容易丢
        public const float VoidResendSeconds = 15f;
        public const float VoidResendIntervalSeconds = 0.5f;
        // 投降协议重发窗口: 投降方立刻走 /finish(aborted), 服务端快照会把对手标成 dnf,
        // 单次 WS 发送丢失时对手只能播成"阵亡"而不是"投降"
        public const float ForfeitResendSeconds = 5f;
        public const float ForfeitResendIntervalSeconds = 0.5f;

        // PEAK 送达放弃阈值: 连续这么久都没能把登顶宣告交给实时连接
        // 才承认"本局无法用双端仲裁", 之后才允许按单方事实判胜
        public const float PeakDeliveryGiveUpSeconds = 10f;
        // 赛段用时下限: 再快也不可能 1 秒内从山脚爬到山顶,
        // 小于这个值的一律视为"开局首帧/跳段瞬间"的伪数据
        public const long MinPlausibleSplitMs = 1000L;
        // 赛中 30s 投票换图超时
        public const float RerollVoteTimeoutSeconds = 30f;
        // 开赛请求发出后等"真的进图"的宽限: 超过这段时间仍停在 WaitingOpponent 就认为这次开赛没生效
        public const float StartRetryGraceSeconds = 12f;
        // 开赛重试上限: 连续这么多次仍未进图就放弃本房间, 不让双方在房里互相干等
        public const int MaxStartAttempts = 3;
        // 瞬态网络错误 (SSL/超时/连不上) 的重试上限, 之后才当作真失败拆会话
        public const int MaxTransientLobbyRetries = 5;

        // ===== 房间参数 =====
        public PcsrRuleFormat Format = PcsrRuleFormat.StandardAllPeak;
        public int Ascent;
        public int Route;
        public int Seed;
        // 本局宝石类型 (0 黄 / 1 蓝 / 2 红 / 3 绿, -1 未知)
        public int SeedType = -1;
        public int LevelIndex;
        public string InviteCode = "";
        public bool IsRatedMatch = true;
        // 显式房间可见性标志: 私密邀请房 (CreatePrivate1v1Room 等) 严禁推送到公开实时观战流;
        // 与 IsRatedMatch 正交, 公开不计分局仍可公开观战
        public bool IsPrivateLobby;
        // 玩法维度: 与赛制/天阶正交, 参与匹配隔离与 ELO 倍率
        public PcsrPlaystyle Playstyle = PcsrPlaystyle.Standard;

        // 排队二次校验: 排队期间以 _pending* 为准 (房间值可能已被上一局覆写)
        public bool StrictRulesetJoin;
        public PcsrRuleFormat PendingFormat = PcsrRuleFormat.StandardAllPeak;
        public int PendingAscent;
        public PcsrPlaystyle PendingPlaystyle = PcsrPlaystyle.Standard;

        // 本机最近一次真正参与过的房间号, 用于区分"我自己的局"与"别人遗留的幽灵房"
        public string LastOwnedRaceCode = "";

        // ===== 对手 =====
        public string OpponentSteamId = "";
        public string OpponentName = "";
        public int OpponentElo = 1000;
        public bool OpponentVerified;
        // 本局已为"云端算分基数"预热过对手档案
        public bool OpponentCloudEloRequested;
        public bool HandshakeAcked;
        public float OpponentJoinedTime;
        public float NextHandshakeSendTime;
        public float OpponentProgress;
        public float OpponentStamina = 1f;
        public float OpponentHealth = 1f;
        public bool OpponentDown;

        // 本局是否曾经收到过对端任何 PCSR 包
        public bool EverReceivedPcsrPacket;

        // 本机是否已成功发起过一次真正意义上的移除 (用于移除失败时回滚)
        public string PendingKickSteamId = "";
        public float PendingKickAt = -1f;

        // ===== 握手重发诊断 =====
        // 发出的握手包总数与真正交给实时连接的数量: socket 抖动时两者会背离,
        // 这是区分"我没发出去"和"对端确实没收到"的唯一线索
        public int HandshakeSendCount;
        public int HandshakeSendOkCount;

        // 收包链路未就绪的诊断只打一次
        public bool SilentChannelDiagLogged;

        // ===== 被移出对手冷却 =====
        // 服务端移除玩家后短期内仍返回残留快照, 同一个人会被重新登记成"新对手",
        // 宽限期随之重新起算, 于是出现 踢 -> 重进 -> 再踢 的死循环。
        // 第一次移出冷却 60s; 同一对手第二次之后本次会话内不再移出。
        public const float KickedOpponentCooldownSeconds = 60f;
        public string RecentlyKickedSteamId = "";
        public float RecentlyKickedUntil = -1f;
        public int RecentlyKickedTimes;

        // ===== 进度 =====
        public float SelfProgress;
        public float MyBestProgress;
        public float OppBestProgress;
        // 强制天底局(ascent>=8 且非冲刺): 双方是否进入过天底
        // 用于进度回落修正与 ELO 进度补偿维度
        public bool SelfEnteredNadir;
        public bool OppEnteredNadir;

        // 是否强制要求走天底才能完赛 (与 Ascents.shouldRequireNadir 同口径)
        public bool IsNadirRequiredMatch
        {
            get
            {
                return Format != PcsrRuleFormat.BiomeSprint && Ascent >= SprintRoutePool.NadirRequiredAscent;
            }
        }

        // ===== 计时 =====
        public CsMatchState State = CsMatchState.SearchingLobby;
        public float QueueStartTime = -1f;
        public float MatchStartTime = -1f;
        // 本局权威开赛时刻 (优先取服务端 RaceInfo.StartAt 毫秒时间戳), 防刷分窗口参考时刻
        public long MatchStartAtUnixMs;
        public float RoomEnteredAt;

        // ===== 轮询/收敛 =====
        public bool LobbyFetchInFlight;
        // join/create 未回调前不允许再发起房间操作
        public bool RoomOpInFlight;
        public float NextLobbyPollTime;
        public bool ConvergeFetchInFlight;
        public float ConvergeFetchStartedAt = -1f;
        public float NextConvergePollTime;

        // ===== 开赛倒计时 =====
        public bool HostStartRequested;
        public float StartCountdownUntil = -1f;
        // 本次开赛请求的发出时刻 (倒计时归零那一刻), 开赛看门狗从这里起算
        public float StartAttemptAt = -1f;
        // 连续开赛未生效的次数
        public int StartAttempts;
        // 瞬态网络错误累计次数与退避截止时刻
        public int LobbyErrorRetries;
        public float NextLobbyRetryAt;

        // ===== 登顶宣告与胜负仲裁 =====
        // 我方真实完赛用时 (统计为准, >0 表示已登顶)
        public long SelfPeakMs;
        // 我方是否已广播出自己的 PEAK 包
        public bool SelfPeakBroadcasted;
        // PEAK 包连续发送失败的起点, -1 表示当前没有在失败
        public float SelfPeakSendFailedSince = -1f;
        // PEAK 在放弃阈值内始终没能交给实时连接
        // 此时本机与对手都拿不到对方的登顶用时, 双方各自独立算出"我更快",
        // 双赢是必然结果。判胜必须等这个事实被确认后才允许
        public bool PeakDeliveryExhausted;
        // 收到的对手登顶用时 (>0 表示对手已宣告登顶)
        public long OppPeakMs;
        // 对手 PEAK 包到达的本地时刻, 用于先后仲裁
        public float OppPeakReceivedAt = -1f;
        // 我方 PEAK 广播的本地时刻: 等对端回执的窗口从这里起算
        public float SelfPeakBroadcastAt = -1f;
        // 胜负仲裁已出结果 (防止同一局被裁决两次)
        public bool OutcomeDecided;

        // ===== 阵亡宣告 =====
        // 我方累计死亡次数 (随 DIED 包发给对端)
        public int SelfDeaths;
        // 我方是否已成功广播 DIED 包
        public bool SelfDiedBroadcasted;
        // 本机已按"阵亡即判负"完成本地结算 (防止多路重复裁决)
        public bool SelfDiedConcluded;
        // 是否收到对手阵亡宣告 (唯一能在对手退出房间后仍能判胜的证据)
        public bool OppDiedReceived;
        // 对手宣告的死亡次数
        public int OppDeaths;

        // ===== 存活探测 (PING) =====
        // 下一次发包时刻
        public float NextPingSendAt;
        // 最近一次收到对手任何协议包的时刻, -1 表示从未收到
        public float OpponentLastPacketAt = -1f;
        // 对手握手包声明支持 PING 时才启用严格存活判定
        public bool OpponentPingCapable;

        // ===== 协议版本 =====
        // 对手握手包声明的协议版本; -1 表示"尚未收到握手包"
        public int OpponentProtocolVersion = PcsrProtocol.UnknownProtocolVersion;
        // 是否真的从对手包里读到过版本段
        public bool OpponentProtocolVersionKnown;
        // 双方协议版本不一致时为 true: 阻断开赛
        public bool ProtocolMismatch;

        // ===== 模组集合规 =====
        // 对手握手包自报的违规模组 GUID 列表 (逗号分隔, 空串表示合规或无法判定)
        public string OpponentModViolations = "";
        // 是否真的从对手包里读到过这一段
        public bool OpponentModViolationsKnown;
        // 本端复核后确认对手端确有违规时为 true: 阻断开赛
        public bool ModSetMismatch;
        // 因对手模组违规被拦下时的解释文案 (空表示未拦截)
        public string ModSetBlockReason = "";

        // 本机自身模组集是否已被确认违规 (排队前判定后写入)
        // 与对手侧完全独立: 两者任何一个为真都要阻断开赛
        public bool SelfModBlocked;
        public string SelfModBlockReason = "";

        // ===== 模组版本 =====
        // 对手握手包声明的模组版本 (要求完全相等才允许开赛)
        public string OpponentPluginVersion = "";
        // 是否真的从对手包里读到过版本段 (旧客户端没有这一段的字段内容)
        public bool OpponentPluginVersionKnown;
        // 对手转发的云端最低版本下限 (本机云端不可达时的兜底门槛)
        public string OpponentMinSupported = "";
        // 最后一次算出的有效最低版本下限 (max(本机云端, 对手转发))
        public string EffectiveMinSupported = "";
        // 版本闸门的最近一次判定结果, 供 UI 与看门狗共用
        public PcsrVersionVerdict VersionVerdict = PcsrVersionVerdict.Unknown;
        // 因版本不一致被拦下时的解释文案 (空表示未拦截)
        public string VersionBlockReason = "";

        // 统一的"开赛阻断"文案: 由版本闸门与模组闸门共同决定
        public string BlockReason = "";

        // ===== 在途操作看门狗 =====
        // 大厅请求发出时刻, 超时后强制解锁 LobbyFetchInFlight
        public float LobbyFetchStartedAt = -1f;
        // 房间操作 (join/create/leave) 发出时刻, 超时后强制解锁 RoomOpInFlight
        public float RoomOpStartedAt = -1f;
        // 收敛迁移: leave 已确认完成, 才允许发起 join
        public bool ConvergeLeaveAcked;

        // ===== 场景进入 (区分"从未进图"与"进过图又离开") =====
        // 服务端把 race.Status 改成 loading 时, 本地场景往往还停在 Title。
        // 那个瞬间绝不能把"不在 Level_* 场景"当成"已离开地图", 否则开局第一帧就误作废。
        public bool EnteredMatchSceneOnce;
        public float EnteredMatchSceneAt = -1f;
        // 进图时本地场景的实际名字 (Level_*)
        public string EnteredMatchSceneName = "";

        // ===== 地图一致性 =====
        // 双方必须跑同一张图才有可比性。以下任一不成立就说明本机根本没有加载本局的图:
        //   1) 进了图, 且场景名属于本局 (Level_* 与地图身份对得上)
        //   2) 场景里的进度点表与本局路线区间解析得出来
        // 只在"地图确实不一致"时才置位, 不做任何猜测
        public bool MapIdentityMismatch;
        public string MapIdentityMismatchReason = "";

        // 标记"本机加载的图与房间不一致", 只记录第一次
        public void FlagMapIdentityMismatch(string reason)
        {
            if (MapIdentityMismatch) return;
            MapIdentityMismatch = true;
            MapIdentityMismatchReason = reason ?? "";
            PcsrLog.LogWarning("[PeakCSR] 本局地图身份不一致: " + MapIdentityMismatchReason
                + " (房间=" + InviteCode + " seed=" + Seed + " level=" + LevelIndex + ")");
        }

        // ===== 作废 / 断线 =====
        public bool MatchVoided;
        public string VoidReason = "";
        // 稳定作废原因短码 (ASCII, 上报云端 voidReason 用; 与本地化显示文案 VoidReason 分离)
        public string VoidCode = "";
        public bool VoidSubmitted;
        // VOID 协议是否已确认交给实时连接 (未送达时由 Guardian 持续补发)
        public bool VoidBroadcasted;
        public float NextVoidResendAt;
        public float VoidResendUntil;
        // 投降协议是否已确认交给实时连接 (未送达时由 Guardian 持续补发)
        public bool ForfeitBroadcasted;
        // 本机是否真的通过投降按钮主动认输 (区分登顶判负/收房超时)
        public bool SelfForfeitedVoluntarily;
        // 收到过对手明确的 FORFEIT 协议包
        public bool OppForfeitReceived;
        public float NextForfeitResendAt;
        public float ForfeitResendUntil;
        // 房主侧对手移除是否已尝试过 (只做一次, 避免每帧调用服务端)
        public bool OpponentRemovalAttempted;
        public bool DisconnectConfirmed;
        public bool ObservingDisconnect;
        // 本局已撤销观察窗的次数: 对端真的不在时会出现"进窗-恢复"反复, 超过上限直接作废
        public int DisconnectRecoverCount;
        // 同一局允许的最大撤销次数, 超过即认定对端确实没了
        public const int MaxDisconnectRecovers = 3;
        // 一次性广播标记: 同一条提示每局只推一次, 避免轮询重复刷屏
        public bool StartAnnounced;
        public float LastCountdownShown = -1f;
        public bool SelfPeakAnnounced;
        public bool OppPeakAnnounced;
        public bool SelfDnfAnnounced;
        public bool OppDnfAnnounced;
        public bool OppDcAnnounced;
        public bool RoomClosingAnnounced;
        public float DisconnectObserveUntil;
        public string DisconnectReason = "";
        public bool ObservationNeedsLiveEvidence;
        public bool OpponentDepartedObserved;
        // 本帧快照里对手刚消失 (仅用于就绪/倒计时阶段埋点)
        public bool RaceJustLostOpponent;
        // 对手 Live 心跳开始停滞的时刻, -1 表示心跳新鲜。
        // 服务端快照在对手掉线后会一直停在 running, 这条实时信号是发现对手已经没了的唯一通道
        public float OpponentHeartbeatStaleSince = -1f;
        // 这段停滞窗口内已经连续确认陈旧的采样次数
        public int OpponentHeartbeatStaleProbeCount;
        // 下一次允许推进陈旧采样计数的时刻
        public float NextHeartbeatStaleCheck;
        // 最近一次在实时 socket 上看到对手槽位的时刻 (-1 表示本轮从未见到)
        public float OpponentSlotSeenAt = -1f;
        // 本局是否成功连上过实时通道: 从没连上就不拿它的断线当信号
        public bool LiveEverConnected;
        public float ConnectivityDownSince = -1f;
        // 进入观察窗时本机 HTTP 是否仍存活 (仅 Live WS 异常): 影响恢复文案展示
        public bool ObservingWithHttpAlive;
        public float NextConnectivityCheck;
        // 当前观察阶段与其进入时间, 用于阶段切换后的静默期
        public CsMatchState WatchedPhase = CsMatchState.Idle;
        public float PhaseEnteredAt;

        // ===== LoadingLevel 看门狗 =====
        public float LoadingSince = -1f;

        // 玩家在过渡动作 (加载恢复/换房) 期间点了离开: 过渡结束后再执行, 不能直接丢掉
        public bool PendingLeaveRequest;
        // 实时 socket 可用时刻: 握手宽限期从这一刻起算
        public float LiveConnectedSince = -1f;

        // ===== 串行化过渡 =====
        public bool TransitionInFlight;
        public float TransitionDeadline;
        // 换房迁移中: 抑制旧房关闭时的空 race 回调
        public bool SwitchingRerollRoom;

        // ===== 幽灵开赛守卫 =====
        // 守卫自己的计时起点
        public float GhostGuardSince = -1f;

        // ===== 房间操作代际 =====
        public int RoomOpGeneration;
        // 最近一次房间操作的类型 (join / create / converge), 仅用于如实报错文案
        public string LastLobbyOpKind = "";
        // 主动清理迟到房间时置位
        public bool SuppressRaceClosedTeardown;

        // ===== 服务端提前收尾 =====
        public bool RaceRetiredByServer;
        public float RaceRetiredAt = -1f;
        // 该播报每局只推一次
        public bool RaceRetiredAnnounced;
        // 退房/换房后的一段时间内, RaceUpdated(null) 属于预期内的关闭
        public float SuppressRaceClosedUntil = -1f;
        public const float SuppressRaceClosedWindowSeconds = 5f;
        // 排队/建房意图窗口: 会话对象可能在中途被销毁, 地图遮蔽闸门靠它兜底
        public const float QueueIntentHideSeconds = 30f;

        // ===== 赛中 30s 双人投票 (换图 / 平局共用状态机) =====
        //
        // 双方同意 -> 本局作废 -> 3 秒后回主菜单;
        // 换图额外沿用当前赛制重排并在新会话里事后校验对手身份
        public readonly PairVoteState RerollVote = new PairVoteState();
        public readonly PairVoteState DrawVote = new PairVoteState();

        // 兼容旧调用点: 换图票状态代理到 RerollVote
        public bool MyRerollVoteActive { get { return RerollVote.MyActive; } set { RerollVote.MyActive = value; } }
        public bool OppRerollVoteActive { get { return RerollVote.OppActive; } set { RerollVote.OppActive = value; } }
        public float RerollVoteDeadline { get { return RerollVote.Deadline; } set { RerollVote.Deadline = value; } }
        public bool MyDrawVoteActive { get { return DrawVote.MyActive; } set { DrawVote.MyActive = value; } }
        public bool OppDrawVoteActive { get { return DrawVote.OppActive; } set { DrawVote.OppActive = value; } }
        public float DrawVoteDeadline { get { return DrawVote.Deadline; } set { DrawVote.Deadline = value; } }

        public int ProposedSeed;
        public int ProposedLevelIndex;
        public int ProposedRoute;

        public PairVoteState Vote(PairVoteKind kind)
        {
            return kind == PairVoteKind.Draw ? DrawVote : RerollVote;
        }

        public bool OtherVoteActive(PairVoteKind kind)
        {
            return Vote(kind == PairVoteKind.Draw ? PairVoteKind.Reroll : PairVoteKind.Draw).AnyActive;
        }

        public bool AnyVoteActive
        {
            get { return RerollVote.AnyActive || DrawVote.AnyActive; }
        }

        public void ClearAllVotes()
        {
            RerollVote.Reset();
            DrawVote.Reset();
        }

        // 本局已进入"投票后收尾"流程 (作废 + 等待回城, 期间不再判负/再投票)
        public bool VoteLeaveArmed;
        // 回主菜单的时刻 (迁移期内所有掉线判定让路)
        public float VoteLeaveAt = -1f;
        // 回城后是否自动重排 (换图 true / 平局 false)
        public bool VoteLeaveQueueAfterReturn;

        // 兼容旧调用点: 换图重开语义与通用投票收尾一致
        public bool RerollRematchArmed { get { return VoteLeaveArmed; } set { VoteLeaveArmed = value; } }
        public float RerollRematchLeaveAt { get { return VoteLeaveAt; } set { VoteLeaveAt = value; } }

        // 换图重开的事后约束: 本次匹配期望撞到的对手 SteamId
        // 会话对象会被销毁重建, 跨会话的期望值存在 MatchCoordinator 层,
        // 这里只是"本次会话生效的那一份"
        public string ExpectedOpponentSteamId = "";
        // 期望对手不符时累计放弃过的房间数, 超过上限就退回普通匹配
        public int RematchMismatchDrops;

        public const int MaxRematchMismatchDrops = 3;
        // 同意换图到真正回城的间隔 (留出作废上报与 VOID 送达时间)
        public const float RematchLeaveDelaySeconds = 3f;
        // 换图重开的期望对手有效期: 超时后按普通匹配处理, 不无限期排除他人
        public const float RematchExpectWindowSeconds = 120f;
        // 地图身份最近一次变化的时刻, 用于推迟赛段区间登记
        public float MapIdentityChangedAt = -1f;

        // 投票收尾期: 从"双方同意"到"回城完成"之间, 心跳/掉线/结算一律让路
        public bool RerollMigrating
        {
            get { return VoteLeaveArmed; }
        }

        // ===== 作废延迟退房 =====
        public float RetireLobbyAt = -1f;

        // 本局给出结论的时刻 (完赛/判负/作废都会写)
        // 用途: 结算后的强制回城兜底, 与是否已经退房无关
        public float SettledAt = -1f;
        // 权威结算结论: 由 MatchSettlementService.ConcludeMatchInternal 写入, 供实时观战终局与战报保持完全一致
        public string SettledWinnerSteamId = "";
        public string SettledEndReason = "";

        // ===== 自定义规则降级 =====
        // 房间被检出非原版规则时, 本局强制降为不计分 (仍正常跑图与显示胜负)
        public bool RuleDowngraded;
        public string RuleDowngradeReason = "";

        // 降低为不计分, 返回 true 表示本次是首次降级 (调用方据此决定是否推提示)
        // 只允许降级不允许升级: 规则一旦脏过, 本局就不该再计分
        public bool DowngradeToUnrated(string desc)
        {
            bool wasRated = IsRatedMatch;
            IsRatedMatch = false;
            if (RuleDowngraded && !wasRated) return false;
            RuleDowngraded = true;
            RuleDowngradeReason = desc ?? "";
            return wasRated;
        }

        // ===== 本局分段与数据采集 =====
        public readonly SplitTracker Splits = new SplitTracker();
        // 本局双方攀爬曲线 (进度-时间), 随战报上送供网站绘制
        public readonly ClimbCurveTracker Curves = new ClimbCurveTracker();
        // 本局异常状态累计与昏迷/死亡计数 (随实时心跳与战报上送)
        public readonly AfflictionStatsTracker AffStats = new AfflictionStatsTracker();
        private bool _curveLastOppDown;
        private int _curveLastSelfDeaths;
        private int _curveLastOppDeaths;
        // 赛段规划 (由 SessionSegmentPlanner 承担)
        private readonly SessionSegmentPlanner _segmentPlanner;
        // 服务端快照同步 (由 SessionRaceSync 承担)
        private readonly SessionRaceSync _raceSync;

        // 当前本局的段边界快照; 未登记时返回 Invalid, 调用方必须放弃计算止步比例
        public SegmentProgressPlan CurrentSegmentPlan { get { return _segmentPlanner.CurrentSegmentPlan; } }
        public long NadirEntryMs { get { return _segmentPlanner.NadirEntryMs; } }
        public long OppNadirEntryMs;

        // 每帧安全: 未构建成功且不在退避期时才真正尝试
        public void TickSegmentPlan() { _segmentPlanner.TickSegmentPlan(); }

        public string StatusMessage = "";

        private readonly IRankedPeakGateway _gw;
        private readonly Action _notify;
        private MatchSettlementService _settlement;

        // 供协作类 (SessionRaceSync 等) 访问的只读入口
        internal IRankedPeakGateway Gateway { get { return _gw; } }
        internal MatchSettlementService SettlementService { get { return _settlement; } }

        public MatchSession(IRankedPeakGateway gw, PcsrRuleFormat format, int ascent, bool rated, float queueStartTime, Action notify,
            PcsrPlaystyle playstyle = PcsrPlaystyle.Standard)
        {
            _gw = gw;
            _segmentPlanner = new SessionSegmentPlanner(this, gw);
            _raceSync = new SessionRaceSync(this, gw);
            Format = format;
            Ascent = RoomMagicCodec.ClampAscent(ascent);
            IsRatedMatch = rated;
            Playstyle = Playstyles.Clamp(playstyle);
            PendingPlaystyle = Playstyle;
            QueueStartTime = queueStartTime;
            _notify = notify;
        }

        public void AttachSettlement(MatchSettlementService settlement)
        {
            _settlement = settlement;
        }

        public void Notify()
        {
            if (_notify != null) _notify();
        }

        // 单局只结算一次的幂等闸门 (护栏 4): 三条作废路径共用
        public bool CanConclude()
        {
            return State != CsMatchState.Finished && !VoidSubmitted;
        }

        // 排队已耗时 (秒), 未在排队时返回 0
        public float QueueElapsedSeconds
        {
            get
            {
                if (QueueStartTime < 0f) return 0f;
                if (State != CsMatchState.SearchingLobby && State != CsMatchState.WaitingOpponent) return 0f;
                return Math.Max(0f, Now() - QueueStartTime);
            }
        }

        // 投票/投降/ESC 退出统一解锁门槛: 双方都已进图且开赛满 60 秒
        public const float RerollVoteMinElapsedSeconds = BehaviorRules.ActionUnlockSeconds;

        // 投降是否已解锁 (开赛满 60 秒)
        public bool CanForfeit
        {
            get
            {
                if (State == CsMatchState.WaitingOpponent) return true;
                if (State != CsMatchState.Running && State != CsMatchState.Countdown) return false;
                if (MatchStartTime < 0f) return false;
                return Now() - MatchStartTime >= BehaviorRules.ActionUnlockSeconds;
            }
        }

        public int ForfeitUnlockRemainingSeconds
        {
            get
            {
                if (State != CsMatchState.Running || MatchStartTime < 0f) return 0;
                float remain = BehaviorRules.ActionUnlockSeconds - (Now() - MatchStartTime);
                return remain <= 0f ? 0 : Mathf.CeilToInt(remain);
            }
        }

        public bool CanLeaveNow
        {
            get
            {
                if (State != CsMatchState.Running && State != CsMatchState.Countdown) return true;
                if (MatchStartTime < 0f) return true;
                return Now() - MatchStartTime >= BehaviorRules.ActionUnlockSeconds;
            }
        }

        public int LeaveUnlockRemainingSeconds
        {
            get
            {
                if (State != CsMatchState.Running || MatchStartTime < 0f) return 0;
                float remain = BehaviorRules.ActionUnlockSeconds - (Now() - MatchStartTime);
                return remain <= 0f ? 0 : Mathf.CeilToInt(remain);
            }
        }

        // 地图身份变化后等多久才允许登记赛段区间 (留出读图/切场景时间)
        public const float MapReloadSettleSeconds = 20f;

        public bool CanInitiateVote
        {
            get
            {
                if (State != CsMatchState.Running) return false;
                if (MatchStartTime < 0f) return false;
                // 对手不在房内时发出去也只会空等超时
                if (string.IsNullOrEmpty(OpponentSteamId)) return false;
                return Now() - MatchStartTime >= RerollVoteMinElapsedSeconds;
            }
        }

        public bool CanInitiateReroll { get { return CanInitiateVote; } }

        // 解锁剩余秒数; 已解锁或不在跑图阶段返回 0
        public int RerollUnlockRemainingSeconds
        {
            get
            {
                if (State != CsMatchState.Running || MatchStartTime < 0f) return 0;
                float remain = RerollVoteMinElapsedSeconds - (Now() - MatchStartTime);
                return remain <= 0f ? 0 : Mathf.CeilToInt(remain);
            }
        }

        public int RerollVoteRemainingSeconds
        {
            get { return RerollVote.RemainingSeconds(Now()); }
        }

        public int DrawVoteRemainingSeconds
        {
            get { return DrawVote.RemainingSeconds(Now()); }
        }

        private static float Now()
        {
            return Time.realtimeSinceStartup;
        }

        public void ResetOpponentInfo()
        {
            OpponentSteamId = "";
            OpponentName = "";
            OpponentElo = 1000;
            OpponentVerified = false;
            HandshakeAcked = false;
            OpponentProgress = 0f;
            OpponentBestCleanup();
            OpponentStamina = 1f;
            OpponentHealth = 1f;
            OpponentDown = false;
            OpponentJoinedTime = 0f;
            NextHandshakeSendTime = 0f;
            // 对手不在了, 之前算好的开赛倒计时作废
            StartCountdownUntil = -1f;
            HostStartRequested = false;
            // 换人后开赛重试计数也要清零, 否则新对手会被上一任的失败次数拖累
            StartAttemptAt = -1f;
            StartAttempts = 0;
            OpponentHeartbeatStaleSince = -1f;
            OpponentHeartbeatStaleProbeCount = 0;
            NextHeartbeatStaleCheck = 0f;
            OpponentSlotSeenAt = -1f;
            // 换人后上一任对手的存活证据与握手诊断全部清零
            OpponentLastPacketAt = -1f;
            OpponentPingCapable = false;
            NextPingSendAt = 0f;
            HandshakeSendCount = 0;
            HandshakeSendOkCount = 0;
            // 诊断限流标记同样按对手隔离, 否则第二个对手的链路故障会被吞掉
            SilentChannelDiagLogged = false;
            ResetOpponentGateState();
            // 合成阻塞同样要跟着重算
            BlockReason = SelfModBlocked ? SelfModBlockReason
                : (ModSetMismatch ? ModSetBlockReason : VersionBlockReason);
        }

        // 按对手绑定的协议版本 / 模组门禁状态: 换人时必须整体清零重判
        internal void ResetOpponentGateState()
        {
            // 换人后协议版本必须重新协商, 否则新对手会继承上一任的版本判定
            OpponentProtocolVersion = PcsrProtocol.UnknownProtocolVersion;
            OpponentProtocolVersionKnown = false;
            ProtocolMismatch = false;
            // 模组集合规同样是按人绑定的, 换人必须清零重判
            OpponentModViolations = "";
            OpponentModViolationsKnown = false;
            ModSetMismatch = false;
            ModSetBlockReason = "";
            // 模组版本同理: 不清会让新对手直接继承上一任的拦截状态
            OpponentPluginVersion = "";
            OpponentPluginVersionKnown = false;
            OpponentMinSupported = "";
            EffectiveMinSupported = "";
            VersionVerdict = PcsrVersionVerdict.Unknown;
            VersionBlockReason = "";
        }

        // 这名对手是否刚刚被我们移出过 (冷却期内不再重复移出)
        public bool IsRecentlyKicked(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return false;
            if (string.IsNullOrEmpty(RecentlyKickedSteamId)) return false;
            if (!string.Equals(steamId, RecentlyKickedSteamId, StringComparison.Ordinal)) return false;
            return Now() < RecentlyKickedUntil;
        }

        // ===== 移除结果追踪 =====
        // 发起移除: 先临时挂起冷却, 并记录待确认的移除
        public void BeginOpponentKick(string steamId)
        {
            if (string.IsNullOrEmpty(steamId)) return;
            PendingKickSteamId = steamId;
            PendingKickAt = Now();
            if (string.Equals(steamId, RecentlyKickedSteamId, StringComparison.Ordinal))
            {
                RecentlyKickedTimes++;
            }
            else
            {
                RecentlyKickedSteamId = steamId;
                RecentlyKickedTimes = 1;
            }
            // 同一对手第二次之后本次会话内不再移出: 它多半是装了 PCSR 但链路持续丢包的真人
            RecentlyKickedUntil = RecentlyKickedTimes >= 2
                ? float.PositiveInfinity
                : Now() + KickedOpponentCooldownSeconds;
        }

        // 移除被确认生效 (快照里该对手已消失): 冷却保留, 清掉待确认标记
        public void ConfirmOpponentKick()
        {
            PendingKickSteamId = "";
            PendingKickAt = -1f;
        }

        // 移除迟迟没有生效: 撤销本次冷却, 让握手侧下一轮可以重新尝试
        public void RollbackOpponentKick()
        {
            if (string.IsNullOrEmpty(PendingKickSteamId)) return;
            PendingKickSteamId = "";
            PendingKickAt = -1f;
            if (RecentlyKickedTimes > 0) RecentlyKickedTimes--;
            if (RecentlyKickedTimes <= 0)
            {
                RecentlyKickedSteamId = "";
                RecentlyKickedUntil = -1f;
                RecentlyKickedTimes = 0;
            }
        }

        // 换人/离开时清掉对手峰值
        private void OpponentBestCleanup()
        {
            OppBestProgress = 0f;
        }

        // 重开一局时的运行态重置 (单局对象复用但地图换了, 进度基准必须重新起算)
        public void ResetForNewRace()
        {
            // 曲线与异常统计按局隔离: 换图重开后新局从零采样
            Curves.Clear();
            AffStats.Clear();
            _curveLastOppDown = false;
            _curveLastSelfDeaths = 0;
            _curveLastOppDeaths = 0;
            // 换局后段边界必须重新登记, 旧快照属于上一张图
            _segmentPlanner.ResetForNewRace();

            MyBestProgress = 0f;
            OppBestProgress = 0f;
            SelfProgress = 0f;
            OpponentProgress = 0f;
            SelfEnteredNadir = false;
            OppEnteredNadir = false;
            ClearAllVotes();
            VoteLeaveArmed = false;
            VoteLeaveAt = -1f;
            VoteLeaveQueueAfterReturn = false;
            StartAnnounced = false;
            LastCountdownShown = -1f;
            // 换图重开: 上一局预测的宝石类型必须清零
            SeedType = -1;
            // 换图重开: 上一局的登顶宣告与仲裁状态必须清零, 否则新局会被旧结果锁死
            SelfPeakMs = 0L;
            OppPeakMs = 0L;
            SelfPeakBroadcasted = false;
            SelfPeakBroadcastAt = -1f;
            SelfPeakSendFailedSince = -1f;
            PeakDeliveryExhausted = false;
            OppPeakReceivedAt = -1f;
            OutcomeDecided = false;
            SelfPeakAnnounced = false;
            OppPeakAnnounced = false;
            SelfDnfAnnounced = false;
            OppDnfAnnounced = false;
            OppDcAnnounced = false;
            // 阵亡宣告按局重置, 否则第二局会被上一局的 DIED 直接判负/判胜
            SelfDeaths = 0;
            SelfDiedBroadcasted = false;
            SelfDiedConcluded = false;
            OppDiedReceived = false;
            OppDeaths = 0;
            ForfeitBroadcasted = false;
            NextForfeitResendAt = 0f;
            ForfeitResendUntil = 0f;
            OpponentLastPacketAt = -1f;
            RoomClosingAnnounced = false;
            // 换图/重开一局: 上一局的结算时刻与结论不能留到新一局
            SettledAt = -1f;
            SettledWinnerSteamId = "";
            SettledEndReason = "";
            VoidCode = "";
            VoidReason = "";
            MatchVoided = false;
            VoidSubmitted = false;
            OpponentHeartbeatStaleSince = -1f;
            OpponentHeartbeatStaleProbeCount = 0;
            NextHeartbeatStaleCheck = 0f;
            OpponentSlotSeenAt = -1f;
            MatchStartTime = -1f;
            MatchStartAtUnixMs = 0L;
            StartCountdownUntil = -1f;
            HostStartRequested = false;
            StartAttemptAt = -1f;
            StartAttempts = 0;
            SweepProgressState();
        }

        // 进度基准只在这里 (换局) 与开新会话时重置, 不做静态直调, 避免跨会话串味
        private static void SweepProgressState()
        {
            ProgressMonotonicState.Reset();
        }

        // 当前这次 join 是不是恢复到"我自己刚才那局" (重试/观察窗恢复都会走到这里)
        public bool IsJoiningOwnActiveRace(RaceInfo race)
        {
            if (race == null || string.IsNullOrEmpty(race.InviteCode)) return false;
            if (!string.Equals(race.InviteCode, LastOwnedRaceCode, StringComparison.OrdinalIgnoreCase)) return false;
            return string.Equals(race.InviteCode, InviteCode, StringComparison.OrdinalIgnoreCase)
                || SwitchingRerollRoom
                || TransitionInFlight;
        }


        // 服务端房间快照同步 (委托 SessionRaceSync)
        public void SyncFromRaceInfo(RaceInfo race) { _raceSync.Sync(race); }

        // ===== 对局状态广播 (每局每条只推一次) =====

        // 计时器篡改的容差窗口
        //
        // MatchStartTime 取的是 Time.realtimeSinceStartup (墙钟, 不受 timeScale 影响),
        // 且 RaceService 开赛时会调 ResyncStart 把计时起点对齐到同一时刻,
        // 所以 (当前墙钟 - MatchStartTime) 是本机真实经过的时间, 可信度高于 RaceTimer
        private const long TimerTamperToleranceMs = 10000L;

        // 采样双方当前进度到攀爬曲线 (仅 Running 阶段; 由房间快照同步每次调用)
        // 采样瞬时进度以保留真实回落 (绕路/摔落), 孤立毛刺由 ClimbCurveTracker.DropIsolatedDips 负责剔除;
        // 已完赛一方的终点由结算时 Seal*Finish 用权威用时补写
        public void RecordClimbSamples(RaceParticipant self, RaceParticipant opp)
        {
            if (State != CsMatchState.Running || MatchStartTime < 0f) return;
            long elapsed = WallClockElapsedMs();
            if (elapsed <= 0L) return;
            if (self != null && self.State != "finished")
            {
                Curves.RecordSelf(elapsed, SelfProgress);
            }
            if (opp != null && opp.State != "finished")
            {
                Curves.RecordOpp(elapsed, OpponentProgress);
            }
            if (SelfDeaths > _curveLastSelfDeaths)
            {
                _curveLastSelfDeaths = SelfDeaths;
                Curves.RecordSelfEvent("death", elapsed, SelfProgress);
            }
            if (OppDeaths > _curveLastOppDeaths)
            {
                _curveLastOppDeaths = OppDeaths;
                Curves.RecordOppEvent("death", elapsed, OpponentProgress);
            }
            if (OpponentDown && !_curveLastOppDown)
            {
                Curves.RecordOppEvent("down", elapsed, OpponentProgress);
            }
            _curveLastOppDown = OpponentDown;
            AffStats.ObserveOpp(OpponentDown, OppDeaths);
        }

        // 本机从开赛到现在实际经过的墙钟毫秒; 尚未开赛返回 0
        public long WallClockElapsedMs()
        {
            if (MatchStartTime < 0f) return 0L;
            long ms = (long)((Time.realtimeSinceStartup - MatchStartTime) * 1000f);
            return ms > 0L ? ms : 0L;
        }

        // 用时下限校正: 明显短于墙钟经过时间的用时一律抬到墙钟值
        //
        // 统一出口, 因为完赛用时有三条写入路径 (stats.won 信号 / 终点篝火 / RANKED 权威记录),
        // 每条各自读计时器, 只在其中一处校验会被绕过。all 三条都走这里
        public long SanitizePeakMs(long elapsedMs)
        {
            if (elapsedMs <= 0) return elapsedMs;
            long wallMs = WallClockElapsedMs();
            if (wallMs <= 0) return elapsedMs;
            if (elapsedMs + TimerTamperToleranceMs >= wallMs) return elapsedMs;

            PcsrLog.LogWarning("[PeakCSR] 完赛用时 " + elapsedMs + "ms 明显短于墙钟经过的 "
                + wallMs + "ms，判定计时器被篡改，改用墙钟值。");
            return wallMs;
        }

        // 我方登顶: 记录用时并广播 PEAK 包给对手
        public void AnnounceSelfPeak(long elapsedMs)
        {
            // 非正用时不是真实登顶时间, 直接拒绝记录与广播 (与对手侧同一规则)
            if (elapsedMs <= 0)
            {
                PcsrLog.LogWarning("[PeakCSR] 忽略非正的我方完赛用时 (" + elapsedMs + "ms)，不广播 PEAK。");
                return;
            }

            // 墙钟下限校验: 命中说明计时器被重置或被外部改写, 不让篡改换来减时
            elapsedMs = SanitizePeakMs(elapsedMs);

            if (SelfPeakMs <= 0) SelfPeakMs = elapsedMs;
            if (!SelfPeakAnnounced)
            {
                SelfPeakAnnounced = true;
                string clock = CsrFormat.FormatClock(SelfPeakMs / 1000.0);
                _gw.PushSystemChat(CsrLoc.T("chat.match.self_peak", clock));
            }
            // 广播登顶宣告 (重发是安全的, 对手侧只认第一条)
            // 只有网关确认包已交给实时连接才算"已广播": socket 未就绪时必须保持 false,
            // 否则 Tick 不再重发, 仲裁可能在对端没收到 PEAK 的情况下判我方胜
            if (!SelfPeakBroadcasted)
            {
                if (_gw.SendChat(PcsrProtocol.EncodePeak(SelfPeakMs, SelfEnteredNadir)))
                {
                    SelfPeakBroadcasted = true;
                    SelfPeakBroadcastAt = Now();
                    SelfPeakSendFailedSince = -1f;
                }
                else if (!PeakDeliveryExhausted)
                {
                    // 持续失败到阈值才放弃: 短暂抖动仍然有机会把 PEAK 补送给对手,
                    // 提前放弃会让本该由双端仲裁的局退化成单方判定
                    float now = Now();
                    if (SelfPeakSendFailedSince < 0f)
                    {
                        SelfPeakSendFailedSince = now;
                    }
                    else if (now - SelfPeakSendFailedSince >= PeakDeliveryGiveUpSeconds)
                    {
                        PeakDeliveryExhausted = true;
                        PcsrLog.LogWarning("[PeakCSR] 登顶宣告在 " + PeakDeliveryGiveUpSeconds
                            + "s 内始终未能送达对手 (实时 socket 不可用)，本局胜负只能按单方事实判定。");
                    }
                }
            }
            // 等对手期间房间会在 AutoEndMs 后关闭, 顺手把倒计时也广播掉
            AnnounceRoomClosing();
        }

        // 记录收到的对手登顶宣告 (重复包只认第一条)
        public void NoteOpponentPeak(long elapsedMs, bool opponentEnteredNadir = false)
        {
            if (opponentEnteredNadir) OppEnteredNadir = true;
            if (OppPeakMs > 0) return;
            if (elapsedMs <= 0)
            {
                PcsrLog.LogWarning("[PeakCSR] 忽略对手的非正完赛用时 (" + elapsedMs + "ms)，继续等待有效 PEAK。");
                return;
            }
            OppPeakMs = elapsedMs;
            OppPeakReceivedAt = Now();
            if (!OppPeakAnnounced)
            {
                OppPeakAnnounced = true;
                double sec = OppPeakMs / 1000.0;
                _gw.PushSystemChat(CsrLoc.T("chat.match.opp_peak", OpponentName, CsrFormat.FormatClock(sec)));
            }

            // 对手侧分段同理: 进度点索引投影只能证明"爬到了", 完赛时刻要由 PEAK 包写
            try
            {
                if (!string.IsNullOrEmpty(OpponentSteamId))
                {
                    EnsureRouteSpanRegistered();
                    Splits.ObserveCompletion(OpponentSteamId, Splits.FinalSegmentKey,
                        Splits.FinalBoundaryIndex, elapsedMs);
                    // 战报已弹出时对手终段才到: 就地补上对方的终段用时
                    MatchSettlementService.RefreshOpponentSplitsInPostMatch(this);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 对手终段记录失败: " + ex.Message);
            }
        }

        // 本局已结算后收到的迟到 PEAK: 只补战报里的对手终段, 不再播报也不改判
        public void NoteOpponentPeakForPostMatch(long elapsedMs, bool opponentEnteredNadir = false)
        {
            if (opponentEnteredNadir) OppEnteredNadir = true;
            if (OppPeakMs > 0) return;
            if (elapsedMs <= 0) return;
            OppPeakMs = elapsedMs;
            OppPeakReceivedAt = Now();
            try
            {
                if (!string.IsNullOrEmpty(OpponentSteamId))
                {
                    EnsureRouteSpanRegistered();
                    Splits.ObserveCompletion(OpponentSteamId, Splits.FinalSegmentKey,
                        Splits.FinalBoundaryIndex, elapsedMs);
                    MatchSettlementService.RefreshOpponentSplitsInPostMatch(this);
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 迟到的对手终段补记失败: " + ex.Message);
            }
        }

        // 我方点亮篝火: 把权威分段用时当场发给对手
        public void AnnounceLocalSplit(int boundaryIndex, long elapsedMs, string segmentKey = null)
        {
            if (State != CsMatchState.Running) return;
            if (MatchVoided || DisconnectConfirmed || VoidSubmitted) return;
            if (string.IsNullOrEmpty(OpponentSteamId)) return;
            if (boundaryIndex < 0 || elapsedMs <= 0) return;
            try
            {
                _gw.SendChat(PcsrProtocol.EncodeSplit(boundaryIndex, elapsedMs, segmentKey));
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 发送分段打卡失败: " + ex.Message);
            }
        }

        private bool _nadirEnterAnnounced;

        public void AnnounceSelfNadirEntry(long elapsedMs)
        {
            if (_nadirEnterAnnounced || elapsedMs <= 0) return;
            _nadirEnterAnnounced = true;
            try
            {
                _gw.SendChat(PcsrProtocol.EncodeNadirEnter(elapsedMs));
            }
            catch { }
        }

        // 收到对手进入天底宣告: 记录主山末段完成时间, 标记对手已进入天底
        public void NoteOpponentNadirEntry(long elapsedMs)
        {
            if (string.IsNullOrEmpty(OpponentSteamId) || elapsedMs <= 0) return;
            try
            {
                EnsureRouteSpanRegistered();
                OppEnteredNadir = true;
                OppNadirEntryMs = elapsedMs;
                int boundary = Splits.PreFinalBoundaryIndex >= 0 ? Splits.PreFinalBoundaryIndex : 4;
                string key = null;
                List<BiomeSegment> segs = BuildRouteSegments();
                if (segs != null && segs.Count >= 2)
                {
                    BiomeSegment pre = segs[segs.Count - 2];
                    boundary = pre.LastPointIdx;
                    key = pre.Key;
                }
                Splits.ObserveCampfire(OpponentSteamId, key, boundary, elapsedMs);
                MatchSettlementService.RefreshOpponentSplitsInPostMatch(this);
            }
            catch { }
        }

        // 收到对手的篝火分段打卡: 以篝火优先级写入, 覆盖进度点投影值
        public void NoteOpponentSplit(int boundaryIndex, long elapsedMs, string segmentKey = null)
        {
            if (string.IsNullOrEmpty(OpponentSteamId)) return;
            if (boundaryIndex < 0 || elapsedMs <= 0) return;
            try
            {
                EnsureRouteSpanRegistered();
                List<BiomeSegment> segs = BuildRouteSegments();
                bool matchedSeg = false;
                string segKey = null;
                if (segs != null)
                {
                    string cleanKey = PcsrProtocol.SanitizeSegmentKey(segmentKey);
                    if (!string.IsNullOrEmpty(cleanKey))
                    {
                        for (int i = 0; i < segs.Count; i++)
                        {
                            if (!string.Equals(segs[i].Key, cleanKey, StringComparison.Ordinal)) continue;
                            if (segs[i].IsFinal || string.Equals(segs[i].Key, "NADIR", StringComparison.Ordinal)) return;
                            boundaryIndex = segs[i].LastPointIdx;
                            segKey = segs[i].Key;
                            matchedSeg = true;
                            break;
                        }
                    }
                    if (!matchedSeg)
                    {
                        for (int i = 0; i < segs.Count; i++)
                        {
                            if (segs[i].LastPointIdx != boundaryIndex) continue;
                            segKey = segs[i].Key;
                            matchedSeg = true;
                            // 天底段的边界与终段槽位独立, 主山段只要不是 IsFinal 就接收
                            if (string.Equals(segKey, "NADIR", StringComparison.Ordinal)) return;
                            if (segs[i].IsFinal) return;
                            break;
                        }
                    }
                }
                if (!matchedSeg)
                {
                    if (Splits.RouteStartIndex >= 0 && boundaryIndex < Splits.RouteStartIndex) return;
                    if (Splits.RouteEndIndex >= 0 && boundaryIndex > Splits.RouteEndIndex) return;
                    // 终段只认 PEAK 包, 避免和完赛用时抢占同一槽位
                    if (Splits.FinalBoundaryIndex >= 0 && boundaryIndex >= Splits.FinalBoundaryIndex) return;
                    ProgressPointInfo[] pts = _gw.GetProgressPoints();
                    if (pts == null || boundaryIndex >= pts.Length) return;
                    segKey = SplitCapturePatch.ResolveCaptureKey(pts[boundaryIndex].Title);
                }
                if (string.IsNullOrEmpty(segKey)) return;
                if (string.Equals(segKey, "NADIR", StringComparison.Ordinal)) return;

                Splits.ObserveCampfire(OpponentSteamId, segKey, boundaryIndex, elapsedMs);
                // 战报已经弹出过: 立刻刷新对手半边
                MatchSettlementService.RefreshOpponentSplitsInPostMatch(this);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 对手分段打卡写入失败: " + ex.Message);
            }
        }

        // 我方是否已进入"登顶待仲裁"状态
        public bool SelfPeaked { get { return SelfPeakMs > 0; } }

        // 我方阵亡
        public void AnnounceSelfDnf(bool isTimeout)
        {
            if (SelfDnfAnnounced) return;
            SelfDnfAnnounced = true;
            _gw.PushSystemChat(CsrLoc.T(isTimeout ? "chat.match.self_timeout" : "chat.match.self_dnf"));
            // 阵亡主动宣告
            if (!isTimeout)
            {
                SendDied();
            }
        }

        // 我方主动退出对局 (ESC -> 返回主菜单): 与阵亡区分, 不发 DIED 包
        public void AnnounceSelfLeave()
        {
            if (SelfDnfAnnounced) return;
            SelfDnfAnnounced = true;
            _gw.PushSystemChat(CsrLoc.T("chat.leave.self"));
        }

        // 阵亡宣告重发 (对手可能因连接抖动漏收, 与 PEAK 同样策略)
        public void SendDied()
        {
            if (SelfDiedBroadcasted) return;
            try
            {
                if (_gw.SendChat(PcsrProtocol.EncodeDied(SelfDeaths)))
                {
                    SelfDiedBroadcasted = true;
                }
            }
            catch
            {
            }
        }

        // 投降宣告重发 (与 PEAK/DIED 同样策略: 单次发送容易因 socket 抖动丢失)
        public void SendForfeit()
        {
            if (ForfeitBroadcasted) return;
            try
            {
                if (_gw.SendChat(PcsrProtocol.EncodeForfeit()))
                {
                    ForfeitBroadcasted = true;
                }
            }
            catch
            {
            }
        }

        // 记录收到的对手阵亡宣告 (重复包只认第一条)
        public void NoteOpponentDied(int deaths)
        {
            if (OppDiedReceived) return;
            OppDiedReceived = true;
            OppDeaths = deaths;
            PcsrLog.LogWarning("[PeakCSR] 收到对手阵亡宣告 (累计死亡 " + deaths + " 次)。");
            // 自己的连接抖动不该让这条确定性证据失效, 由结算侧决定如何用
        }

        // 对手落败播报: 按结束原因区分 阵亡 / 投降 / 主动退出
        public void AnnounceOpponentElimination(string endReason, RaceParticipant opp = null)
        {
            if (OppDnfAnnounced) return;
            if (opp != null && opp.State != "dnf") return;
            // 心跳停止的 dnf 是掉线, 交给掉线分支处理, 不能当成"对手阵亡"
            if (OppDcAnnounced) return;
            OppDnfAnnounced = true;
            string key = string.Equals(endReason, "loser_forfeit", StringComparison.OrdinalIgnoreCase)
                ? "chat.match.opp_forfeit"
                : (string.Equals(endReason, "loser_left", StringComparison.OrdinalIgnoreCase)
                    ? "chat.match.opp_left"
                    : "chat.match.opp_dnf");
            _gw.PushSystemChat(CsrLoc.T(key, OpponentName));
        }

        // opp 传 null 表示"调用方已确认对手是真实阵亡", 只做播报不做状态复核
        public void AnnounceOpponentDnf(RaceParticipant opp = null)
        {
            AnnounceOpponentElimination("loser_died", opp);
        }

        // 对手掉线/消失
        public void AnnounceOpponentDisconnect()
        {
            if (OppDcAnnounced) return;
            OppDcAnnounced = true;
            _gw.PushSystemChat(CsrLoc.T("chat.match.opp_dc", OpponentName));
            // 断线提示音: 这是"对手掉线导致作废"的唯一播报点, 自带幂等闸门
            PcsrSfx.Play(PcsrSfxId.Disconnect);
        }

        // 房间收尾倒计时 (服务端 AutoEndMs 机制, 不是 PCSR 自己关房)
        public void AnnounceRoomClosing()
        {
            if (RoomClosingAnnounced) return;
            RoomClosingAnnounced = true;
            int seconds = _gw.AutoEndSecondsApprox;
            _gw.PushSystemChat(CsrLoc.T("chat.match.room_closing", seconds));
        }

        // 采集双方分段耗时, 用于赛后战报
        // 本地走篝火事件 (CampfireSplitPatch), 对手走进度点索引投影
        internal void CaptureLiveSplits(RaceParticipant self, RaceParticipant opp, RaceInfo race)
        {
            try
            {
                // 路线区间登记: 段收集与导出都要按本局路线裁剪
                EnsureRouteSpanRegistered();

                // 地图一致性兜底
                TryDetectMapMismatchByPoints();

                // 对手: Flags >> 4 = maxProgressPointReached (钳到 0~15), 是 0-based 索引。
                // 用进度值解 "索引 0 + 进度 0" 的歧义; 跳帧的段用帧时间回填并标 Estimated。
                if (opp != null && !string.IsNullOrEmpty(opp.SteamId))
                {
                    int pointIndex = opp.Flags >> 4;
                    long elapsed = opp.LiveTimeMs.HasValue ? opp.LiveTimeMs.Value : 0L;
                    // 对手已完赛: 权威用时就是 TotalMs。
                    // 迷你跑跳段后 Flags>>4 开局就是 2, 用 LiveTimeMs 会把整段记成"开局 109ms"
                    if (opp.State == "finished" && opp.TotalMs.HasValue && opp.TotalMs.Value > 0)
                    {
                        elapsed = opp.TotalMs.Value;
                    }
                    // 小于 1 秒的用时只可能是"刚开赛/刚跳段"的伪值, 不写进分段
                    if (elapsed < MinPlausibleSplitMs)
                    {
                        elapsed = 0;
                    }
                    if (elapsed > 0)
                    {
                        IRankedPeakGateway gw = _gw;
                        ProgressPointInfo[] pts = gw.GetProgressPoints();
                        int spanStart = Splits.RouteStartIndex;
                        int spanEnd = Splits.RouteEndIndex;
                        Func<int, string> keyAt = delegate (int idx)
                        {
                            if (pts == null || idx < 0 || idx >= pts.Length) return "";
                            return SplitCapturePatch.ResolveCaptureKey(pts[idx].Title);
                        };
                        Func<int, bool> inRoute = delegate (int idx)
                        {
                            if (spanStart >= 0 && idx < spanStart) return false;
                            // 天底段不允许进度点索引投影写入 (Flags>>4 在天底为独立坐标系)
                            if (idx >= Splits.PreFinalBoundaryIndex && Splits.PreFinalBoundaryIndex >= 0
                                && string.Equals(Splits.FinalSegmentKey, "NADIR", StringComparison.Ordinal))
                            {
                                return false;
                            }
                            if (spanEnd >= 0 && idx > spanEnd) return false;
                            return true;
                        };
                        Splits.ObservePeerFrame(opp.SteamId, pointIndex, opp.Progress, elapsed, keyAt, inRoute);
                    }
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 采集赛段数据失败: " + ex.Message);
            }
        }

        // 用进度点表反查"本机是否加载了本局的图"
        private bool _mapPointProbeDone;
        private void TryDetectMapMismatchByPoints()
        {
            if (MapIdentityMismatch) return;
            if (_mapPointProbeDone) return;
            if (State != CsMatchState.Running && State != CsMatchState.Countdown) return;
            // 还没进过图时场景里的进度点可能仍属于上一张图, 不能作为判据
            if (!EnteredMatchSceneOnce) return;
            IRankedPeakGateway gw = _gw;
            if (gw == null) return;

            _mapPointProbeDone = true;
            try
            {
                ProgressPointInfo[] pts = gw.GetProgressPoints();
                if (pts == null || pts.Length < 2) return;

                int start;
                int end;
                if (gw.TryResolveRouteSpanFor(Route, out start, out end)) return;

                // 单群系路线 (Route >= 1) 解析不出来 = 这张图里没有本局的群系
                // 全山 (Route 0) 对任何图都成立, 不做判定, 交给场景名校验
                if (Route <= 0) return;

                FlagMapIdentityMismatch("进度点表不含路线 " + Route + " 的群系 (进度点数=" + pts.Length + ")");
            }
            catch
            {
            }
        }

        // 本局是否属于"地图不一致"状态: 结算侧必须在任何计分之前调用
        public bool IsMapIdentityBroken()
        {
            if (MapIdentityMismatch) return true;
            TryDetectMapMismatchByPoints();
            return MapIdentityMismatch;
        }

        // 赛段规划 (委托 SessionSegmentPlanner)
        public void EnsureRouteSpanRegistered() { _segmentPlanner.EnsureRouteSpanRegistered(); }
        public void RecordNadirEntrySplit(long elapsedMs) { _segmentPlanner.RecordNadirEntrySplit(elapsedMs); }
        public void InvalidateRouteSpan() { _segmentPlanner.InvalidateRouteSpan(); }
        public List<BiomeSegment> BuildRouteSegments() { return _segmentPlanner.BuildRouteSegments(); }

        // 段名: 一律取 progressPoints[i].title
        public string BuildSplitLabel(int index)
        {
            List<BiomeSegment> segs = BuildRouteSegments();
            if (index >= 0 && index < segs.Count) return segs[index].Key;
            return "SEG " + (index + 1);
        }

        // 导出双方赛段记录 (已按本局路线裁剪)
        public void RebuildSplits(List<SplitEntry> mySplits, List<SplitEntry> oppSplits)
        {
            mySplits.Clear();
            oppSplits.Clear();
            EnsureRouteSpanRegistered();

            string mySteamId = _gw.MySteamId;
            List<SplitEntry> mine = Splits.Export(mySteamId);
            List<SplitEntry> theirs = Splits.Export(OpponentSteamId);

            for (int i = 0; i < mine.Count; i++) mySplits.Add(mine[i]);
            for (int i = 0; i < theirs.Count; i++) oppSplits.Add(theirs[i]);
        }
    }
}

using System;
using System.Collections;
using UnityEngine;

namespace PeakCSR
{
    // 云端版本公告拉取与判定
    // 负责: 版本公告周期刷新、最低版本下限转发值、排队前置版本拦截文案
    public sealed class VersionCheckService
    {
        private readonly LadderSyncService _owner;
        public static event Action<VersionCheckInfo> OnVersionEvaluated;

        // 云端最新版本快照; 拉取失败时保持 null, 所有判定都按"未知"放行
        private VersionCheckInfo _versionInfo;
        private bool _versionCheckInFlight;
        private float _lastVersionCheckAt = -999f;
        // 公告拉取失败后的重试间隔
        private const float VersionCheckRetrySeconds = 120f;

        // 云端公告的最低版本下限; 未拿到公告或公告没给下限时返回空串
        // 握手时转交给对手, 让云端不可达的一侧也能被约束
        private string _cachedMinSupported = "";
        private VersionCheckInfo _cachedMinSupportedFrom;

        public VersionCheckService(LadderSyncService owner)
        {
            _owner = owner;
        }

        // 云端版本公告快照 (可能为 null, 表示尚未成功拉取)
        public VersionCheckInfo VersionInfo { get { return _versionInfo; } }

        public string MinSupported
        {
            get
            {
                VersionCheckInfo info = _versionInfo;
                if (info == null) return "";
                // 同一个公告对象 -> 直接复用上次算好的结果
                if (ReferenceEquals(info, _cachedMinSupportedFrom)) return _cachedMinSupported;
                _cachedMinSupportedFrom = info;
                _cachedMinSupported = PcsrVersionGate.Sanitize(info.MinSupported);
                return _cachedMinSupported;
            }
        }

        // 主动刷新版本公告, force=false 时刚查过就跳过
        public void Refresh(bool force = false)
        {
            if (_owner.Client == null || !_owner.Client.IsCloudConfigured()) return;
            if (_versionCheckInFlight) return;
            if (!force && Time.realtimeSinceStartup - _lastVersionCheckAt < VersionCheckRetrySeconds) return;
            _owner.StartCoroutine(FetchVersionCheckRoutine());
        }

        private IEnumerator FetchVersionCheckRoutine()
        {
            _versionCheckInFlight = true;
            _lastVersionCheckAt = Time.realtimeSinceStartup;
            try
            {
                yield return _owner.Client.FetchVersionCheck(delegate (VersionCheckInfo info)
                {
                    // 失败时保留上一次的成功结果, 不要把它清成未知
                    if (info == null) return;
                    try
                    {
                        EvaluateVersionInfo(info);
                        _versionInfo = info;
                        Action<VersionCheckInfo> h = OnVersionEvaluated;
                        if (h != null) h(info);
                    }
                    catch (Exception ex)
                    {
                        PcsrLog.LogWarning("[PeakCSR] 评估版本公告失败: " + ex.Message);
                    }
                });
            }
            finally
            {
                // 异常逃逸会让 _versionCheckInFlight 永久为 true, 公告再也不会刷新
                _versionCheckInFlight = false;
            }
        }

        // 用云端公告 + 本机版本算出联机状态
        private static void EvaluateVersionInfo(VersionCheckInfo info)
        {
            string mine = Plugin.PluginVersion;
            info.State = VersionCheckInfo.StateUnknown;

            // 协议版本不一致同样按"需更新"处理
            if (info.ProtocolVersion > 0
                && info.ProtocolVersion != PcsrProtocol.CurrentProtocolVersion)
            {
                info.State = VersionCheckInfo.StateBlocked;
                PcsrLog.LogWarning("[PeakCSR] 云端协议版本 " + info.ProtocolVersion
                    + " 与本机 " + PcsrProtocol.CurrentProtocolVersion + " 不一致，需更新模组。");
                return;
            }

            if (string.IsNullOrEmpty(info.MinSupported)) return;

            if (PcsrSemVer.IsLower(mine, info.MinSupported))
            {
                info.State = VersionCheckInfo.StateBlocked;
                PcsrLog.LogWarning("[PeakCSR] 本机版本 " + mine + " 低于云端要求 "
                    + info.MinSupported + "，已阻止联机。");
                return;
            }

            if (!string.IsNullOrEmpty(info.Latest) && PcsrSemVer.IsLower(mine, info.Latest))
            {
                info.State = VersionCheckInfo.StateOutdated;
                PcsrLog.LogInfo("[PeakCSR] 有新版本可用: 本机 " + mine + " -> 最新 " + info.Latest);
                return;
            }

            info.State = VersionCheckInfo.StateOk;
        }

        // 供 MatchCoordinator 排队前置判断: 返回非空字符串表示应当拦截并展示该提示
        public string BlockReasonForQueue()
        {
            VersionCheckInfo info = _versionInfo;
            if (info == null || !info.IsBlocked) return null;
            return CsrLoc.T("status.version_outdated_block", info.MinSupported);
        }

        // 版本公告的定时重拉
        public void TickVersionCheck()
        {
            if (_versionCheckInFlight) return;
            if (Time.realtimeSinceStartup - _lastVersionCheckAt < VersionCheckRetrySeconds) return;
            Refresh(false);
        }

        // 接入点切换: 清干净版本公告的本地状态
        public void ResetForEndpointSwitch()
        {
            _versionCheckInFlight = false;
            _lastVersionCheckAt = -999f;
        }
    }
}

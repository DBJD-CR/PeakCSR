using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Photon.Pun;
using UnityEngine;

namespace PeakCSR
{
    // 救援钩爪只读诊断: 默认启用, 不修改任何拉力/阻尼/状态数值
    internal static class RescueHookDiag
    {
        private static readonly FieldInfo FTargetPos = AccessTools.Field(typeof(RescueHook), "targetPos");
        private static readonly FieldInfo FStartingPos = AccessTools.Field(typeof(RescueHook), "startingPos");
        private static readonly FieldInfo FHitNothing = AccessTools.Field(typeof(RescueHook), "hitNothing");
        private static readonly FieldInfo FIsPulling = AccessTools.Field(typeof(RescueHook), "isPulling");
        private static readonly FieldInfo FSinceFire = AccessTools.Field(typeof(RescueHook), "sinceFire");
        private static readonly MethodInfo MGetHit = AccessTools.Method(typeof(RescueHook), "GetHit");
        private static readonly MethodInfo MGetBodypart = AccessTools.Method(typeof(Character), "GetBodypart");

        private sealed class Session
        {
            public int Id;
            public string Kind = "";
            public bool HitNothing;
            public Vector3 TargetPos;
            public Vector3 StartCenter;
            public float StartTime;
            public bool WindowSnapshotLogged;
            public float SlowDuration;
            public float GroundedTimeInWindow;
            public float ZeroRagdollControlTimeInWindow;
            public float StuckSeconds;
            public bool IsStuckNow;
            public bool SuspectedStuck;
            public bool SawAboveBranch;
            public bool ClimbRegrabLogged;
            public string Branch = "";

            public bool Active = true;
            public readonly List<string> Lines = new List<string>();
        }

        private static readonly Dictionary<RescueHook, Session> Sessions = new Dictionary<RescueHook, Session>();
        private static readonly Dictionary<RescueHook, string> PendingFireLogs = new Dictionary<RescueHook, string>();
        private static int _nextId;

        private static void FlushSession(Session s, string summary, bool warning)
        {
            s.Lines.Add(summary);
            string block = string.Join("\n", s.Lines.ToArray());
            s.Lines.Clear();
            if (warning) PcsrLog.LogWarning(block);
            else PcsrLog.LogInfo(block);
        }

        private static string Fmt(Vector3 v)
        {
            return "(" + v.x.ToString("F2") + "," + v.y.ToString("F2") + "," + v.z.ToString("F2") + ")";
        }

        private static string LayerStr(GameObject go)
        {
            if (go == null) return "null";
            return LayerMask.LayerToName(go.layer) + "(" + go.layer + ")";
        }

        private static string SafeCharName(Character c)
        {
            if (c == null) return "null";
            try
            {
                string nick = c.photonView != null && c.photonView.Owner != null ? c.photonView.Owner.NickName : null;
                return string.IsNullOrEmpty(nick) ? c.name : nick;
            }
            catch
            {
                return c.name;
            }
        }

        private static string DescribeHit(RaycastHit hit)
        {
            if (!hit.collider) return "none";
            Collider col = hit.collider;
            Rigidbody rb = hit.rigidbody;
            string extra = "";
            if (rb != null)
            {
                Item it = rb.GetComponent<Item>();
                if (it != null && it.holderCharacter != null)
                {
                    extra += " heldBy=" + SafeCharName(it.holderCharacter);
                }
                Character ch = rb.GetComponentInParent<Character>();
                if (ch != null)
                {
                    extra += " onChar=" + SafeCharName(ch);
                }
            }
            return col.GetType().Name + " obj=\"" + col.gameObject.name + "\" layer=" + LayerStr(col.gameObject)
                + " dist=" + hit.distance.ToString("F2") + extra;
        }

        private static string DescribeClimb(Character c)
        {
            if (c == null || c.data == null) return "none";
            CharacterData d = c.data;
            List<string> parts = new List<string>();
            if (d.isClimbing) parts.Add("isClimbing");
            if (d.isRopeClimbing) parts.Add("isRopeClimbing(rope=" + (d.heldRope != null) + ")");
            if (d.isVineClimbing) parts.Add("isVineClimbing(vine=" + (d.heldVine != null) + ")");
            if (d.currentClimbHandle != null) parts.Add("handle=" + d.currentClimbHandle.name);
            if (d.carrierCondor != null) parts.Add("condor");
            if (d.isGrounded) parts.Add("grounded");
            return parts.Count == 0 ? "none" : string.Join(",", parts.ToArray());
        }

        private static readonly object[] HipArgs = new object[] { BodypartType.Hip };
        private static readonly object[] _getHitArgs = new object[] { Vector3.zero };
        private static readonly Comparison<RaycastHit> HitDistanceCmp = delegate (RaycastHit a, RaycastHit b) { return a.distance.CompareTo(b.distance); };

        private static AccessTools.FieldRef<RescueHook, bool> _rIsPulling;
        private static AccessTools.FieldRef<RescueHook, bool> _rHitNothing;
        private static AccessTools.FieldRef<RescueHook, float> _rSinceFire;
        private static AccessTools.FieldRef<RescueHook, Vector3> _rTargetPos;
        private static AccessTools.FieldRef<RescueHook, Vector3> _rStartingPos;
        private static bool _refsBound;

        private static void EnsureFieldRefs()
        {
            if (_refsBound) return;
            _refsBound = true;
            try { _rIsPulling = AccessTools.FieldRefAccess<RescueHook, bool>(FIsPulling); } catch { }
            try { _rHitNothing = AccessTools.FieldRefAccess<RescueHook, bool>(FHitNothing); } catch { }
            try { _rSinceFire = AccessTools.FieldRefAccess<RescueHook, float>(FSinceFire); } catch { }
            try { _rTargetPos = AccessTools.FieldRefAccess<RescueHook, Vector3>(FTargetPos); } catch { }
            try { _rStartingPos = AccessTools.FieldRefAccess<RescueHook, Vector3>(FStartingPos); } catch { }
        }

        private static Bodypart GetHip(Character c)
        {
            if (c == null || MGetBodypart == null) return null;
            try
            {
                return MGetBodypart.Invoke(c, HipArgs) as Bodypart;
            }
            catch
            {
                return null;
            }
        }

        private static Vector3 GetHipPos(Bodypart hip, Character c)
        {
            return hip != null ? hip.transform.position : c.Center;
        }

        private static Vector3 GetHipVel(Bodypart hip)
        {
            return hip != null && hip.Rig != null ? hip.Rig.linearVelocity : Vector3.zero;
        }

        private static float EvalCurve(RescueHook hook, float dist)
        {
            try
            {
                AnimationCurve curve = hook.pulLStrengthCurve;
                return curve != null ? curve.Evaluate(dist) : 1f;
            }
            catch
            {
                return -1f;
            }
        }

        public static void OnFire(RescueHook hook)
        {
            if (hook == null) return;
            Item item = hook.item;
            Character holder = item != null ? item.holderCharacter : null;
            if (holder == null || !holder.IsLocal) return;

            float range = hook.range;
            Ray ray = hook.GetMiddleScreenRay();
            if (Vector3.Dot(ray.direction, Vector3.up) < 0f) range = hook.rangeDownward;

            RaycastHit best = default(RaycastHit);
            Vector3 endFire = Vector3.zero;
            if (MGetHit != null)
            {
                _getHitArgs[0] = Vector3.zero;
                best = (RaycastHit)MGetHit.Invoke(hook, _getHitArgs);
                endFire = (Vector3)_getHitArgs[0];
            }

            int hookMask = HelperFunctions.GetMask(HelperFunctions.LayerType.AllPhysicalExceptDefault);
            RaycastHit[] onHookMask = Physics.RaycastAll(ray, range, hookMask);
            Array.Sort(onHookMask, HitDistanceCmp);
            RaycastHit[] onAllPhys = Physics.RaycastAll(ray, range, HelperFunctions.AllPhysical);
            Array.Sort(onAllPhys, HitDistanceCmp);
            RaycastHit[] onTerrainOnly = Physics.RaycastAll(ray, range, HelperFunctions.terrainMapMask);
            Array.Sort(onTerrainOnly, HitDistanceCmp);

            string bestStr = (bool)best.transform
                ? DescribeHit(best) + " camToPoint=" + Vector3.Distance(ray.origin, best.point).ToString("F2")
                    + " belowMin=" + (Vector3.Distance(ray.origin, best.point) < hook.minRaycastDistance)
                : "EMPTY endFireDist=" + Vector3.Distance(ray.origin, endFire).ToString("F2");

            PendingFireLogs[hook] = "[PeakCSR] 钩爪发射 item=" + item.itemID
                + " range=" + range.ToString("F1") + " minRay=" + hook.minRaycastDistance.ToString("F1")
                + " camPos=" + Fmt(ray.origin) + " fwd=" + Fmt(ray.direction)
                + "\n  原版射线结果={" + bestStr + "}"
                + "\n  掩码内首个命中={" + (onHookMask.Length > 0 ? DescribeHit(onHookMask[0]) : "none") + "} 命中总数=" + onHookMask.Length
                + "\n  含Default层首个命中={" + (onAllPhys.Length > 0 ? DescribeHit(onAllPhys[0]) : "none") + "}"
                + "\n  纯地形层首个命中={" + (onTerrainOnly.Length > 0 ? DescribeHit(onTerrainOnly[0]) : "none") + "}"
                + "\n  玩家位置=" + Fmt(holder.Center) + " 射线判定角色=" + item.raycastingCharacter
                + " 攀爬状态=[" + DescribeClimb(holder) + "]";
        }

        public static void OnRescueWallRpc(RescueHook hook, bool hitNothing, Vector3 targetPos)
        {
            if (hook == null) return;
            Character holder = hook.item != null ? hook.item.holderCharacter : null;
            if (holder == null || !holder.IsLocal) return;

            Session s = new Session
            {
                Id = ++_nextId,
                Kind = "墙目标",
                HitNothing = hitNothing,
                TargetPos = targetPos,
                StartCenter = holder.Center,
                StartTime = Time.time
            };
            Sessions[hook] = s;
            string fireLog;
            if (PendingFireLogs.TryGetValue(hook, out fireLog))
            {
                s.Lines.Add(fireLog);
                PendingFireLogs.Remove(hook);
            }

            float dist = Vector3.Distance(s.StartCenter, targetPos);
            Vector3 toTarget = targetPos - s.StartCenter;
            Vector3 camFwd = hook.GetMiddleScreenRay().direction;
            if (camFwd.sqrMagnitude < 0.0001f) camFwd = Vector3.forward;
            float align = toTarget.sqrMagnitude > 0.0001f ? Vector3.Dot(camFwd, toTarget.normalized) : 0f;

            s.Lines.Add("[PeakCSR] 钩爪墙牵引开始 次数=" + s.Id + " hitNothing=" + hitNothing
                + " 起点=" + Fmt(s.StartCenter) + " 髋部=" + Fmt(GetHipPos(GetHip(holder), holder))
                + " 目标点=" + Fmt(targetPos) + " 目标距离=" + dist.ToString("F2")
                + " 与视线夹角余弦=" + align.ToString("F3")
                + " 起始曲线倍率=" + EvalCurve(hook, dist).ToString("F3")
                + " 最长牵引时间=" + hook.maxWallHookTime.ToString("F2")
                + " 倒地秒数参数=" + hook.selfFallSeconds.ToString("F2")
                + " 初始攀爬状态=[" + DescribeClimb(holder) + "]");
        }

        public static void OnRescueCharacterRpc(RescueHook hook, PhotonView characterView)
        {
            if (hook == null) return;
            Character holder = hook.item != null ? hook.item.holderCharacter : null;
            if (holder == null || !holder.IsLocal) return;

            Character target = characterView != null ? characterView.GetComponent<Character>() : null;
            string msg = "[PeakCSR] 钩爪命中角色 次数=" + (++_nextId)
                + " 目标=" + SafeCharName(target)
                + " 目标位置=" + (target != null ? Fmt(target.Center) : "null")
                + " 目标是自己吗=" + (target == holder)
                + " 注意此分支只拉队友不拉自己 初始攀爬状态=[" + DescribeClimb(holder) + "]";
            string fireLog;
            if (PendingFireLogs.TryGetValue(hook, out fireLog))
            {
                msg = fireLog + "\n" + msg;
                PendingFireLogs.Remove(hook);
            }
            PcsrLog.LogInfo(msg);
        }

        public static void OnLetGo(RescueHook hook)
        {
            if (hook == null) return;
            Session s;
            if (!Sessions.TryGetValue(hook, out s) || s == null) return;

            Character holder = hook.item != null ? hook.item.holderCharacter : null;
            Vector3 center = holder != null ? holder.Center : s.StartCenter;
            Vector3 disp = center - s.StartCenter;
            float horiz = new Vector2(disp.x, disp.z).magnitude;
            float elapsed = Time.time - s.StartTime;
            float expected = Vector3.Distance(s.StartCenter, s.TargetPos);

            string verdict = s.SuspectedStuck ? "判定卡原地" : (elapsed > 0.4f && horiz < 2f ? "位移偏小" : "正常移动");

            string summary = "[PeakCSR] 钩爪松手 次数=" + s.Id
                + " 类型=" + s.Kind + " hitNothing=" + s.HitNothing
                + " 持续=" + elapsed.ToString("F2") + "秒"
                + " 总位移=" + Fmt(disp) + " 水平位移=" + horiz.ToString("F2") + " 垂直位移=" + disp.y.ToString("F2")
                + " 目标距离=" + expected.ToString("F2")
                + " 分支=" + (s.Branch.Length > 0 ? s.Branch : (s.SawAboveBranch ? "过顶分支" : "无"))
                + " 着地总时长=" + s.GroundedTimeInWindow.ToString("F2")
                + " 失控总时长=" + s.ZeroRagdollControlTimeInWindow.ToString("F2")
                + " 窗口内粘地累计=" + s.StuckSeconds.ToString("F2")
                + " 结果=" + verdict
                + " 结束攀爬状态=[" + DescribeClimb(holder) + "]";

            if (verdict != "正常移动")
                FlushSession(s, summary, true);

            s.Active = false;
            Sessions.Remove(hook);
            PendingFireLogs.Remove(hook);
        }

        public static void OnFixedUpdatePostfix(RescueHook hook)
        {
            if (hook == null) return;
            Session s;
            if (!Sessions.TryGetValue(hook, out s) || s == null || !s.Active) return;

            Item item = hook.item;
            Character holder = item != null ? item.holderCharacter : null;
            if (holder == null || !holder.IsLocal) return;

            EnsureFieldRefs();
            bool isPulling = _rIsPulling != null ? _rIsPulling(hook) : (FIsPulling != null && (bool)FIsPulling.GetValue(hook));
            if (!isPulling)
            {
                FlushSession(s, "[PeakCSR] 钩爪牵引异常提前消失 次数=" + s.Id
                    + " 当前位置=" + Fmt(holder.Center) + " 未走正常松手流程", true);
                s.Active = false;
                Sessions.Remove(hook);
                return;
            }

            Vector3 center = holder.Center;
            Vector3 targetPos = _rTargetPos != null ? _rTargetPos(hook) : (FTargetPos != null ? (Vector3)FTargetPos.GetValue(hook) : Vector3.zero);
            float sinceFire = _rSinceFire != null ? _rSinceFire(hook) : (FSinceFire != null ? (float)FSinceFire.GetValue(hook) : -1f);
            bool hitNothing = _rHitNothing != null ? _rHitNothing(hook) : (FHitNothing != null && (bool)FHitNothing.GetValue(hook));
            Vector3 disp = center - s.StartCenter;

            CharacterData d = holder.data;
            bool inWindow = sinceFire > 0.25f;
            if (inWindow && d != null)
            {
                if (d.isGrounded) s.GroundedTimeInWindow += Time.fixedDeltaTime;
                if (d.currentRagdollControll < 0.05f) s.ZeroRagdollControlTimeInWindow += Time.fixedDeltaTime;
            }

            Vector3 toTarget = targetPos - center;
            float distNow = toTarget.magnitude;
            Bodypart hip = GetHip(holder);
            Vector3 hipVel = GetHipVel(hip);
            float towardSpeed = toTarget.sqrMagnitude > 0.0001f
                ? Vector3.Dot(hipVel, toTarget.normalized) : 0f;

            bool above = false;
            if (!hitNothing && inWindow)
            {
                Vector3 startPos = _rStartingPos != null ? _rStartingPos(hook) : GetVec3(FStartingPos, hook);
                above = startPos.y < targetPos.y && center.y > targetPos.y;
                s.Branch = above ? "过顶分支(不清sinceGrounded)" : "常规分支";
                if (above) s.SawAboveBranch = true;
            }

            // 事件1: 首次进入拉力窗口只打一条状态快照
            if (inWindow && !s.WindowSnapshotLogged)
            {
                s.WindowSnapshotLogged = true;
                s.Lines.Add("[PeakCSR] 钩爪进入拉力窗口 次数=" + s.Id
                    + " sinceFire=" + sinceFire.ToString("F2") + " hitNothing=" + hitNothing
                    + " 分支=" + s.Branch + " 位移=" + Fmt(disp) + " 剩余距离=" + distNow.ToString("F2")
                    + " 髋部速度=" + Fmt(hipVel) + " 朝目标速度=" + towardSpeed.ToString("F2")
                    + " 控制权重=" + (d != null ? d.currentRagdollControll.ToString("F2") : "n/a")
                    + " 摩擦=" + (d != null && d.currentRagdollControll < 0.9f ? "高摩擦" : "低摩擦")
                    + " fallSeconds=" + (d != null ? d.fallSeconds.ToString("F2") : "n/a")
                    + " 着地=" + (d != null && d.isGrounded)
                    + " 攀爬=[" + DescribeClimb(holder) + "]");
            }

            // 事件2: 牵引途中重新挂上墙/绳/藤蔓, 只报一次
            if (!s.ClimbRegrabLogged && d != null
                && (d.isClimbing || d.isRopeClimbing || d.isVineClimbing || d.currentClimbHandle != null))
            {
                s.ClimbRegrabLogged = true;
                s.Lines.Add("[PeakCSR] 钩爪牵引途中进入攀爬状态 次数=" + s.Id
                    + " sinceFire=" + sinceFire.ToString("F2") + " 状态=[" + DescribeClimb(holder) + "]");
            }

            // 事件3: 拉力窗口内持续低速 >= 0.3s 报一次粘住, 之后明显恢复移动再报一次, 各只触发一次
            if (inWindow && hipVel.magnitude < 1.5f)
            {
                s.SlowDuration += Time.fixedDeltaTime;
                if (s.IsStuckNow) s.StuckSeconds += Time.fixedDeltaTime;
                if (!s.IsStuckNow && s.SlowDuration >= 0.3f)
                {
                    s.IsStuckNow = true;
                    s.SuspectedStuck = true;
                    s.StuckSeconds = s.SlowDuration;
                    s.Lines.Add("[PeakCSR] 钩爪疑似卡原地 次数=" + s.Id
                        + " sinceFire=" + sinceFire.ToString("F2") + " hitNothing=" + hitNothing
                        + " 分支=" + s.Branch + " 髋部刚体速度=" + Fmt(hipVel) + " 朝目标速度=" + towardSpeed.ToString("F2")
                        + " 控制权重=" + (d != null ? d.currentRagdollControll.ToString("F2") : "n/a")
                        + " 摩擦=" + (d != null && d.currentRagdollControll < 0.9f ? "高摩擦" : "低摩擦")
                        + " fallSeconds=" + (d != null ? d.fallSeconds.ToString("F2") : "n/a")
                        + " sinceGrounded=" + (d != null ? d.sinceGrounded.ToString("F2") : "n/a")
                        + " 着地=" + (d != null && d.isGrounded)
                        + " 当前攀爬=[" + DescribeClimb(holder) + "]");
                }
            }
            else
            {
                if (s.IsStuckNow && hipVel.magnitude >= 3f)
                {
                    s.Lines.Add("[PeakCSR] 钩爪脱离粘滞恢复移动 次数=" + s.Id
                        + " sinceFire=" + sinceFire.ToString("F2") + " 髋部速度=" + Fmt(hipVel)
                        + " 朝目标速度=" + towardSpeed.ToString("F2"));
                }
                s.IsStuckNow = false;
                s.SlowDuration = 0f;
            }
        }

        public static void OnDestroyHook(RescueHook hook)
        {
            if (hook == null) return;
            Session s;
            if (Sessions.TryGetValue(hook, out s) && s != null && s.Active)
            {
                FlushSession(s, "[PeakCSR] 钩爪组件在牵引期间被销毁 次数=" + s.Id, true);
            }
            Sessions.Remove(hook);
            PendingFireLogs.Remove(hook);
        }

        private static bool GetBool(FieldInfo f, object o)
        {
            return f != null && o != null && (bool)f.GetValue(o);
        }

        private static float GetFloat(FieldInfo f, object o)
        {
            return f != null && o != null ? (float)f.GetValue(o) : -1f;
        }

        private static Vector3 GetVec3(FieldInfo f, object o)
        {
            return f != null && o != null ? (Vector3)f.GetValue(o) : Vector3.zero;
        }
    }

    [HarmonyPatch(typeof(RescueHook), "Fire")]
    public static class RescueHookDiagFirePatch
    {
        public static void Postfix(RescueHook __instance)
        {
            try { RescueHookDiag.OnFire(__instance); }
            catch (Exception ex)
            {
                if (DiagOnce.First("hookdiag.fire"))
                    PcsrLog.LogWarning("[PeakCSR] 钩爪诊断异常 " + DiagOnce.Describe(ex, "hookdiag.fire"));
            }
        }
    }

    [HarmonyPatch(typeof(RescueHook), "RPCA_RescueWall")]
    public static class RescueHookDiagWallPatch
    {
        public static void Prefix(RescueHook __instance, bool hitNothing, Vector3 targetPos)
        {
            try { RescueHookDiag.OnRescueWallRpc(__instance, hitNothing, targetPos); }
            catch (Exception ex)
            {
                if (DiagOnce.First("hookdiag.wall"))
                    PcsrLog.LogWarning("[PeakCSR] 钩爪诊断异常 " + DiagOnce.Describe(ex, "hookdiag.wall"));
            }
        }
    }

    [HarmonyPatch(typeof(RescueHook), "RPCA_RescueCharacter")]
    public static class RescueHookDiagCharPatch
    {
        public static void Prefix(RescueHook __instance, PhotonView characterView)
        {
            try { RescueHookDiag.OnRescueCharacterRpc(__instance, characterView); }
            catch (Exception ex)
            {
                if (DiagOnce.First("hookdiag.char"))
                    PcsrLog.LogWarning("[PeakCSR] 钩爪诊断异常 " + DiagOnce.Describe(ex, "hookdiag.char"));
            }
        }
    }

    [HarmonyPatch(typeof(RescueHook), "RPCA_LetGo")]
    public static class RescueHookDiagLetGoPatch
    {
        public static void Prefix(RescueHook __instance)
        {
            try { RescueHookDiag.OnLetGo(__instance); }
            catch (Exception ex)
            {
                if (DiagOnce.First("hookdiag.letgo"))
                    PcsrLog.LogWarning("[PeakCSR] 钩爪诊断异常 " + DiagOnce.Describe(ex, "hookdiag.letgo"));
            }
        }
    }

    [HarmonyPatch(typeof(RescueHook), "FixedUpdate")]
    public static class RescueHookDiagFixedUpdatePatch
    {
        public static void Postfix(RescueHook __instance)
        {
            try { RescueHookDiag.OnFixedUpdatePostfix(__instance); }
            catch (Exception ex)
            {
                if (DiagOnce.First("hookdiag.fixed"))
                    PcsrLog.LogWarning("[PeakCSR] 钩爪诊断异常 " + DiagOnce.Describe(ex, "hookdiag.fixed"));
            }
        }
    }

    [HarmonyPatch(typeof(RescueHook), "OnDestroy")]
    public static class RescueHookDiagDestroyPatch
    {
        public static void Prefix(RescueHook __instance)
        {
            try { RescueHookDiag.OnDestroyHook(__instance); }
            catch { }
        }
    }
}

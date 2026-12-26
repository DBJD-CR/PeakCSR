// 实时对局 SSE 订阅客户端 (0 延迟接收 Go 服务推送 + 切后台断连 + 防挂机休眠)

const PRODUCTION_HOST = "pcsr.dbjd.cafenya.top";
const USE_LOCAL_API = location.hostname === PRODUCTION_HOST || new URLSearchParams(location.search).get("localApi") === "1";
const LIVE_API_BASE = USE_LOCAL_API ? "/api/live" : `https://${PRODUCTION_HOST}/api/live`;
const LIVE_STREAM_URL = `${LIVE_API_BASE}/stream`;

const HIDDEN_DISCONNECT_MS = 30_000;
const IDLE_SLEEP_MS = 20 * 60 * 1000;
const RECONNECT_STEPS_MS = [4000, 8000, 15000, 30000];
const CURVE_SAMPLE_GAP_MS = 1500;
const SNAPSHOT_FALLBACK_MS = 30_000;
const SNAPSHOT_FALLBACK_URL = `${LIVE_API_BASE}/snapshot`;
// 1.5s 间隔下 1200 点可完整覆盖 30 分钟不被抽稀 (服务端输出上限同为 1200)
const CURVE_MAX_LOCAL_PTS = 1200;

function mergePointLists(existing, incoming) {
  const combined = [];
  for (const list of [existing, incoming]) {
    if (!Array.isArray(list)) continue;
    for (const item of list) {
      if (!Array.isArray(item) || item.length < 2) continue;
      const t = Math.round(Number(item[0]));
      const p = Math.max(0, Math.min(1000, Math.round(Number(item[1]))));
      if (!Number.isFinite(t) || !Number.isFinite(p) || t <= 0) continue;
      combined.push([t, p]);
    }
  }
  combined.sort((a, b) => a[0] - b[0]);
  const deduped = [];
  for (const pt of combined) {
    if (deduped.length && deduped[deduped.length - 1][0] === pt[0]) {
      deduped[deduped.length - 1][1] = pt[1];
    } else {
      deduped.push(pt);
    }
  }
  if (deduped.length > CURVE_MAX_LOCAL_PTS) {
    const out = [];
    for (let i = 0; i < CURVE_MAX_LOCAL_PTS; i += 1) {
      out.push(deduped[Math.round((i * (deduped.length - 1)) / (CURVE_MAX_LOCAL_PTS - 1))]);
    }
    return out;
  }
  return deduped;
}

function mergeEventLists(existing, incoming) {
  const combined = [];
  for (const list of [existing, incoming]) {
    if (!Array.isArray(list)) continue;
    for (const ev of list) {
      if (!ev || typeof ev !== "object") continue;
      const k = String(ev.k || ev.type || "").trim().toLowerCase();
      const t = Math.round(Number(ev.t));
      const p = Math.max(0, Math.min(1000, Math.round(Number(ev.p) || 0)));
      if (!k || !Number.isFinite(t) || t <= 0) continue;
      combined.push({ k, t, p });
    }
  }
  combined.sort((a, b) => a.t - b.t || a.k.localeCompare(b.k));
  const out = [];
  for (const ev of combined) {
    const dup = out.some((x) => x.k === ev.k && Math.abs(x.t - ev.t) < 4000);
    if (!dup) out.push(ev);
  }
  return out.slice(0, 32);
}

export function createLiveMatchStream({ onStateChange } = {}) {
  const matches = new Map();
  // matchId -> Map<steamId, [[tMs, permille], ...]>
  const curves = new Map();
  // matchId -> Map<steamId, [{k, t, p}, ...]>
  const curveEvents = new Map();
  // matchId -> Map<steamId, { downs, deaths, aff: {...} }>
  const affStats = new Map();
  // `${matchId}|${steamId}` -> { deaths, down, pet, lastDownT, lastPetT, lastAff: {...} }
  const playerTrack = new Map();
  const curveFetched = new Set();
  const curveInFlight = new Set();
  let source = null;
  let pollTimer = null;
  let status = "connecting"; // connecting | live | paused | offline | protected
  let pauseReason = "";
  let serverClockOffsetMs = 0;
  let lastEventAt = 0;
  let reconnectTimer = null;
  let hiddenTimer = null;
  let idleTimer = null;
  let failureCount = 0;
  let destroyed = false;

  const emit = () => {
    if (destroyed || typeof onStateChange !== "function") return;
    onStateChange({
      status,
      pauseReason,
      matches: getSortedMatches(),
      curves,
      curveEvents,
      affStats,
      serverClockOffsetMs,
      lastEventAt
    });
  };

  // 将 SSE 推来的实时快照追加进本地曲线缓存, 实现 0 延迟曲线生长
  const recordLiveSnapshot = (match, serverNowMs) => {
    if (!match || !match.id) return;
    const startedAt = Number(match.startedAt) || 0;
    if (startedAt <= 0) return;
    if (match.state !== "running" && match.state !== "finishing" && match.state !== "finished") return;

    const nowTs = Number.isFinite(Number(serverNowMs)) && Number(serverNowMs) > 0
      ? Number(serverNowMs)
      : Date.now() + serverClockOffsetMs;
    const endedAt = Number(match.endedAt) || 0;
    const elapsed = match.state === "finished" && endedAt > startedAt
      ? endedAt - startedAt
      : Math.max(0, nowTs - startedAt);
    if (elapsed <= 0) return;

    let byPlayer = curves.get(match.id);
    if (!byPlayer) {
      byPlayer = new Map();
      curves.set(match.id, byPlayer);
    }
    let evByPlayer = curveEvents.get(match.id);
    if (!evByPlayer) {
      evByPlayer = new Map();
      curveEvents.set(match.id, evByPlayer);
    }
    let affByPlayer = affStats.get(match.id);
    if (!affByPlayer) {
      affByPlayer = new Map();
      affStats.set(match.id, affByPlayer);
    }

    for (const pl of Array.isArray(match.players) ? match.players : []) {
      const sid = String(pl?.steamId || "");
      if (!sid) continue;
      let pts = byPlayer.get(sid);
      if (!pts) {
        pts = [];
        byPlayer.set(sid, pts);
      }

      const peakMs = Number(pl?.peakMs) || 0;
      const p = Math.max(0, Math.min(1000, Math.round((Number(pl?.progress) || 0) * 1000)));
      const tRound = Math.round(elapsed);

      // 实时检测 死亡 / 石化 / 倒地 边缘事件并记入曲线事件表 + 累计异常统计
      const trackKey = `${match.id}|${sid}`;
      const prev = playerTrack.get(trackKey) || { deaths: 0, down: false, pet: 0, lastDownT: -99999, lastPetT: -99999, lastAff: {} };
      const curDeaths = Number(pl?.deaths) || 0;
      const curDown = Boolean(pl?.down);
      const curStAff = pl?.stamina?.st && typeof pl.stamina.st === "object" ? pl.stamina.st : {};
      const curPet = Number(curStAff.pet) || 0;
      const pushEv = (kind) => {
        const list = evByPlayer.get(sid) || [];
        evByPlayer.set(sid, mergeEventLists(list, [{ k: kind, t: tRound, p }]));
      };
      if (curDeaths > prev.deaths) {
        pushEv("death");
      }
      if (curDown && !prev.down && tRound - prev.lastDownT >= 10000) {
        pushEv("down");
        prev.lastDownT = tRound;
      }
      // 额外体力条被石化占满 (100%) 的上升沿才算一次石化
      if (curPet >= 100 && prev.pet < 100 && tRound - prev.lastPetT >= 15000) {
        pushEv("petrify");
        prev.lastPetT = tRound;
      }

      // 累计异常状态与昏迷/死亡统计: 优先采信服务端下发的 pl.affStats, 否则本地按正增量兜底累加
      let acc = affByPlayer.get(sid);
      if (!acc) {
        acc = { downs: 0, deaths: 0, aff: {} };
        affByPlayer.set(sid, acc);
      }
      if (curDeaths > acc.deaths) acc.deaths = curDeaths;
      if (curDown && !prev.down) acc.downs += 1;
      if (pl?.affStats && typeof pl.affStats === "object") {
        acc.downs = Math.max(acc.downs, Number(pl.affStats.downs) || 0);
        acc.deaths = Math.max(acc.deaths, Number(pl.affStats.deaths) || 0);
        if (pl.affStats.aff && typeof pl.affStats.aff === "object") {
          for (const [k, v] of Object.entries(pl.affStats.aff)) {
            if (String(k || "").toLowerCase() === "wt") continue;
            const num = Math.round(Number(v) || 0);
            if (num > (acc.aff[k] || 0)) acc.aff[k] = num;
          }
        }
      } else {
        for (const [k, v] of Object.entries(curStAff)) {
          if (String(k || "").toLowerCase() === "wt") continue;
          const curVal = Math.round(Number(v) || 0);
          const prevVal = Number(prev.lastAff[k]) || 0;
          if (curVal > prevVal) {
            acc.aff[k] = (acc.aff[k] || 0) + (curVal - prevVal);
          }
        }
      }
      prev.lastAff = { ...curStAff };
      prev.deaths = Math.max(prev.deaths, curDeaths);
      prev.down = curDown;
      prev.pet = curPet;
      playerTrack.set(trackKey, prev);

      if (peakMs > 0) {
        while (pts.length && pts[pts.length - 1][0] >= peakMs) pts.pop();
        pts.push([peakMs, 1000]);
        continue;
      }

      if (pts.length) {
        const last = pts[pts.length - 1];
        if (elapsed <= last[0]) continue;
        if (elapsed - last[0] < CURVE_SAMPLE_GAP_MS) continue;
      }
      pts.push([tRound, p]);
      if (pts.length > CURVE_MAX_LOCAL_PTS) {
        byPlayer.set(sid, mergePointLists(pts, null));
      }
    }
  };

  // 按需拉取服务端累积的完整历史曲线 (用户展开卡片或首次自动展开时调用)
  const ensureCurve = async (matchId, { force = false } = {}) => {
    if (destroyed || !matchId) return;
    if (!force && (curveFetched.has(matchId) || curveInFlight.has(matchId))) return;
    curveInFlight.add(matchId);
    try {
      const resp = await fetch(`${LIVE_API_BASE}/curve?id=${encodeURIComponent(matchId)}`, {
        headers: { Accept: "application/json" }
      });
      if (!resp.ok || destroyed) return;
      const data = await resp.json();
      if (!data?.ok || !Array.isArray(data.players) || destroyed) return;
      let byPlayer = curves.get(matchId);
      if (!byPlayer) {
        byPlayer = new Map();
        curves.set(matchId, byPlayer);
      }
      let evByPlayer = curveEvents.get(matchId);
      if (!evByPlayer) {
        evByPlayer = new Map();
        curveEvents.set(matchId, evByPlayer);
      }
      for (const pl of data.players) {
        const sid = String(pl?.steamId || "");
        if (!sid) continue;
        if (Array.isArray(pl.points)) {
          byPlayer.set(sid, mergePointLists(byPlayer.get(sid), pl.points));
        }
        if (Array.isArray(pl.events) && pl.events.length) {
          evByPlayer.set(sid, mergeEventLists(evByPlayer.get(sid), pl.events));
        }
      }
      curveFetched.add(matchId);
      emit();
    } catch {
      // 静默降级: 旧版服务或瞬断时照常使用本地 SSE 累积曲线
    } finally {
      curveInFlight.delete(matchId);
    }
  };

  const getSortedMatches = () => {
    const list = Array.from(matches.values());
    list.sort((a, b) => {
      const fa = a.state === "finished";
      const fb = b.state === "finished";
      if (fa !== fb) return fa ? 1 : -1;
      const maxElo = (m) => Math.max(0, ...(Array.isArray(m.players) ? m.players.map((p) => Number(p?.elo) || 0) : [0]));
      const ea = maxElo(a);
      const eb = maxElo(b);
      if (ea !== eb) return eb - ea;
      return (Number(b.startedAt) || 0) - (Number(a.startedAt) || 0);
    });
    return list;
  };

  const updateOffset = (serverNow) => {
    const ts = Number(serverNow);
    if (Number.isFinite(ts) && ts > 0) {
      serverClockOffsetMs = ts - Date.now();
      lastEventAt = Date.now();
    }
  };

  const closeSource = () => {
    if (source) {
      try { source.close(); } catch {}
      source = null;
    }
    if (reconnectTimer) {
      clearTimeout(reconnectTimer);
      reconnectTimer = null;
    }
    if (pollTimer) {
      clearTimeout(pollTimer);
      pollTimer = null;
    }
  };

  // 月度流量进入保护档时 VPS 暂停 SSE 推送, 回退到 30s 低频快照轮询保证看板仍有数据
  const startSnapshotFallback = () => {
    if (destroyed || pollTimer) return;
    status = "protected";
    pauseReason = "本月 VPS 流量进入保护模式，实时流已切换为 30 秒快照刷新（对局不受影响）";
    emit();
    const tick = async () => {
      pollTimer = null;
      if (destroyed || document.hidden || status !== "protected") return;
      try {
        const resp = await fetch(SNAPSHOT_FALLBACK_URL, { headers: { Accept: "application/json" }, cache: "no-store" });
        if (resp.ok) {
          const payload = await resp.json();
          if (!destroyed && payload && Array.isArray(payload.matches)) {
            updateOffset(payload.serverNow);
            const nextIds = new Set();
            for (const item of payload.matches) {
              if (item && item.id) {
                matches.set(item.id, item);
                nextIds.add(item.id);
                recordLiveSnapshot(item, payload.serverNow);
              }
            }
            for (const id of Array.from(matches.keys())) {
              if (!nextIds.has(id)) matches.delete(id);
            }
            emit();
          }
        }
      } catch {}
      if (!destroyed && !document.hidden && status === "protected") {
        pollTimer = setTimeout(tick, SNAPSHOT_FALLBACK_MS);
      }
    };
    pollTimer = setTimeout(tick, 1000);
  };

  const scheduleReconnect = () => {
    if (destroyed || status === "paused") return;
    if (reconnectTimer) return;
    const wait = RECONNECT_STEPS_MS[Math.min(failureCount, RECONNECT_STEPS_MS.length - 1)];
    failureCount += 1;
    reconnectTimer = setTimeout(() => {
      reconnectTimer = null;
      if (!destroyed && status !== "paused" && !document.hidden) {
        connect();
      }
    }, wait);
  };

  const connect = () => {
    if (destroyed || status === "protected") return;
    if (typeof EventSource === "undefined") {
      status = "unsupported";
      pauseReason = "当前浏览器不支持实时流 (SSE)";
      emit();
      return;
    }
    closeSource();
    status = "connecting";
    pauseReason = "";
    emit();

    try {
      const es = new EventSource(LIVE_STREAM_URL);
      source = es;

      // EventSource 收到非 2xx 会走 onerror; 先在连接前用 fetch 探测 SSE 是否被流量保护拦截, 避免盲目重连
      es.addEventListener("open", () => {
        if (source !== es || destroyed) return;
      });

      es.addEventListener("snapshot", (event) => {
        if (source !== es || destroyed) return;
        try {
          const payload = JSON.parse(event.data);
          updateOffset(payload.serverNow);
          const nextIds = new Set();
          matches.clear();
          for (const item of Array.isArray(payload.matches) ? payload.matches : []) {
            if (item && item.id) {
              matches.set(item.id, item);
              nextIds.add(item.id);
              recordLiveSnapshot(item, payload.serverNow);
            }
          }
          for (const id of Array.from(curves.keys())) {
            if (!nextIds.has(id)) {
              curves.delete(id);
              curveEvents.delete(id);
              affStats.delete(id);
              curveFetched.delete(id);
            }
          }
          failureCount = 0;
          status = "live";
          pauseReason = "";
          emit();
        } catch {}
      });

      es.addEventListener("upsert", (event) => {
        if (source !== es || destroyed) return;
        try {
          const payload = JSON.parse(event.data);
          updateOffset(payload.serverNow);
          for (const item of Array.isArray(payload.matches) ? payload.matches : []) {
            if (item && item.id) {
              matches.set(item.id, item);
              recordLiveSnapshot(item, payload.serverNow);
            }
          }
          failureCount = 0;
          status = "live";
          emit();
        } catch {}
      });

      es.addEventListener("remove", (event) => {
        if (source !== es || destroyed) return;
        try {
          const payload = JSON.parse(event.data);
          for (const id of Array.isArray(payload.ids) ? payload.ids : []) {
            matches.delete(id);
            curves.delete(id);
            curveEvents.delete(id);
            affStats.delete(id);
            curveFetched.delete(id);
          }
          updateOffset(payload.serverNow);
          emit();
        } catch {}
      });

      es.onerror = () => {
        if (source !== es || destroyed) return;
        // 主动关掉浏览器默认快速重试，改用可控指数退避，防止 VPS 短暂重载时重连风暴
        closeSource();
        status = "offline";
        pauseReason = "正在尝试重连实时流…";
        emit();
        // 顺手探测一次轻量状态接口判断是否为流量保护, 若是则切换到低频快照兜底而非无限重连 SSE
        fetch(`${LIVE_API_BASE}/health`, { cache: "no-store" })
          .then((r) => (r.ok ? r.json() : null))
          .then((data) => {
            const level = Number(data?.traffic?.level);
            if (!destroyed && status === "offline" && level >= 3) {
              startSnapshotFallback();
              return;
            }
            if (!destroyed && status === "offline") scheduleReconnect();
          })
          .catch(() => {
            if (!destroyed && status === "offline") scheduleReconnect();
          });
      };
    } catch {
      status = "offline";
      pauseReason = "实时流连接失败";
      emit();
      scheduleReconnect();
    }
  };

  const pause = (reason) => {
    if (destroyed) return;
    closeSource();
    status = "paused";
    pauseReason = reason || "已暂停实时连接";
    emit();
  };

  const resume = () => {
    if (destroyed) return;
    failureCount = 0;
    resetIdleTimer();
    connect();
  };

  const resetIdleTimer = () => {
    if (idleTimer) clearTimeout(idleTimer);
    if (destroyed) return;
    idleTimer = setTimeout(() => {
      if (!destroyed && status !== "paused") {
        pause("页面已静置 20 分钟，自动暂停实时流以节省流量");
      }
    }, IDLE_SLEEP_MS);
  };

  const onVisibilityChange = () => {
    if (destroyed) return;
    if (document.hidden) {
      if (!hiddenTimer) {
        hiddenTimer = setTimeout(() => {
          hiddenTimer = null;
          if (!destroyed && document.hidden && status !== "paused") {
            pause("标签页已切到后台，回到页面后自动恢复");
          }
        }, HIDDEN_DISCONNECT_MS);
      }
    } else {
      if (hiddenTimer) {
        clearTimeout(hiddenTimer);
        hiddenTimer = null;
      }
      if (status === "protected") {
        startSnapshotFallback();
      } else if (status === "paused" || status === "offline") {
        resume();
      } else {
        resetIdleTimer();
      }
    }
  };

  const onUserActivity = () => {
    if (destroyed || status === "paused") return;
    resetIdleTimer();
  };

  document.addEventListener("visibilitychange", onVisibilityChange);
  window.addEventListener("pointerdown", onUserActivity, { passive: true });
  window.addEventListener("keydown", onUserActivity, { passive: true });
  window.addEventListener("scroll", onUserActivity, { passive: true });

  // 延迟到微任务启动，确保调用方已完成 liveStream 赋值后再触发首次状态回调，
  // 同时若启动时页面已处于后台，直接走后台暂停策略待切回前台再连接
  queueMicrotask(() => {
    if (destroyed) return;
    if (typeof EventSource === "undefined") {
      connect();
      return;
    }
    if (document.hidden) {
      pause("标签页已切到后台，回到页面后自动恢复");
      return;
    }
    resetIdleTimer();
    connect();
  });

  return {
    resume,
    ensureCurve,
    getServerNow: () => Date.now() + serverClockOffsetMs,
    destroy() {
      destroyed = true;
      closeSource();
      if (hiddenTimer) clearTimeout(hiddenTimer);
      if (idleTimer) clearTimeout(idleTimer);
      document.removeEventListener("visibilitychange", onVisibilityChange);
      window.removeEventListener("pointerdown", onUserActivity);
      window.removeEventListener("keydown", onUserActivity);
      window.removeEventListener("scroll", onUserActivity);
    }
  };
}

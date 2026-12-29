import { api } from "../../core/api.js";
import { esc, icon } from "../../core/dom.js";

export const MIRROR_ORIGIN = "https://pcsr.dbjd.cafenya.top";

export const KIND_META = {
  feature: { label: "新功能", cls: "k-new" },
  change: { label: "调整", cls: "k-changed" },
  improve: { label: "优化", cls: "k-improve" },
  fix: { label: "修复", cls: "k-fixed" },
  ui: { label: "界面", cls: "k-ui" },
  compat: { label: "适配", cls: "k-compat" },
  security: { label: "安全", cls: "k-security" },
  other: { label: "杂项", cls: "k-other" }
};

export function formatBytes(bytes) {
  const n = Number(bytes);
  if (!Number.isFinite(n) || n <= 0) return "未知大小";
  if (n >= 1024 * 1024) return `${(n / (1024 * 1024)).toFixed(2)} MB`;
  if (n >= 1024) return `${(n / 1024).toFixed(1)} KB`;
  return `${n} B`;
}

export function versionSlug(version) {
  return `v${String(version).replace(/[^a-zA-Z0-9]+/g, "-")}`;
}

function mirrorBase() {
  return location.hostname === "pcsr.dbjd.cafenya.top" ? "" : MIRROR_ORIGIN;
}

export function mirrorUrl(version) {
  return `${mirrorBase()}/dl/DBJD-CR-PeakCSR-${encodeURIComponent(version)}.zip`;
}

export function githubAssetUrl(release, version) {
  if (release?.githubAsset) return release.githubAsset;
  return `https://github.com/DBJD-CR/PeakCSR/releases/download/v${encodeURIComponent(version)}/DBJD-CR-PeakCSR-${encodeURIComponent(version)}.zip`;
}

export async function loadReleaseData(signal) {
  const [catalog, liveVersion] = await Promise.all([
    fetch("./assets/releases.json", { cache: "no-cache", signal })
      .then((res) => {
        if (!res.ok) throw new Error(`更新目录读取失败 (${res.status})`);
        return res.json();
      })
      .catch(() => null),
    api("/version", { ttlMs: 60000, signal }).catch(() => null)
  ]);

  const releases = Array.isArray(catalog?.releases) ? catalog.releases.map((r) => ({ ...r })) : [];
  const liveLatest = String(liveVersion?.latest || "").trim();
  const knownLatest = releases[0]?.version || "";
  const effectiveLatest = liveLatest || knownLatest || "";

  if (effectiveLatest && effectiveLatest !== knownLatest) {
    releases.unshift({
      version: effectiveLatest,
      date: "",
      size: 0,
      sha256: "",
      mirror: true,
      summary: "云端最新联机版本",
      entries: []
    });
  }

  for (const r of releases) {
    r.isLatest = r.version === effectiveLatest;
    // 云端版本领先本地目录时: 借用本地最新包体的体积/日期兜底展示; SHA256 不借用旧包哈希防止误校验
    if (!r.size && releases.length > 1) {
      const donor = releases.find((d) => d.size > 0);
      if (donor) {
        r.size = r.size || donor.size;
        r.date = r.date || donor.date;
        if (!r.summary || r.summary === "云端最新联机版本") r.summary = donor.summary;
      }
    }
  }

  return {
    updatedAt: catalog?.updatedAt || "",
    repoUrl: catalog?.repoUrl || "https://github.com/DBJD-CR/PeakCSR",
    releasesPageUrl: catalog?.releasesPageUrl || "https://github.com/DBJD-CR/PeakCSR/releases",
    dependencies: Array.isArray(catalog?.dependencies) ? catalog.dependencies : [],
    pending: catalog?.pending || null,
    latest: effectiveLatest,
    minSupported: String(liveVersion?.minSupported || effectiveLatest),
    releases
  };
}

export async function loadMirrorStatus(signal) {
  try {
    const res = await fetch(`${mirrorBase()}/dl/status`, { signal, cache: "no-store" });
    if (!res.ok) return null;
    const data = await res.json();
    return data?.ok ? data : null;
  } catch {
    return null;
  }
}

export async function loadTrafficStatus(signal) {
  try {
    const res = await fetch(`${mirrorBase()}/api/traffic/status`, { signal, cache: "no-store" });
    if (!res.ok) return null;
    const data = await res.json();
    return data?.ok && data.traffic ? data.traffic : null;
  } catch {
    return null;
  }
}

// 流量统一按十进制 GB (1 GB = 10^9 字节, 与 VPS 商家套餐标称口径一致) 显示
function formatGb(bytes, digits = 2) {
  const n = Number(bytes);
  if (!Number.isFinite(n) || n <= 0) return "0.00";
  return (n / 1e9).toFixed(digits);
}

function formatShortDate(ms) {
  if (!ms) return "";
  const d = new Date(Number(ms));
  if (!Number.isFinite(d.getTime())) return "";
  const parts = new Intl.DateTimeFormat("zh-CN", {
    timeZone: "Asia/Shanghai", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", hour12: false
  }).formatToParts(d);
  const get = (t) => parts.find((p) => p.type === t)?.value || "";
  return `${get("month")}/${get("day")} ${get("hour")}:${get("minute")}`;
}

const TRAFFIC_MODE_META = {
  normal: { label: "全速运行", cls: "is-normal" },
  eco: { label: "节能模式", cls: "is-eco" },
  lowpower: { label: "限速保护", cls: "is-lowpower" },
  protected: { label: "深度保护", cls: "is-protected" }
};

const TRAFFIC_MODE_HINT = {
  normal: "流量充足，所有功能满速运行。用超 75% 后会优先给直播、安装包和回放下载限速，不影响打排位。",
  eco: "已进入节能模式：网页直播、安装包与回放下载已自动降速，排位对局保持满速。",
  lowpower: "已进入限速保护：直播、安装包与回放下载进一步压缩，全力保障房间连接与分数结算。",
  protected: "已进入深度保护：网页直播暂改为每 30 秒刷新一次画面，安装包与回放下载受限，排位与结算完全不受影响。"
};

// 右侧上下两张卡: 上栏整机 VPS 流量开销, 下栏安装包与回放包下载共享的月度镜像额度
function trafficDashboardHtml(mirrorStatus, trafficStatus) {
  const vps = trafficStatus || mirrorStatus?.vpsTraffic || null;
  const mode = vps ? (TRAFFIC_MODE_META[vps.mode] || TRAFFIC_MODE_META.normal) : null;
  const level = vps ? Number(vps.level) || 0 : 0;

  void level;
let vpsBody = "";
  if (vps) {
    const pct = Math.min(100, Math.max(0, (Number(vps.ratio) || 0) * 100));
    const usedGb = formatGb(vps.usedBytes, 2);
    const budgetGb = formatGb(vps.budgetBytes, 0);
    const remGb = formatGb(Math.max(0, Number(vps.budgetBytes) - Number(vps.usedBytes)), 2);

    let periodHtml = "";
    if (vps.periodStart && vps.periodEnd) {
      const span = Number(vps.periodEnd) - Number(vps.periodStart);
      const elapsed = Date.now() - Number(vps.periodStart);
      const pctTime = span > 0 ? Math.min(100, Math.max(0, (elapsed / span) * 100)) : 0;
      const periodLabel = `${formatShortDate(vps.periodStart)} 至 ${formatShortDate(vps.periodEnd)}`;
      periodHtml = `<div class="tp-period-row"><span>周期 <span class="mono">${esc(periodLabel)}</span></span><span class="mono">已走 ${pctTime.toFixed(0)}%</span></div>`;
    }

    const hintText = TRAFFIC_MODE_HINT[vps.mode] || TRAFFIC_MODE_HINT.normal;
    vpsBody = `
      <div class="tp-main-row">
        <div class="tp-big"><strong class="mono">${usedGb}</strong><span class="tp-unit mono">/ ${budgetGb} GB</span></div>
        <span class="tp-badge ${mode.cls}"><i></i>${esc(mode.label)}</span>
      </div>
      <div class="tp-meter-block">
        <div class="tp-meter-track">
          <div class="tp-meter-fill ${mode.cls}" style="width:${pct.toFixed(2)}%"></div>
          <span class="tp-tick tp-tick-75" data-tip="超过 75%：直播与下载开始降速"></span>
          <span class="tp-tick tp-tick-85" data-tip="超过 85%：直播与下载进一步限速"></span>
          <span class="tp-tick tp-tick-95" data-tip="超过 95%：暂停实时直播画面，全力保排位"></span>
        </div>
        <span class="tp-tick-text mono tp-tick-pos-75">75%</span>
        <span class="tp-tick-text mono tp-tick-pos-85">85%</span>
        <span class="tp-tick-text mono tp-tick-pos-95">95%</span>
      </div>
      <div class="tp-stats-row">
        <span>剩余 <strong class="mono">${remGb} GB</strong></span>
        <span>已用 <strong class="mono">${pct.toFixed(1)}%</strong></span>
      </div>
      ${periodHtml}
      <p class="tp-hint">${esc(hintText)}</p>
    `;
  } else {
    vpsBody = `<p class="tp-offline">暂时没拿到整机流量数据（新版服务上线后即显示）。这不影响正常下载和联机。</p>`;
  }

  const dlExhausted = Boolean(mirrorStatus?.exhausted);
  const dlBudgetGb = mirrorStatus?.budgetBytes ? mirrorStatus.budgetBytes / 1e9 : 50;
  const dlUsedGb = mirrorStatus?.usedBytes ? mirrorStatus.usedBytes / 1e9 : 0;
  const dlPct = mirrorStatus?.budgetBytes ? Math.min(100, (mirrorStatus.usedBytes / mirrorStatus.budgetBytes) * 100) : 0;
  const active = Number(mirrorStatus?.active) || 0;
  const globalMax = Number(mirrorStatus?.globalMax) || 32;
  const speedKBps = Number(mirrorStatus?.perConnKBps) || 0;
  const speedText = speedKBps >= 1024 ? `${(speedKBps / 1024).toFixed(1)} MB/s` : `${speedKBps.toFixed(0)} KB/s`;

  const dlBody = mirrorStatus
    ? `
      <div class="tp-main-row">
        <div class="tp-big"><strong class="mono">${dlUsedGb.toFixed(2)}</strong><span class="tp-unit mono">/ ${dlBudgetGb.toFixed(0)} GB</span></div>
        <span class="tp-badge ${dlExhausted ? "is-protected" : "is-normal"}"><i></i>${dlExhausted ? "额度已用尽" : "直连正常"}</span>
      </div>
      <div class="tp-meter-block">
        <div class="tp-meter-track">
          <div class="tp-meter-fill ${dlExhausted ? "is-protected" : "is-dl"}" style="width:${dlPct.toFixed(2)}%"></div>
        </div>
      </div>
      <div class="tp-stats-row">
        <span>正在下载 <strong class="mono">${active} / ${globalMax} 人</strong></span>
        <span>单线限速 <strong class="mono">${speedText}</strong></span>
      </div>
      <p class="tp-hint">${dlExhausted ? "下载额度已用尽或处于流量保护期：模组 zip 已自动转 GitHub 下载，回放包下载暂时受限。" : "模组 zip 安装包与回放包下载共用这里的月度额度；额度用完后 zip 自动转 GitHub，回放下载暂停。"}</p>
    `
    : `<p class="tp-offline">镜像线路状态暂未返回，可以直接走 GitHub Releases 下载，不受影响。</p>`;

  return `<div class="traffic-panel-stack">
    <section class="traffic-panel-card">
      <header class="tp-card-head">
        <h3>VPS 整机流量开销 <span class="tp-sub-inline">房间联机、网页直播与中转共用</span></h3>
        <span class="tp-live-tag">每月 17 号重置</span>
      </header>
      <div class="tp-card-body">${vpsBody}</div>
    </section>
    <section class="traffic-panel-card">
      <header class="tp-card-head">
        <h3>下载镜像额度 <span class="tp-sub-inline">安装包 zip 与回放包下载共用</span></h3>
        <span class="tp-live-tag">30 秒自动刷新</span>
      </header>
      <div class="tp-card-body">${dlBody}</div>
    </section>
  </div>`;
}

function shaBadge(sha) {
  if (!sha) return "";
  return `<button type="button" class="sha-chip mono" data-copy-sha="${esc(sha)}" data-tip="点击复制完整 SHA256 校验值"><span>SHA256 ${esc(sha.slice(0, 12))}…</span>${icon("copy")}</button>`;
}

function subnav(active) {
  return `<nav class="subnav" aria-label="下载与更新日志">
    <a href="#/changelog" class="${active === "changelog" ? "on" : ""}">${icon("history")}<span>更新日志</span></a>
    <a href="#/download" class="${active === "download" ? "on" : ""}">${icon("download")}<span>模组下载</span></a>
  </nav>`;
}

function passTop(rightLabel) {
  return `<div class="pass-top">
    <span class="pass-label"><span>PeakCSR · Flight Pass</span></span>
    <span class="pass-right"><span class="pass-flight">${esc(rightLabel)}</span><span class="barcode" aria-hidden="true"></span></span>
  </div>`;
}

function downloadLinks(release, version, compact = false) {
  const btnSize = compact ? " button-compact" : "";
  const ghUrl = githubAssetUrl(release, version);
  const mirrorBtn = release?.mirror
    ? `<a class="button button-primary${btnSize}" href="${esc(mirrorUrl(version))}" download>${icon("download")} VPS 镜像下载</a>`
    : "";
  const ghClass = mirrorBtn ? "button-secondary" : "button-primary";
  return `${mirrorBtn}
    <a class="button ${ghClass}${btnSize}" href="${esc(ghUrl)}" target="_blank" rel="noopener noreferrer">${icon("download")} GitHub 下载</a>`;
}

export function downloadPage(data, mirrorStatus, trafficStatus = null) {
  const latestRelease = data.releases.find((r) => r.isLatest) || null;
  const exhausted = Boolean(mirrorStatus?.exhausted);

  const primaryLinks = exhausted && latestRelease
    ? `<a class="button button-primary" href="${esc(githubAssetUrl(latestRelease, latestRelease.version))}" target="_blank" rel="noopener noreferrer">${icon("download")} GitHub 下载最新版</a>
       <a class="button button-secondary" href="${esc(mirrorUrl(data.latest))}" download>仍从 VPS 镜像尝试</a>`
    : downloadLinks(latestRelease, data.latest);

  const statusBanner = `<div id="traffic-dashboard-slot">${trafficDashboardHtml(mirrorStatus, trafficStatus)}</div>`;

  const historyRows = data.releases.map((r) => {
    const ghUrl = githubAssetUrl(r, r.version);
    return `<tr>
      <td><strong class="mono">v${esc(r.version)}</strong>${r.isLatest ? ' <span class="cl-latest">最新</span>' : ""}</td>
      <td class="mono">${esc(r.date || "—")}</td>
      <td class="mono">${formatBytes(r.size)}</td>
      <td><div class="dl-row-actions">
        ${r.mirror ? `<a class="button button-secondary button-compact" href="${esc(mirrorUrl(r.version))}" download>VPS 镜像</a>` : ""}
        <a class="button button-secondary button-compact" href="${esc(ghUrl)}" target="_blank" rel="noopener noreferrer">GitHub</a>
        ${shaBadge(r.sha256)}
      </div></td>
    </tr>`;
  }).join("");

  const deps = data.dependencies.map((d) => `<li class="mono">${esc(d)}</li>`).join("");

  return `<section class="pass release-pass enter">
    ${passTop("PCSR 1V1")}
    ${subnav("download")}
    <div class="pass-head">
      <div class="field wide"><span>MOD PACKAGE</span><b>模组下载</b></div>
      <div class="field"><span>最新版本</span><b class="mono">${esc(data.latest)}</b></div>
      <div class="field field-link"><a class="cl-inline-link" href="${esc(data.releasesPageUrl)}" target="_blank" rel="noopener noreferrer">GitHub Releases →</a></div>
    </div>
    <div class="perforation" aria-hidden="true"></div>

    <div class="pass-body release-body">
      <div class="dl-top-dashboard">
        <div class="release-hero-panel dl-hero-full">
          <div class="dl-hero-top">
            <div class="dl-hero-kicker">LATEST STABLE PACKAGE</div>
            <div class="dl-hero-version-row">
              <h2 class="dl-hero-ver mono">v${esc(data.latest)}</h2>
              <span class="cl-latest">最新版</span>
            </div>
            <p class="dl-hero-desc">${esc(latestRelease?.summary || "标准 Thunderstore zip 安装包，支持通过模组管理器一键导入本地模组。")}</p>
            <div class="dl-hero-specs">
              <div class="dl-hero-spec"><span>安装包大小</span><strong class="mono">${latestRelease?.size ? formatBytes(latestRelease.size) : "—"}</strong></div>
              <div class="dl-hero-spec"><span>更新日期</span><strong class="mono">${esc(latestRelease?.date || "—")}</strong></div>
              <div class="dl-hero-spec"><span>压缩包格式</span><strong class="mono">.zip</strong></div>
            </div>
            <div class="dl-hero-summary-box">
              <p class="dl-hero-tip-line"><strong>下载线路建议</strong>：优先选 VPS 国内镜像（免梯子直连）；若镜像繁忙或触发流量保护，直接点右侧 GitHub 下载即可。</p>
            </div>
            <div class="dl-hero-art" aria-hidden="true">
              <svg class="dl-hero-mountain" viewBox="0 0 560 104" preserveAspectRatio="xMidYMax slice" xmlns="http://www.w3.org/2000/svg">
                <defs>
                  <linearGradient id="pkSky" x1="0" y1="0" x2="0" y2="1">
                    <stop offset="0" stop-color="#5b80f0" stop-opacity=".24"/>
                    <stop offset="1" stop-color="#5b80f0" stop-opacity="0"/>
                  </linearGradient>
                  <linearGradient id="pkBack" x1="0" y1="0" x2="0" y2="1">
                    <stop offset="0" stop-color="#3d63d6" stop-opacity=".45"/>
                    <stop offset="1" stop-color="#131828" stop-opacity=".9"/>
                  </linearGradient>
                  <linearGradient id="pkFront" x1="0" y1="0" x2="0" y2="1">
                    <stop offset="0" stop-color="#5b80f0" stop-opacity=".7"/>
                    <stop offset="1" stop-color="#1d2337" stop-opacity="1"/>
                  </linearGradient>
                  <linearGradient id="pkSnow" x1="0" y1="0" x2="0" y2="1">
                    <stop offset="0" stop-color="#eef0f6" stop-opacity=".92"/>
                    <stop offset="1" stop-color="#9ec0ff" stop-opacity=".35"/>
                  </linearGradient>
                </defs>
                <rect x="0" y="0" width="560" height="104" fill="url(#pkSky)"/>
                <g stroke="#8fa8ff" stroke-opacity=".1" stroke-width="1">
                  <line x1="0" y1="24" x2="560" y2="24"/><line x1="0" y1="52" x2="560" y2="52"/><line x1="0" y1="80" x2="560" y2="80"/>
                  <line x1="90" y1="0" x2="90" y2="104"/><line x1="210" y1="0" x2="210" y2="104"/><line x1="330" y1="0" x2="330" y2="104"/><line x1="450" y1="0" x2="450" y2="104"/>
                </g>
                <path d="M0 104 L88 52 L136 72 L214 24 L282 62 L344 14 L430 68 L486 46 L560 90 L560 104 Z" fill="url(#pkBack)"/>
                <path d="M0 104 L64 76 L148 42 L208 74 L296 35 L366 80 L446 40 L560 95 L560 104 Z" fill="url(#pkFront)"/>
                <path d="M296 35 L270 50 L286 47 L300 56 L314 45 L325 50 Z" fill="url(#pkSnow)"/>
                <path d="M344 14 L320 32 L338 27 L350 36 L363 25 L374 34 Z" fill="url(#pkSnow)"/>
                <polyline points="296,35 318,23 344,14" fill="none" stroke="#ff9a45" stroke-width="2" stroke-dasharray="4 3"/>
                <circle cx="296" cy="35" r="3.5" fill="#ff9a45"/>
                <circle cx="344" cy="14" r="4.5" fill="#ff9a45"/>
                <circle cx="344" cy="14" r="10" fill="#ff9a45" fill-opacity=".2"/>
              </svg>
              <div class="dl-hero-art-caption"><span class="mono">PeakCSR · PCSR 1v1</span><span>双线路分发 · 权威计分 · 严格版本校验</span></div>
            </div>
          </div>
          <div class="dl-hero-bottom">
            <div class="release-hero-actions">${primaryLinks}</div>
          </div>
        </div>
        ${statusBanner}
      </div>
      <p class="dl-protect-note">${icon("shield")} 流量优先级：打排位和算分 ＞ 在线数据 ＞ 网页直播和下载。流量紧张时系统只会给直播和下载降速，绝不卡你的对局。</p>

      <div class="dl-install-grid">
        <section class="dl-step-card">
          <div class="dl-step-num">01</div>
          <h3>安装模组管理器</h3>
          <p>安装 <a href="https://thunderstore.io/c/peak/" target="_blank" rel="noopener noreferrer">Thunderstore Mod Manager</a> 或 r2modman，并选择游戏 <strong>PEAK</strong>。</p>
        </section>
        <section class="dl-step-card">
          <div class="dl-step-num">02</div>
          <h3>安装前置依赖</h3>
          <p>在管理器中安装以下两个硬依赖（缺一不可）：</p>
          <ul class="dl-dep-list">${deps}</ul>
        </section>
        <section class="dl-step-card">
          <div class="dl-step-num">03</div>
          <h3>导入 PeakCSR 压缩包</h3>
          <p>在模组列表中选择 <strong>Import local mod（导入本地模组）</strong>，选中下载的 <span class="mono">DBJD-CR-PeakCSR-*.zip</span>（无需解压）。启动游戏后按 <span class="mono">F10</span> 开始排位。</p>
        </section>
      </div>

      <div class="dl-history-block">
        <div class="dl-subhead">
          <div><span class="eyebrow">VERSION ARCHIVE</span><h2>版本下载列表</h2></div>
          <a class="text-link" href="#/changelog">查看更新日志 ${icon("arrow")}</a>
        </div>
        <p class="dl-history-tip">排位采用严格双端版本一致校验，建议所有玩家始终使用最新版本。历史版本仅供留档查验。</p>
        <div class="table-wrap dl-history-wrap">
          <table class="rules-table dl-history-table">
            <thead><tr><th>版本</th><th>发布日期</th><th>大小</th><th>下载与校验</th></tr></thead>
            <tbody>${historyRows}</tbody>
          </table>
        </div>
      </div>
    </div>
  </section>`;
}

function kindOf(entry) {
  return KIND_META[entry.type] ? entry.type : "other";
}

function renderEntries(entries) {
  return `<div class="cl-body">${entries.map((entry) => {
    const key = kindOf(entry);
    const meta = KIND_META[key];
    const title = entry.title ? `<strong class="cl-entry-lead">${esc(entry.title)}</strong>` : "";
    return `<p class="cl-entry" data-kind="${esc(key)}"><span class="cl-kind ${meta.cls}">${meta.label}</span>${title}<span class="cl-entry-text">${esc(entry.text)}</span></p>`;
  }).join("")}</div>`;
}

export function changelogPage(data) {
  const latest = data.latest;
  const pending = data.pending;
  const versionsForJump = data.releases.map((r) => ({ value: versionSlug(r.version), label: `${r.version}${r.isLatest ? "（最新）" : ""}` }));
  if (pending) {
    versionsForJump.unshift({ value: "v0-7-pending", label: `${pending.range} · 整理中` });
  }

  const pendingHtml = pending ? `<section class="cl-ver cl-pending" id="v0-7-pending" data-pending-card>
      <header class="cl-head">
        <h2 class="cl-num">${esc(pending.range)}</h2>
        <span class="cl-kind k-improve">整理中</span>
        <button type="button" class="cl-share" data-cl-share="v0-7-pending" aria-label="复制该部分链接">分享</button>
      </header>
      <div class="cl-body"><p class="cl-entry"><span class="cl-entry-text">${esc(pending.note)}</span></p></div>
      <div class="cl-pending-actions">
        <a class="button button-primary button-compact" href="#/download">${icon("download")} 下载最新版 ${esc(latest)}</a>
        <a class="cl-inline-link" href="${esc(data.repoUrl)}/commits/main" target="_blank" rel="noopener noreferrer">查看实时提交记录 →</a>
      </div>
    </section>` : "";

  const sections = data.releases.map((r) => {
    const slug = versionSlug(r.version);
    const entries = Array.isArray(r.entries) ? r.entries : [];
    const body = entries.length
      ? renderEntries(entries)
      : `<div class="cl-body"><p class="cl-empty-note">${r.isLatest ? `当前最新联机版本（v${esc(r.version)}），自 v0.6.30 以来的全量更新内容将在 0.7 系列稳定后整理发布。` : esc(r.summary || "本版本更新说明暂缺，可点击下方链接查看 GitHub 对比记录。")}</p></div>`;
    return `<section class="cl-ver" id="${esc(slug)}" data-cl-ver="${esc(r.version)}">
      <header class="cl-head">
        <h2 class="cl-num">${esc(r.version)}</h2>
        ${r.isLatest ? '<span class="cl-latest">最新</span>' : ""}
        <div class="cl-head-right">${r.date ? `<time class="cl-date mono" datetime="${esc(r.date)}">${esc(r.date)}</time>` : ""}<button type="button" class="cl-share" data-cl-share="${esc(slug)}" aria-label="复制该版本链接">分享</button></div>
      </header>
      ${r.summary && entries.length ? `<p class="cl-summary">${esc(r.summary)}</p>` : ""}
      ${body}
      <div class="cl-links">
        <a class="cl-inline-link" href="${esc(githubAssetUrl(r, r.version))}" target="_blank" rel="noopener noreferrer">下载该版本 zip ↗</a>
        ${r.compareUrl ? `<a class="cl-inline-link" href="${esc(r.compareUrl)}" target="_blank" rel="noopener noreferrer">完整代码对比 ↗</a>` : ""}
        ${r.releaseUrl ? `<a class="cl-inline-link" href="${esc(r.releaseUrl)}" target="_blank" rel="noopener noreferrer">GitHub Release ↗</a>` : ""}
      </div>
    </section>`;
  }).join("");

  return `<section class="pass cl-pass enter">
    ${passTop("PCSR 1V1")}
    ${subnav("changelog")}
    <div class="pass-head">
      <div class="field wide"><span>Release Notes</span><b>更新日志</b></div>
      <div class="field"><span>最新版本</span><b class="mono">${esc(latest)}</b></div>
      <div class="field field-link"><a class="cl-inline-link" href="${esc(data.releasesPageUrl)}" target="_blank" rel="noopener noreferrer">GitHub Releases →</a></div>
    </div>
    <div class="perforation" aria-hidden="true"></div>

    <div class="cl-toolbar">
      <label class="cl-jump">
        <span>跳转到版本</span>
        <select class="pick" id="cl-jump-select">
          <option value="">选择版本…</option>
          ${versionsForJump.map((v) => `<option value="${esc(v.value)}">${esc(v.label)}</option>`).join("")}
        </select>
      </label>
      <div class="pill-group cl-filter-pills" role="group" aria-label="按更新类型筛选">
        <button type="button" class="pill selected" data-cl-filter="all" aria-pressed="true">全部</button>
        ${Object.entries(KIND_META).map(([key, meta]) => `<button type="button" class="pill" data-cl-filter="${esc(key)}" aria-pressed="false"><i class="cl-dot ${meta.cls}"></i>${esc(meta.label)}</button>`).join("")}
      </div>
    </div>

    <div class="cl-stream">
      ${pendingHtml}
      ${sections}
    </div>
  </section>`;
}

function copyText(text) {
  if (navigator.clipboard?.writeText) return navigator.clipboard.writeText(text);
  const ta = document.createElement("textarea");
  ta.value = text;
  document.body.appendChild(ta);
  ta.select();
  document.execCommand("copy");
  ta.remove();
  return Promise.resolve();
}

export function bindReleasePage(root, { mode, initialTarget = "" }) {
  const cleanups = [];

  const onClick = (event) => {
    const copyBtn = event.target?.closest?.("[data-copy-sha]");
    if (copyBtn) {
      copyText(copyBtn.dataset.copySha || "").then(() => {
        const label = copyBtn.querySelector("span");
        if (!label || label.dataset.original === "0") return;
        const prev = label.textContent;
        label.dataset.original = "0";
        label.textContent = "已复制完整 SHA256";
        copyBtn.classList.add("is-copied");
        const t = setTimeout(() => {
          label.textContent = prev;
          label.dataset.original = "1";
          copyBtn.classList.remove("is-copied");
        }, 1800);
        cleanups.push(() => clearTimeout(t));
      });
      return;
    }

    const shareBtn = event.target?.closest?.("[data-cl-share]");
    if (shareBtn) {
      const slug = shareBtn.dataset.clShare;
      const url = `${location.origin}${location.pathname}#/changelog?v=${encodeURIComponent(slug)}`;
      copyText(url).then(() => {
        const prev = shareBtn.innerHTML;
        shareBtn.textContent = "已复制 ✓";
        shareBtn.classList.add("done");
        const t = setTimeout(() => { shareBtn.innerHTML = prev; shareBtn.classList.remove("done"); }, 1800);
        cleanups.push(() => clearTimeout(t));
      });
      return;
    }

    const filterBtn = event.target?.closest?.("[data-cl-filter]");
    if (filterBtn) {
      const kind = filterBtn.dataset.clFilter;
      root.querySelectorAll("[data-cl-filter]").forEach((b) => {
        const active = b.dataset.clFilter === kind;
        b.classList.toggle("selected", active);
        b.setAttribute("aria-pressed", String(active));
      });
      applyEntryFilter(root, kind);
    }
  };

  root.addEventListener("click", onClick);
  cleanups.push(() => root.removeEventListener("click", onClick));

  const jump = root.querySelector("#cl-jump-select");
  if (jump) {
    const onJump = () => {
      const targetId = jump.value;
      if (!targetId) return;
      scrollToReleaseSection(targetId);
      jump.value = "";
    };
    jump.addEventListener("change", onJump);
    cleanups.push(() => jump.removeEventListener("change", onJump));
  }

  if (mode === "changelog" && initialTarget) {
    let targetId = initialTarget.startsWith("v") ? initialTarget : versionSlug(initialTarget);
    if (initialTarget === "pending") targetId = "v0-7-pending";
    const t = setTimeout(() => scrollToReleaseSection(targetId), 80);
    cleanups.push(() => clearTimeout(t));
  }

  if (mode === "download") {
    let refreshing = false;
    const refreshTraffic = async () => {
      if (refreshing || document.hidden) return;
      refreshing = true;
      try {
        const [mirrorStatus, trafficStatus] = await Promise.all([
          loadMirrorStatus(),
          loadTrafficStatus()
        ]);
        const slot = root.querySelector("#traffic-dashboard-slot");
        if (slot && (mirrorStatus || trafficStatus)) {
          slot.innerHTML = trafficDashboardHtml(mirrorStatus, trafficStatus);
        }
      } finally {
        refreshing = false;
      }
    };
    const timer = setInterval(refreshTraffic, 30000);
    const onVis = () => { if (!document.hidden) refreshTraffic(); };
    document.addEventListener("visibilitychange", onVis);
    cleanups.push(() => {
      clearInterval(timer);
      document.removeEventListener("visibilitychange", onVis);
    });
  }

  return () => cleanups.forEach((fn) => fn());
}

function applyEntryFilter(root, kind) {
  root.querySelectorAll(".cl-ver").forEach((sec) => {
    const entries = sec.querySelectorAll(".cl-entry[data-kind]");
    if (!entries.length || kind === "all") {
      sec.hidden = false;
      return;
    }
    let visible = 0;
    entries.forEach((el) => {
      const match = el.dataset.kind === kind;
      el.hidden = !match;
      if (match) visible++;
    });
    sec.hidden = visible === 0;
  });
  root.querySelectorAll("[data-pending-card]").forEach((el) => {
    el.hidden = kind !== "all";
  });
}

function scrollToReleaseSection(id) {
  const el = document.getElementById(id);
  if (!el) return;
  const top = el.getBoundingClientRect().top + window.scrollY - 96;
  window.scrollTo({ top: Math.max(0, top), behavior: "smooth" });
  el.classList.add("is-highlighted");
  setTimeout(() => el.classList.remove("is-highlighted"), 2200);
}

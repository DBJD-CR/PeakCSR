import { esc } from "./dom.js";

// 原版道具 WebP 雪碧图图集 (website/assets/items/atlas.json + sprite.webp)
// 图标坐标与官方中文名统一以图集为数据源；图集加载前或未收录新道具时退回极简短标签
let atlasState = "idle"; // idle | loading | ready
let atlasData = null;
let atlasRetryAt = 0;
const ATLAS_RETRY_DELAY_MS = 3000;
const atlasListeners = new Set();
const pendingSpriteEls = new Set();

export function getItemAtlasState() {
  return atlasState;
}

export function ensureItemAtlas(onReady) {
  if (typeof onReady === "function") {
    if (atlasState === "ready") {
      onReady(atlasData);
      return;
    }
    atlasListeners.add(onReady);
  }
  if (atlasState !== "idle") return;
  if (atlasRetryAt > 0 && Date.now() < atlasRetryAt) return;
  atlasState = "loading";

  fetch("./assets/items/atlas.json", { headers: { Accept: "application/json" } })
    .then((resp) => (resp.ok ? resp.json() : null))
    .then((data) => {
      if (data && data.sprite && data.tile > 0 && (data.byId || data.byKey)) {
        atlasData = data;
        atlasRetryAt = 0;
        atlasState = "ready";
        const listeners = Array.from(atlasListeners);
        atlasListeners.clear();
        for (const fn of listeners) {
          try { fn(atlasData); } catch {}
        }
      } else {
        atlasState = "idle";
        atlasRetryAt = Date.now() + ATLAS_RETRY_DELAY_MS;
      }
    })
    .catch(() => {
      atlasState = "idle";
      atlasRetryAt = Date.now() + ATLAS_RETRY_DELAY_MS;
    });
}

// 槽位边框与底色分类: relic(护符遗物) / med(医疗恢复) / tool(攀爬工具) / food(食物饮料) / util(辅助道具)
function inferCategory(key) {
  const lower = key.toLowerCase();
  if (lower.includes("amulet") || lower.includes("gem") || lower.includes("idol")
    || lower.includes("skull") || lower.includes("effigy") || lower.includes("bugle_magic")
    || lower.includes("warp") || lower.includes("pandora") || lower.includes("bookofbones")
    || lower.includes("ritual") || lower.includes("faerie") || lower.includes("infinite")
    || lower.includes("scoutshonor")) {
    return "relic";
  }
  if (lower.includes("heal") || lower.includes("aid") || lower.includes("bandage")
    || lower.includes("antidote") || lower.includes("cure") || lower.includes("aloe")
    || lower.includes("sunscreen") || lower.includes("heat") || lower.includes("medicinal")) {
    return "med";
  }
  if (lower.includes("rope") || lower.includes("hook") || lower.includes("spike")
    || lower.includes("chalk") || lower.includes("chain") || lower.includes("balloon")
    || lower.includes("glider") || lower.includes("jetpack") || lower.includes("rocket")
    || lower.includes("parachute") || lower.includes("parasol") || lower.includes("shroom")
    || lower.includes("bean") || lower.includes("cannon") || lower.includes("zooka")
    || lower.includes("fungus")) {
    return "tool";
  }
  if (lower.includes("berry") || lower.includes("mushroom") || lower.includes("coconut")
    || lower.includes("egg") || lower.includes("honey") || lower.includes("cookie")
    || lower.includes("milk") || lower.includes("drink") || lower.includes("food")
    || lower.includes("glizzy") || lower.includes("frog") || lower.includes("lollipop")
    || lower.includes("granola") || lower.includes("trailmix") || lower.includes("marshmallow")
    || lower.includes("worm")) {
    return "food";
  }
  return "util";
}

function compactFallbackLabel(rawKey, zh) {
  const label = String(zh || "").trim();
  if (label && label.length <= 3) return label;
  const cleaned = String(rawKey || "")
    .replace(/^Item_/i, "")
    .replace(/_?Variant$/i, "")
    .replace(/[_-]+/g, " ")
    .trim();
  if (!cleaned) return label ? label.slice(0, 3) : "?";
  const words = cleaned.split(/\s+/);
  if (words.length === 1) return words[0].slice(0, 4);
  return words.map((w) => w[0]).join("").toUpperCase().slice(0, 4);
}

export function resolveItemMeta(slot) {
  if (!slot || typeof slot !== "object") return null;
  const key = String(slot.k || "").trim();
  const hasId = slot.id !== undefined && slot.id !== null && Number.isInteger(Number(slot.id)) && Number(slot.id) >= 0;
  const id = hasId ? Number(slot.id) : -1;
  if (!key && !hasId) return null;

  let spriteEntry = null;
  if (atlasData) {
    if (key && atlasData.byKey && atlasData.byKey[key]) {
      spriteEntry = atlasData.byKey[key];
    } else if (hasId && atlasData.byId && atlasData.byId[String(id)]) {
      spriteEntry = atlasData.byId[String(id)];
    }
  }

  const zh = (spriteEntry && spriteEntry.zh)
    || (key ? key.replace(/^Item_/i, "").replace(/_/g, " ") : `#${id}`);
  const short = compactFallbackLabel(key, zh);
  const cat = inferCategory(key);

  const hasPercent = slot.p !== undefined && slot.p !== null && Number.isFinite(Number(slot.p));
  const percent = hasPercent ? Math.max(0, Math.min(100, Math.round(Number(slot.p)))) : null;

  const cook = Math.max(0, Math.min(12, Math.round(Number(slot.c) || 0)));

  return {
    id,
    key,
    zh,
    cook,
    short,
    cat,
    uses: Number(slot.u) || 0,
    percent,
    sprite: spriteEntry && atlasData ? {
      url: atlasData.sprite,
      x: Number(spriteEntry.x) || 0,
      y: Number(spriteEntry.y) || 0,
      tile: Number(atlasData.tile) || 48,
      width: Number(atlasData.width) || 0,
      height: Number(atlasData.height) || 0
    } : null
  };
}

function buildSpriteStyle(sprite, size) {
  const { url, x, y, tile, width, height } = sprite;
  const scale = size / tile;
  const bgW = width > 0 ? `${(width * scale).toFixed(1)}px` : "auto";
  const bgH = height > 0 ? `${(height * scale).toFixed(1)}px` : "auto";
  const bgX = `${(-x * scale).toFixed(1)}px`;
  const bgY = `${(-y * scale).toFixed(1)}px`;
  return `background-image:url('${esc(url)}');background-size:${bgW} ${bgH};background-position:${bgX} ${bgY}`;
}

// 槽位内精灵图: 尺寸全部挂在 --slot-icon 上, 由 CSS 随槽位宽度等比缩放
const SLOT_ICON_UNIT = "var(--slot-icon, 30px)";
function buildSlotSpriteStyle(sprite) {
  const { url, x, y, tile, width, height } = sprite;
  const t = tile > 0 ? tile : 48;
  const bgW = width > 0 ? `calc(${SLOT_ICON_UNIT} * ${(width / t).toFixed(4)})` : "auto";
  const bgH = height > 0 ? `calc(${SLOT_ICON_UNIT} * ${(height / t).toFixed(4)})` : "auto";
  const bgX = `calc(${SLOT_ICON_UNIT} * ${(-x / t).toFixed(4)})`;
  const bgY = `calc(${SLOT_ICON_UNIT} * ${(-y / t).toFixed(4)})`;
  return `background-image:url('${esc(url)}');background-size:${bgW} ${bgH};background-position:${bgX} ${bgY}`;
}

export function renderItemSpriteHtml(key, { size = 18, className = "" } = {}) {
  const cleanKey = String(key || "").trim();
  if (!cleanKey) return "";
  const px = Number(size) > 0 ? Number(size) : 18;
  const meta = resolveItemMeta({ k: cleanKey });
  const cls = [className, meta && meta.sprite ? "is-ready" : ""].filter(Boolean).join(" ");
  const styleAttr = meta && meta.sprite ? ` style="${buildSpriteStyle(meta.sprite, px)}"` : "";
  return `<i class="${esc(cls)}" data-item-sprite="${esc(cleanKey)}" data-sprite-size="${px}"${styleAttr} aria-hidden="true"></i>`;
}

function applySpriteToElement(el) {
  const key = el.getAttribute("data-item-sprite") || "";
  const size = Number(el.getAttribute("data-sprite-size")) || 18;
  const meta = resolveItemMeta({ k: key });
  if (!meta || !meta.sprite) return false;
  const { url, x, y, tile, width, height } = meta.sprite;
  const scale = size / tile;
  el.style.backgroundImage = `url('${url}')`;
  el.style.backgroundSize = width > 0 && height > 0
    ? `${(width * scale).toFixed(1)}px ${(height * scale).toFixed(1)}px`
    : "auto";
  el.style.backgroundPosition = `${(-x * scale).toFixed(1)}px ${(-y * scale).toFixed(1)}px`;
  el.classList.add("is-ready");
  return true;
}

function flushPendingSprites() {
  for (const el of Array.from(pendingSpriteEls)) {
    if (!el.isConnected) {
      pendingSpriteEls.delete(el);
      continue;
    }
    if (applySpriteToElement(el)) {
      pendingSpriteEls.delete(el);
    }
  }
}

export function mountItemSprites(root = document) {
  if (!root || typeof root.querySelectorAll !== "function") return;
  const nodes = Array.from(root.querySelectorAll("[data-item-sprite]"));
  if (!nodes.length) return;

  if (atlasState === "ready") {
    for (const el of nodes) {
      if (el.isConnected) applySpriteToElement(el);
    }
    return;
  }

  for (const el of Array.from(pendingSpriteEls)) {
    if (!el.isConnected) pendingSpriteEls.delete(el);
  }
  for (const el of nodes) {
    if (el.isConnected) pendingSpriteEls.add(el);
  }
  ensureItemAtlas(flushPendingSprites);
}

export function renderItemSlotHtml(slot, { selected = false, mini = false } = {}) {
  const meta = resolveItemMeta(slot);
  const hasUses = Boolean(meta && meta.uses > 0);
  const hasPercent = Boolean(meta && meta.percent !== null);
  const showBar = hasPercent || hasUses;
  const barPct = hasPercent ? meta.percent : 100;
  const cls = `live-slot${selected ? " is-selected" : ""}${mini ? " is-mini" : ""}${meta ? ` cat-${meta.cat}` : " is-empty"}`;
  // 所有槽位都预留使用条位置 (无使用条时隐藏), 保证同一行道具框上下对齐
  const barHtml = showBar
    ? `<span class="live-slot-bar" aria-hidden="true"><i style="width:${barPct}%"></i></span>`
    : `<span class="live-slot-bar is-hidden" aria-hidden="true"></span>`;

  if (!meta) {
    return `<span class="live-slot-cell">${barHtml}<span class="${cls}" role="img" aria-label="空槽位"></span></span>`;
  }

  const remainText = hasUses ? `剩余 ${meta.uses} 次` : hasPercent ? `剩余 ${meta.percent}%` : "";
  const cookSuffix = meta.cook === 1 ? "烧熟了" : meta.cook === 2 ? "烧透了" : meta.cook === 3 ? "烧糊了" : meta.cook > 3 ? "烧焦了" : "";
  const title = cookSuffix ? `${meta.zh}${cookSuffix}` : meta.zh;
  const tipSub = [cookSuffix, remainText, selected ? "当前手持" : ""].filter(Boolean).join(" · ");
  const ariaLabel = [title, remainText, selected ? "当前手持" : ""].filter(Boolean).join("，");
  const tipAttrs = `data-tip="${esc(title)}"${tipSub ? ` data-tip-sub="${esc(tipSub)}"` : ""}`;

  if (meta.sprite) {
    const style = buildSlotSpriteStyle(meta.sprite);
    const cookCls = cookSuffix ? ` cook-${Math.min(meta.cook, 4)}` : "";
    return `<span class="live-slot-cell">${barHtml}<span class="${cls} has-sprite" role="img" aria-label="${esc(ariaLabel)}" ${tipAttrs}><i class="live-slot-sprite${cookCls}" style="${style}" aria-hidden="true"></i></span></span>`;
  }

  return `<span class="live-slot-cell">${barHtml}<span class="${cls}" role="img" aria-label="${esc(ariaLabel)}" ${tipAttrs}><span class="live-slot-text">${esc(meta.short)}</span></span></span>`;
}

// 门户多语言运行时：DOM 级即时翻译 + MutationObserver 增量跟随 + 免刷新还原中文
// 不改动业务模板与接口数据，已展开抽屉、滚动位置和事件监听在切换语言后完整保留。

import { EXACT, ITEM_EN, ACTIVE_PATTERNS, RELEASE_EXTRA, trFragment } from "./i18n-data.js";

const STORAGE_KEY = "pcsr-lang";
const TEXT_ATTRS = ["placeholder", "aria-label", "data-tip", "data-tip-sub", "data-label", "alt"];
const SKIP_SELECTOR = '#lang-toggle, [translate="no"], .brand-word, script, style, code, pre';
const NAME_SELECTOR = ".mcard-name, .profile-name, .search-result-name, .podium-name, .sr-name, .live-player-name";
const ZH_DESC = "PeakCSR（PCSR）：PEAK 同种子 1v1 实时竞速排位天梯。查看冲线榜、全服速通榜、对局战报、实时在线与玩家档案。";

let currentLang = "zh";
let observer = null;
let active = false;
let lastZhTitle = typeof document !== "undefined" ? document.title : "PeakCSR 天梯";

// WeakMap 持有原文映射，不阻碍已移除节点被 GC 回收
const textZhMap = new WeakMap();
const attrZhMap = new WeakMap();

// 长句兜底词组替换（按长度降序，先长后短）
const PHRASE_FALLBACK = (() => {
  const merged = { ...ITEM_EN };
  for (const [k, v] of Object.entries(EXACT)) {
    if (k.length >= 2 && v && k !== v) merged[k] = v;
  }
  return Object.entries(merged).sort((a, b) => b[0].length - a[0].length);
})();

function readStoredLang() {
  try {
    return localStorage.getItem(STORAGE_KEY) === "en" ? "en" : "zh";
  } catch {
    return "zh";
  }
}

function writeStoredLang(lang) {
  try {
    localStorage.setItem(STORAGE_KEY, lang);
  } catch {
    // 隐私模式下静默忽略
  }
}

export function currentLangValue() {
  return currentLang;
}

export function t(text) {
  return currentLang === "en" ? translateString(text) : String(text ?? "");
}

function hasCjk(text) {
  return /[\u4e00-\u9fff]/.test(text);
}

function formatLoosePunctuation(value) {
  return value
    .replace(/\s*：\s*/g, ": ")
    .replace(/（/g, " (")
    .replace(/）/g, ") ")
    .replace(/「/g, ' "')
    .replace(/」/g, '"')
    .replace(/，/g, ", ")
    .replace(/、/g, ", ")
    .replace(/；/g, "; ")
    .replace(/。/g, ".")
    .replace(/｜/g, " | ")
    .replace(/～/g, "~")
    .replace(/\s+([,.;:?!])/g, "$1")
    .replace(/([.!?])(?=[A-Za-z])/g, "$1 ")
    .replace(/[ \t]{2,}/g, " ")
    .replace(/^([:.,;])/, " $1")
    .trim();
}

function translateCore(core) {
  if (Object.prototype.hasOwnProperty.call(EXACT, core)) {
    return EXACT[core];
  }
  for (const [re, replacement] of RELEASE_EXTRA) {
    if (re.test(core)) return core.replace(re, replacement);
  }

  // 富文本内联片段常带前导冒号（如 <strong>标题</strong>：正文）
  if (core.startsWith("：") || core.startsWith("，")) {
    const rest = core.slice(1).trim();
    const exactRest = Object.prototype.hasOwnProperty.call(EXACT, rest) ? EXACT[rest] : null;
    if (exactRest) return ": " + exactRest.replace(/^[:.]\s*/, "");
  }

  let value = core;
  for (const [re, replacement] of ACTIVE_PATTERNS) {
    re.lastIndex = 0;
    if (re.test(value)) {
      re.lastIndex = 0;
      value = value.replace(re, replacement);
      if (!hasCjk(value)) break;
    }
  }

  if (hasCjk(value)) {
    // 先替换完整长短语，再处理群系/路线等碎片词，避免短词先拆散长句
    for (const [zh, en] of PHRASE_FALLBACK) {
      if (value.includes(zh)) value = value.split(zh).join(en);
    }
    if (hasCjk(value)) value = trFragment(value);
    value = formatLoosePunctuation(value);
  }
  return value;
}

export function translateString(raw) {
  if (!raw || !hasCjk(raw)) return raw;
  const lead = raw.match(/^\s*/)[0];
  const tail = raw.match(/\s*$/)[0];
  const core = raw.trim();
  if (!core) return raw;
  return lead + translateCore(core) + tail;
}

function shouldSkipElement(el) {
  if (!el || el.nodeType !== 1) return false;
  return Boolean(el.closest(SKIP_SELECTOR));
}

function isSkippedText(node) {
  const parent = node.parentElement;
  if (!parent || shouldSkipElement(parent)) return true;
  if (parent.matches(NAME_SELECTOR)) return true;
  // 排行榜/榜首列表中直接子文本是玩家昵称，内部 <small> 战绩文案仍需翻译
  if (parent.matches(".rank-player, .summit-name") && node.parentNode === parent) return true;
  // 赛段对比表头玩家名容器只保护名字本身（同容器无统计文本）
  return false;
}

function translateTextNode(node) {
  if (!node || node.nodeType !== Node.TEXT_NODE || isSkippedText(node)) return;
  if (currentLang !== "en") return;
  const raw = node.nodeValue || "";
  if (!hasCjk(raw)) return;

  const prevApplied = textZhMap.get(node)?.applied;
  if (prevApplied === raw) return;

  const source = raw;
  const translated = translateString(source);
  textZhMap.set(node, { source, applied: translated });
  if (translated !== source) node.nodeValue = translated;
}

function translateAttrs(el) {
  if (!el || el.nodeType !== 1 || shouldSkipElement(el) || el.closest(NAME_SELECTOR)) return;
  if (currentLang !== "en") return;

  const attrs = TEXT_ATTRS;
  let map = attrZhMap.get(el);

  for (const attr of attrs) {
    if (!el.hasAttribute(attr)) continue;
    const val = el.getAttribute(attr) || "";
    if (!hasCjk(val)) continue;
    const prev = map?.get(attr);
    if (prev && prev.applied === val) continue;
    const translated = translateString(val);
    if (!map) {
      map = new Map();
      attrZhMap.set(el, map);
    }
    map.set(attr, { source: val, applied: translated });
    if (translated !== val) el.setAttribute(attr, translated);
  }
}

function translateTitle() {
  const nextTitle = translateString(document.title);
  if (nextTitle !== document.title) document.title = nextTitle;
}

export function translateTree(root) {
  if (currentLang !== "en" || !root) return;
  const start = root.nodeType === 9 ? root.documentElement : root;
  if (!start || (start.nodeType === 1 && shouldSkipElement(start))) return;

  if (start.nodeType === 1) translateAttrs(start);
  const walker = document.createTreeWalker(start, NodeFilter.SHOW_ELEMENT | NodeFilter.SHOW_TEXT, {
    acceptNode(node) {
      if (node.nodeType === 1) {
        return shouldSkipElement(node) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_ACCEPT;
      }
      return isSkippedText(node) ? NodeFilter.FILTER_REJECT : NodeFilter.FILTER_ACCEPT;
    }
  });

  let node = walker.nextNode();
  while (node) {
    if (node.nodeType === Node.TEXT_NODE) translateTextNode(node);
    else translateAttrs(node);
    node = walker.nextNode();
  }
  translateTitle();
}

function restoreChinese() {
  // 遍历当前仍存活的 DOM 还原原文；已脱离文档的节点随 WeakMap 自然回收
  const textWalker = document.createTreeWalker(document.documentElement, NodeFilter.SHOW_TEXT);
  let node = textWalker.nextNode();
  while (node) {
    const rec = textZhMap.get(node);
    if (rec && node.nodeValue === rec.applied) node.nodeValue = rec.source;
    node = textWalker.nextNode();
  }

  for (const el of document.querySelectorAll("*")) {
    const map = attrZhMap.get(el);
    if (!map) continue;
    for (const [attr, rec] of map) {
      if (el.getAttribute(attr) === rec.applied) {
        if (rec.source) el.setAttribute(attr, rec.source);
        else el.removeAttribute(attr);
      }
    }
  }

  // 业务模板在中文态使用 ｜PeakCSR 天梯 后缀
  const enTitle = document.title;
  const suffixMatch = enTitle.match(/^(.*?)\s*[|｜]\s*PeakCSR Ladder$/);
  if (suffixMatch) {
    const zhPage = Object.keys(EXACT).find((k) => EXACT[k] === suffixMatch[1]);
    document.title = `${zhPage || suffixMatch[1]}｜PeakCSR 天梯`;
  } else if (lastZhTitle) {
    document.title = lastZhTitle;
  }
  document.querySelector('meta[name="description"]')?.setAttribute("content", ZH_DESC);
}

function onMutations(records) {
  if (!active) return;
  if (currentLang === "zh") {
    if (document.title !== lastZhTitle && !/[|｜]\s*PeakCSR Ladder$/.test(document.title)) {
      lastZhTitle = document.title;
    }
    return;
  }
  for (const rec of records) {
    if (rec.type === "characterData") {
      translateTextNode(rec.target);
    } else if (rec.type === "attributes") {
      translateAttrs(rec.target);
    } else if (rec.type === "childList") {
      for (const node of rec.addedNodes) {
        if (node.nodeType === Node.TEXT_NODE) translateTextNode(node);
        else if (node.nodeType === Node.ELEMENT_NODE) translateTree(node);
      }
    }
  }
  translateTitle();
}

function ensureObserver() {
  if (!observer) observer = new MutationObserver(onMutations);
}

function startObserver() {
  ensureObserver();
  observer.observe(document.body, {
    childList: true,
    subtree: true,
    characterData: true,
    attributes: true,
    attributeFilter: [...TEXT_ATTRS]
  });
  observer.observe(document.head, {
    childList: true,
    subtree: true,
    characterData: true
  });
}

function syncLangButton() {
  const btn = document.getElementById("lang-toggle");
  if (!btn) return;
  const isEn = currentLang === "en";
  btn.dataset.lang = currentLang;
  btn.setAttribute("aria-pressed", String(isEn));
  btn.setAttribute("aria-label", isEn ? "Language: English. Switch to Chinese" : "Language: Chinese. Switch to English");
  btn.querySelectorAll("[data-lang-opt]").forEach((opt) => {
    opt.classList.toggle("is-active", opt.dataset.langOpt === currentLang);
  });
}

export function setLang(lang, { persist = true } = {}) {
  const next = lang === "en" ? "en" : "zh";
  const changed = next !== currentLang;
  if (next === "zh" && currentLang === "zh" && !/[|｜]\s*PeakCSR Ladder$/.test(document.title)) {
    lastZhTitle = document.title;
  }
  currentLang = next;
  const html = document.documentElement;
  html.lang = next === "en" ? "en" : "zh-CN";
  html.dataset.lang = next;
  if (persist) writeStoredLang(next);

  if (next === "en") {
    active = true;
    translateTree(document.body);
    startObserver();
  } else {
    active = false;
    if (observer) observer.disconnect();
    restoreChinese();
    lastZhTitle = document.title;
  }

  syncLangButton();
  if (changed) {
    window.dispatchEvent(new CustomEvent("pcsr-lang-change", { detail: { lang: next } }));
  }
}

export function mountI18n(button = document.getElementById("lang-toggle")) {
  lastZhTitle = document.title;
  currentLang = readStoredLang();
  document.documentElement.dataset.lang = currentLang;
  document.documentElement.lang = currentLang === "en" ? "en" : "zh-CN";
  active = true;

  if (button && button.dataset.bound !== "1") {
    button.dataset.bound = "1";
    button.addEventListener("click", () => {
      setLang(currentLang === "en" ? "zh" : "en");
    });
  }

  if (currentLang === "en") setLang("en", { persist: false });
  else syncLangButton();
}

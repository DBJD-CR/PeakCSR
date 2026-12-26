// PCSR 1v1 昵称清洗 (Cloudflare Worker 端)
// 与客户端 src/Core/Profile/NicknamePolicy.cs 保持同一规则:
// 剥 TMP 富文本 → 控制字符/竖线转空格 → 白名单过滤 → 压缩空白 → 长度钳制

const NICK_MAX_LEN = 16;
const NICK_MIN_LEN = 2;
// 原始名输入上限: 即使嵌套多层 TMP 标签也远用不到 256 字符, 先截断可杜绝超长嵌套标签导致的 CPU DoS
const MAX_RAW_NAME_LEN = 256;
const MAX_TAG_STRIP_PASSES = 6;
// 昵称修改冷却: 31 天 (一个月), 防止频繁改名骚扰他人
export const NICK_COOLDOWN_MS = 31 * 24 * 60 * 60 * 1000;

// TMP 富文本标签 (用作黑名单剥离)
const TMP_TAG_RE =
  /<\/?(?:align|allcaps|alpha|b|br|color|cspace|font|gradient|i|indent|line-height|line-indent|link|lowercase|margin|mark|material|mspace|nobr|noparse|page|pos|quad|rotate|s|size|smallcaps|space|sprite|strikethrough|style|sub|sup|u|uppercase|voffset|width)(?:[=\s][^<>]*)?>/gi;

// 有界剥离 TMP 富文本标签: 先截断原始长度并限制轮次, 兜底剔除全部残留尖括号
function stripTmpTags(raw) {
  let s = String(raw).slice(0, MAX_RAW_NAME_LEN);
  for (let pass = 0; pass < MAX_TAG_STRIP_PASSES; pass++) {
    const next = s.replace(TMP_TAG_RE, "");
    if (next === s) break;
    s = next;
  }
  return s.replace(/[<>]/g, "");
}

// 与客户端 NicknamePolicy.Sanitize 保持一致
export function sanitizeNickname(raw) {
  if (raw === null || raw === undefined) return "";
  let s = stripTmpTags(raw);
  // 控制字符与竖线(签名分隔符)统一替换为空格
  s = s.replace(/[\u0000-\u001f\u007f|]/g, " ");
  // 白名单过滤: 字母(含中日韩)/数字/空格/_-·.
  let out = "";
  for (const ch of s) {
    if (/[\p{L}\p{N}]/u.test(ch) || ch === " " || ch === "_" || ch === "-" || ch === "." || ch === "·") {
      out += ch;
    }
  }
  out = out.replace(/\s{2,}/g, " ").trim();
  if (out.length > NICK_MAX_LEN) out = out.slice(0, NICK_MAX_LEN).trim();
  if (out.length > 0 && out.length < NICK_MIN_LEN) return "";
  return out;
}

// Steam 显示名清洗: 剥离 TMP 富文本标签与控制字符, 保留原始多语言字符与符号
export function sanitizePlayerName(raw, fallback = "") {
  if (raw === null || raw === undefined) return fallback;
  const s = stripTmpTags(raw)
    .replace(/[\u0000-\u001f\u007f]/g, " ")
    .replace(/\s{2,}/g, " ")
    .trim()
    .slice(0, 32);
  return s || fallback;
}
